// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse, type RequestHandler } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { buildMockPullRequests } from '@/mocks/pullRequestHubMocks'
import { writePullRequestState } from '@/mocks/pullRequestStateMocks'
import { pullRequestViewHandlers } from '@/mocks/pullRequestViewMocks'

const BASE = 'http://mock.test/api'
const handlers: RequestHandler[] = pullRequestViewHandlers(BASE)

const SHOP_39 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=39'
const BILLING_15 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=8&number=15'
const ADO_1187 = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=repo-propr&number=1187'
const ADO_1201 = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=repo-propr&number=1201'
const HANDBOOK_9 = 'provider=github&host=https%3A%2F%2Fgithub.com&repository=acme%2Fhandbook&number=9'
const GITLAB_5 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.com&repository=402&number=5'
const GITLAB_6 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.com&repository=402&number=6'

interface Access {
  readiness: { state: string; mergeability: string; blockers: { kind: string }[]; reviewers: { login: string; vote: string | null }[] }
  votes: { name: string; available: boolean; message: string | null }[]
  actions: { name: string; available: boolean; code: string | null }[]
}

async function call(path: string, method = 'GET'): Promise<Response> {
  return (await getResponse(handlers, new Request(`${BASE}${path}`, { method })))!
}

async function act(identity: string, action: string) {
  const response = await call(`/clients/1/pull-requests/view/${action}?${identity}`, 'POST')
  return { status: response.status, body: (await response.json()) as Record<string, unknown> }
}

async function accessOf(identity: string): Promise<Access> {
  return (await (await call(`/clients/1/pull-requests/view/action-access?${identity}`)).json()) as Access
}

async function stampOf(identity: string): Promise<string> {
  return ((await (await call(`/clients/1/pull-requests/view/state?${identity}`)).json()) as { stamp: string }).stamp
}

async function overviewOf(identity: string) {
  return (await (await call(`/clients/1/pull-requests/view?${identity}`)).json()) as { state: string; title: string; closedAt: string | null }
}

const listed = (provider: string, number: number) => buildMockPullRequests().find((item) => item.provider === provider && item.number === number)!
const available = (access: Access) => access.actions.filter((action) => action.available).map((action) => action.name)

