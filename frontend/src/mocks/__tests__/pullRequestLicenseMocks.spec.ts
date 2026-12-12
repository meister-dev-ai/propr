// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse } from 'msw'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { NOT_IN_LICENSE_MESSAGE, pullRequestLicenseHandlers } from '@/mocks/pullRequestLicenseMocks'
import { pullRequestViewHandlers } from '@/mocks/pullRequestViewMocks'

const BASE = 'http://mock.test/api'
const handlers = [...pullRequestLicenseHandlers(BASE), ...pullRequestViewHandlers(BASE)]
const SHOP_39 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=39'
const HEAD = 'a'.repeat(40)

async function call(path: string, method = 'GET', body?: unknown): Promise<Response> {
  const init: RequestInit = { method }
  if (body !== undefined) {
    init.body = JSON.stringify(body)
    init.headers = { 'Content-Type': 'application/json' }
  }
  return (await getResponse(handlers, new Request(`${BASE}${path}`, init)))!
}

async function json<T>(path: string): Promise<T> {
  return (await (await call(path)).json()) as T
}

describe('pull request license mocks', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('offers the capability by default, so the comment access follows the persona', async () => {
    const access = await json<{ canComment: boolean; code: string | null }>(`/clients/1/pull-requests/view/comment-access?${SHOP_39}`)

    expect(access.canComment).toBe(true)
    expect(access.code).toBeNull()
  })

  it('answers unlicensed in both access answers and refuses every write with the payload of an unavailable capability while the switch is off', async () => {
    expect((await call('/__mock/pull-requests/actions-license?enabled=false', 'POST')).status).toBe(200)

    const comments = await json<{ canComment: boolean; code: string; message: string; token: { accountLogin: string } | null }>(
      `/clients/1/pull-requests/view/comment-access?${SHOP_39}`,
    )
    // The token stays, as ProPR answers it, so the conversation still marks the comments of the user.
    expect(comments).toMatchObject({ canComment: false, code: 'unlicensed', message: NOT_IN_LICENSE_MESSAGE })
    expect(comments.token?.accountLogin).toBe('alice')
    const actions = await json<{ code: string; votes: { available: boolean; code: string }[]; readiness: unknown }>(
      `/clients/1/pull-requests/view/action-access?${SHOP_39}`,
    )
    expect(actions.code).toBe('unlicensed')
    expect(actions.votes.length).toBeGreaterThan(0)
    expect(actions.votes.every((vote) => !vote.available && vote.code === 'unlicensed')).toBe(true)
    expect(actions.readiness).not.toBeNull()

    const writes = [
      await call(`/clients/1/pull-requests/view/comments?${SHOP_39}`, 'POST', { text: 'Text' }),
      await call(`/clients/1/pull-requests/view/comments/replies?${SHOP_39}`, 'POST', { threadKey: 't', text: 'Text' }),
      await call(`/clients/1/pull-requests/view/comments/status?${SHOP_39}`, 'PUT', { threadKey: 't', status: 'fixed' }),
      await call(`/clients/1/pull-requests/view/comments/own?${SHOP_39}`, 'PUT', { threadKey: 't', commentId: '1', text: 'Text' }),
      await call(`/clients/1/pull-requests/view/comments/own?${SHOP_39}&threadKey=t&commentId=1`, 'DELETE'),
      await call(`/clients/1/pull-requests/view/vote?${SHOP_39}`, 'PUT', { vote: 'approve', headSha: HEAD }),
      await call(`/clients/1/pull-requests/view/merge?${SHOP_39}`, 'POST', { headSha: HEAD }),
      await call(`/clients/1/pull-requests/view/close?${SHOP_39}`, 'POST'),
      await call(`/clients/1/pull-requests/view/ready?${SHOP_39}`, 'POST'),
    ]
    for (const write of writes) {
      expect(write.status).toBe(409)
      expect(await write.json()).toEqual({
        error: 'premium_feature_unavailable', feature: 'pull-request-actions', message: NOT_IN_LICENSE_MESSAGE, reason: 'notInLicense',
      })
    }

    await call('/__mock/pull-requests/actions-license?enabled=true', 'POST')
    expect((await json<{ canComment: boolean }>(`/clients/1/pull-requests/view/comment-access?${SHOP_39}`)).canComment).toBe(true)
  })

  it('reads a switch that the local storage refused from the memory until a write to the local storage succeeds again', async () => {
    vi.mocked(localStorage.setItem).mockImplementationOnce(() => {
      throw new DOMException('The quota has been exceeded.', 'QuotaExceededError')
    })

    expect((await call('/__mock/pull-requests/actions-license?enabled=false', 'POST')).status).toBe(200)

    expect(localStorage.setItem).toHaveBeenCalledWith('propr.mock.pullRequestActionsLicense', 'excluded')
    expect(localStorage.getItem('propr.mock.pullRequestActionsLicense')).toBeNull()
    expect(await json<{ canComment: boolean; code: string | null }>(`/clients/1/pull-requests/view/comment-access?${SHOP_39}`)).toMatchObject({
      canComment: false,
      code: 'unlicensed',
    })

    // Turning the switch on removes the entry, which the local storage accepts, so reads take the local storage again.
    expect((await call('/__mock/pull-requests/actions-license?enabled=true', 'POST')).status).toBe(200)

    expect(await json<{ canComment: boolean; code: string | null }>(`/clients/1/pull-requests/view/comment-access?${SHOP_39}`)).toMatchObject({
      canComment: true,
      code: null,
    })
  })
})
