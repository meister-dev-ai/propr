// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  deleteOwnPullRequestComment,
  editOwnPullRequestComment,
  getPullRequestCommentAccess,
  postPullRequestComment,
  replyToPullRequestThread,
  setPullRequestThreadStatus,
} from '@/services/pullRequestCommentsService'

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }

function answer(body: unknown, status: number, headers: Record<string, string> = {}) {
  const fetch = vi.fn<(request: Request) => Promise<Response>>().mockResolvedValue(Response.json(body, { status, headers }))
  vi.stubGlobal('fetch', fetch)
  return fetch
}

describe('pull request comment API', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('reads the access with the token, the statuses of the provider and the kinds of thread of own comments', async () => {
    const fetch = answer({
      canComment: true,
      code: null,
      message: null,
      provider: 'forgejo',
      token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
      statuses: [],
      statusNote: 'Forgejo has no API to resolve a conversation. Resolve it in Forgejo.',
      editableThreadKinds: ['general', 'file'],
      deletableThreadKinds: ['general', 'file'],
    }, 200)

    const access = await getPullRequestCommentAccess('client-a', identity)

    expect(access).toEqual({
      canComment: true,
      code: null,
      message: null,
      provider: 'forgejo',
      token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
      statuses: [],
      statusNote: 'Forgejo has no API to resolve a conversation. Resolve it in Forgejo.',
      editableThreadKinds: ['general', 'file'],
      deletableThreadKinds: ['general', 'file'],
    })
    const url = new URL(fetch.mock.calls[0]![0].url)
    expect(url.pathname).toBe('/api/clients/client-a/pull-requests/view/comment-access')
    expect(Object.fromEntries(url.searchParams)).toEqual({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' })
  })

  it('reads an access without the kinds of thread as one without edits and deletions', async () => {
    answer({ canComment: false, code: 'comment_role', message: 'Your role allows reading.', provider: 'github', token: null, statuses: [] }, 200)

    await expect(getPullRequestCommentAccess('client-a', identity)).resolves.toMatchObject({ editableThreadKinds: [], deletableThreadKinds: [] })
  })

  it('returns no access when the client does not reach the pull request', async () => {
    answer({ error: 'The client does not reach this pull request.' }, 404)

    await expect(getPullRequestCommentAccess('client-a', identity)).resolves.toBeNull()
  })

  it('posts the text unchanged and returns the comment and its thread', async () => {
    const fetch = answer({ commentId: '501', threadKey: 'comment-501', state: null }, 201)

    const result = await postPullRequestComment('client-a', identity, '  Looks good.\n')

    expect(result).toEqual({ written: true, commentId: '501', threadKey: 'comment-501' })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('POST')
    expect(new URL(sent.url).pathname).toBe('/api/clients/client-a/pull-requests/view/comments')
    await expect(sent.json()).resolves.toEqual({ text: '  Looks good.\n' })
  })

  it('sends a reply with the key of its thread', async () => {
    const fetch = answer({ commentId: '502', threadKey: 'review-502', state: null }, 201)

    await replyToPullRequestThread('client-a', identity, 'file:src/cart.ts:40:9003', 'Done.')

    const sent = fetch.mock.calls[0]![0]
    expect(new URL(sent.url).pathname).toBe('/api/clients/client-a/pull-requests/view/comments/replies')
    await expect(sent.json()).resolves.toEqual({ threadKey: 'file:src/cart.ts:40:9003', text: 'Done.' })
  })

  it('sends a status change with the name of the API', async () => {
    const fetch = answer({ commentId: null, threadKey: '17', state: null }, 200)

    const result = await setPullRequestThreadStatus('client-a', identity, '17', 'wontFix')

    expect(result).toEqual({ written: true, commentId: null, threadKey: '17' })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('PUT')
    await expect(sent.json()).resolves.toEqual({ threadKey: '17', status: 'wontFix' })
  })

  it('sends an edit with the thread key, the comment id and the text unchanged', async () => {
    const fetch = answer({ commentId: '9004', threadKey: 'file:src/cart.ts:40:9003', state: null }, 200)

    const result = await editOwnPullRequestComment('client-a', identity, 'file:src/cart.ts:40:9003', '9004', '  Edited.\n\n> ~~~\n> quote\n> ~~~')

    expect(result).toEqual({ written: true, commentId: '9004', threadKey: 'file:src/cart.ts:40:9003' })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('PUT')
    const url = new URL(sent.url)
    expect(url.pathname).toBe('/api/clients/client-a/pull-requests/view/comments/own')
    expect(Object.fromEntries(url.searchParams)).toEqual({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' })
    await expect(sent.json()).resolves.toEqual({ threadKey: 'file:src/cart.ts:40:9003', commentId: '9004', text: '  Edited.\n\n> ~~~\n> quote\n> ~~~' })
  })

  it('sends a deletion with the thread key and the comment id in the query and returns the key after the deletion', async () => {
    const fetch = answer({ commentId: '158', threadKey: 'file:src/discounts.ts:1:160', state: null }, 200)

    const result = await deleteOwnPullRequestComment('client-a', identity, 'file:src/discounts.ts:1:158', '158')

    expect(result).toEqual({ written: true, commentId: '158', threadKey: 'file:src/discounts.ts:1:160' })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('DELETE')
    const url = new URL(sent.url)
    expect(url.pathname).toBe('/api/clients/client-a/pull-requests/view/comments/own')
    expect(Object.fromEntries(url.searchParams)).toEqual({
      provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', threadKey: 'file:src/discounts.ts:1:158', commentId: '158',
    })

    answer({ commentId: '160', threadKey: null, state: null }, 200)
    await expect(deleteOwnPullRequestComment('client-a', identity, 'file:src/discounts.ts:1:160', '160'))
      .resolves.toEqual({ written: true, commentId: '160', threadKey: null })
  })

  it.each([
    [403, 'not_own_comment'],
    [404, 'comment_not_found'],
    [409, 'action_unsupported'],
  ])('returns the refusal of an edit or a deletion answered %i with the code %s', async (status, code) => {
    answer({ error: `Refused with ${code}.`, code, retryAfterSeconds: null, providerStatus: null }, status)
    await expect(editOwnPullRequestComment('client-a', identity, 'comment-5', '5', 'Text'))
      .resolves.toEqual({ written: false, code, message: `Refused with ${code}.`, retryAfterSeconds: null, providerStatus: null })

    answer({ error: `Refused with ${code}.`, code, retryAfterSeconds: null, providerStatus: null }, status)
    await expect(deleteOwnPullRequestComment('client-a', identity, 'comment-5', '5')).resolves.toMatchObject({ written: false, code })
  })

  it.each([
    [403, 'comment_role'],
    [403, 'no_covering_token'],
    [403, 'token_refused'],
    [403, 'token_permission'],
    [403, 'same_account_as_connection'],
    [404, 'thread_not_found'],
    [409, 'not_live'],
    [409, 'action_unsupported'],
    [502, 'write_refused'],
    [502, 'write_unconfirmed'],
    [502, 'provider_unavailable'],
  ])('returns the refusal of an answer %i with the code %s', async (status, code) => {
    answer({ error: `Refused with ${code}.`, code, retryAfterSeconds: null, providerStatus: status === 502 ? 500 : null }, status)

    const result = await postPullRequestComment('client-a', identity, 'Text')

    expect(result).toEqual({
      written: false,
      code,
      message: `Refused with ${code}.`,
      retryAfterSeconds: null,
      providerStatus: status === 502 ? 500 : null,
    })
  })

  it('takes the wait of a throttled write from the body, else from the Retry-After header', async () => {
    answer({ error: 'GitHub limits the requests of your account.', code: 'throttled', retryAfterSeconds: 40 }, 429, { 'Retry-After': '90' })
    await expect(postPullRequestComment('client-a', identity, 'Text')).resolves.toMatchObject({ code: 'throttled', retryAfterSeconds: 40 })

    answer({ error: 'GitHub limits the requests of your account.', code: 'throttled' }, 429, { 'Retry-After': '90' })
    await expect(postPullRequestComment('client-a', identity, 'Text')).resolves.toMatchObject({ code: 'throttled', retryAfterSeconds: 90 })
  })

  it('returns the refusal of a platform administrator without an elevation', async () => {
    answer({ error: 'Start an elevation for the client to read its content.', code: 'elevation_required', tenantId: 't1', clientId: 'client-a' }, 403)

    await expect(postPullRequestComment('client-a', identity, 'Text')).resolves.toMatchObject({
      written: false,
      code: 'elevation_required',
      message: 'Start an elevation for the client to read its content.',
    })
  })

  it('returns the refusal of a write that the license does not cover with the code unlicensed and the message of the capability', async () => {
    const message = "This installation's license does not cover pull request actions. A license that includes them is required."
    const premium = { error: 'premium_feature_unavailable', feature: 'pull-request-actions', message, reason: 'notInLicense' }

    answer(premium, 409)
    await expect(postPullRequestComment('client-a', identity, 'Text')).resolves.toEqual({
      written: false, code: 'unlicensed', message, retryAfterSeconds: null, providerStatus: null,
    })
    answer(premium, 409)
    await expect(deleteOwnPullRequestComment('client-a', identity, 'comment-1', '1')).resolves.toMatchObject({ written: false, code: 'unlicensed', message })
  })

  it('throws for a request that failed without a refusal', async () => {
    answer({ error: 'text is required and holds at most 8,000 characters.' }, 400)
    await expect(postPullRequestComment('client-a', identity, '')).rejects.toThrow('text is required and holds at most 8,000 characters.')

    answer({ error: 'The client does not reach this pull request.' }, 404)
    await expect(replyToPullRequestThread('client-a', identity, 't', 'Text')).rejects.toThrow('The client does not reach this pull request.')
  })

  it('returns an unconfirmed write for a request that ended without an answer', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))

    await expect(postPullRequestComment('client-a', identity, 'Text')).resolves.toEqual({
      written: false,
      code: 'write_unconfirmed',
      message: 'ProPR received no answer to the comment. Check whether the comment appears before you post it again.',
      retryAfterSeconds: null,
      providerStatus: null,
    })
    await expect(replyToPullRequestThread('client-a', identity, 't', 'Text')).resolves.toMatchObject({ written: false, code: 'write_unconfirmed' })
    await expect(setPullRequestThreadStatus('client-a', identity, 't', 'fixed')).resolves.toMatchObject({ written: false, code: 'write_unconfirmed' })
    await expect(editOwnPullRequestComment('client-a', identity, 't', 'c', 'Text')).resolves.toMatchObject({
      written: false,
      code: 'write_unconfirmed',
      message: 'ProPR received no answer to the edit. Check the text of the comment before you save it again.',
    })
    await expect(deleteOwnPullRequestComment('client-a', identity, 't', 'c')).resolves.toMatchObject({
      written: false,
      code: 'write_unconfirmed',
      message: 'ProPR received no answer to the deletion. Check whether the comment still appears before you delete it again.',
    })
  })
})