describe('pull request state action mocks', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('closes and reopens a pull request, and the list, the overview and action-access follow', async () => {
    const closed = await act(SHOP_39, 'close')

    expect(closed.status).toBe(200)
    expect(closed.body).toMatchObject({ outcome: 'closed', note: null })
    expect((await overviewOf(SHOP_39)).state).toBe('closed')
    expect((await overviewOf(SHOP_39)).closedAt).not.toBeNull()
    expect(listed('forgejo', 39).state).toBe('closed')
    expect(available(await accessOf(SHOP_39))).toEqual(['reopen'])

    const reopened = await act(SHOP_39, 'reopen')

    expect(reopened.body).toMatchObject({ outcome: 'reopened' })
    expect(await overviewOf(SHOP_39)).toMatchObject({ state: 'open', closedAt: null })
    expect(available(await accessOf(SHOP_39))).toEqual(['merge', 'close', 'draft'])
  })

  it('publishes a Forgejo draft without its WIP: prefix and converts it back with the prefix', async () => {
    const published = await act(BILLING_15, 'ready')

    expect(published.body).toMatchObject({ outcome: 'ready' })
    expect(await overviewOf(BILLING_15)).toMatchObject({ state: 'open', title: 'Move invoice numbering into the ledger service' })
    expect(listed('forgejo', 15)).toMatchObject({ state: 'open', title: 'Move invoice numbering into the ledger service' })
    const readiness = (await accessOf(BILLING_15)).readiness
    expect(readiness.state).toBe('open')
    expect(readiness.blockers.map((blocker) => blocker.kind)).toEqual(['checks'])

    const drafted = await act(BILLING_15, 'draft')

    expect(drafted.body).toMatchObject({ outcome: 'drafted' })
    expect(await overviewOf(BILLING_15)).toMatchObject({ state: 'draft', title: 'WIP: Move invoice numbering into the ledger service' })
    expect(listed('forgejo', 15).title).toBe('WIP: Move invoice numbering into the ledger service')
    expect((await accessOf(BILLING_15)).readiness.blockers.map((blocker) => blocker.kind)).toEqual(['draft', 'checks'])
  })

  // GitLab marks a draft by a prefix of the title, and ProPR writes the title of the answer into the list entry.
  it('converts a GitLab merge request to a draft with the prefix Draft: and publishes it without the prefix', async () => {
    expect((await act(GITLAB_5, 'draft')).body).toMatchObject({ outcome: 'drafted' })
    expect(await overviewOf(GITLAB_5)).toMatchObject({ state: 'draft', title: 'Draft: Cache the product images at the edge' })

    expect((await act(GITLAB_5, 'ready')).body).toMatchObject({ outcome: 'ready' })
    expect(await overviewOf(GITLAB_5)).toMatchObject({ state: 'open', title: 'Cache the product images at the edge' })

    writePullRequestState('gitlab|https://gitlab.com|402|5', { state: 'draft', closedAt: null, completionReads: null, title: '[draft] Cache the images' })
    await act(GITLAB_5, 'ready')
    expect((await overviewOf(GITLAB_5)).title).toBe('Cache the images')

    // A merge request that the list holds shows the new state and the new title in its list entry.
    expect((await act(GITLAB_6, 'draft')).body).toMatchObject({ outcome: 'drafted' })
    expect(listed('gitLab', 6)).toMatchObject({ state: 'draft', title: 'Draft: Compress the product images' })
    expect((await act(GITLAB_6, 'ready')).body).toMatchObject({ outcome: 'ready' })
    expect(listed('gitLab', 6)).toMatchObject({ state: 'open', title: 'Compress the product images' })
  })

  it('removes a [WIP] prefix in any case and refuses a draft whose title starts with another prefix', async () => {
    const key = 'forgejo|https://git.example.com|8|15'
    writePullRequestState(key, { state: 'draft', closedAt: null, completionReads: null, title: '[wip] Move invoice numbering' })
    await act(BILLING_15, 'ready')
    expect((await overviewOf(BILLING_15)).title).toBe('Move invoice numbering')

    writePullRequestState(key, { state: 'draft', closedAt: null, completionReads: null, title: 'Draft: Move invoice numbering' })
    const refused = await act(BILLING_15, 'ready')
    expect(refused.status).toBe(409)
    expect(refused.body).toMatchObject({ code: 'action_unsupported' })
    expect((await overviewOf(BILLING_15)).state).toBe('draft')
  })

  it('changes the state stamp when the title of a Forgejo draft changes and its state does not', async () => {
    const before = await stampOf(BILLING_15)
    writePullRequestState('forgejo|https://git.example.com|8|15', {
      state: 'draft', closedAt: null, completionReads: null, title: '[WIP] Move invoice numbering into the ledger service',
    })

    expect((await overviewOf(BILLING_15)).state).toBe('draft')
    expect(await stampOf(BILLING_15)).not.toBe(before)
  })

  it('removes every vote of an Azure DevOps pull request that becomes a draft and adds no reviewer', async () => {
    const before = await accessOf(ADO_1187)
    const reviewers = before.readiness.reviewers.map((reviewer) => reviewer.login)
    expect(reviewers.length).toBeGreaterThan(0)
    expect(reviewers).not.toContain('alice')
    expect(before.readiness.reviewers.some((reviewer) => reviewer.vote !== null)).toBe(true)

    expect((await act(ADO_1187, 'draft')).body).toMatchObject({ outcome: 'drafted' })

    const after = await accessOf(ADO_1187)
    expect(after.readiness.reviewers.map((reviewer) => reviewer.login)).toEqual(reviewers)
    expect(after.readiness.reviewers.every((reviewer) => reviewer.vote === null)).toBe(true)
    expect(after.votes.find((vote) => vote.name === 'approve')).toMatchObject({ available: false, message: 'Azure DevOps disables voting while the pull request is a draft.' })
    expect(listed('azureDevOps', 1187).votes).toBe('none')
  })

  it.each([
    ['GitHub', HANDBOOK_9],
    ['Azure DevOps', ADO_1201],
  ])('reopens a closed %s draft as a draft', async (_provider, identity) => {
    expect((await act(identity, 'draft')).body).toMatchObject({ outcome: 'drafted' })
    expect((await act(identity, 'close')).body).toMatchObject({ outcome: 'closed' })
    expect((await overviewOf(identity)).state).toBe('closed')

    expect((await act(identity, 'reopen')).body).toMatchObject({ outcome: 'reopened' })

    expect(await overviewOf(identity)).toMatchObject({ state: 'draft', closedAt: null })
    const access = await accessOf(identity)
    expect(available(access)).toEqual(expect.arrayContaining(['ready', 'close']))
    expect(available(access)).not.toContain('merge')
    expect(access.readiness.blockers.map((blocker) => blocker.kind)[0]).toBe('draft')

    // A pull request that was open when it was closed reopens as an open pull request.
    expect((await act(identity, 'ready')).body).toMatchObject({ outcome: 'ready' })
    await act(identity, 'close')
    await act(identity, 'reopen')
    expect((await overviewOf(identity)).state).toBe('open')
  })

  it('refuses an action that the state does not allow and an action of a Client viewer', async () => {
    const refused = await act(SHOP_39, 'reopen')
    expect(refused.status).toBe(409)
    expect(refused.body).toMatchObject({ code: 'state_changed', state: 'open', error: 'This pull request is open.' })

    expect((await call('/__mock/pull-requests/view/comment-user?name=victor', 'POST')).status).toBe(200)
    const viewer = await act(SHOP_39, 'close')
    expect(viewer.status).toBe(403)
    expect(viewer.body.code).toBe('action_role')
  })
})
