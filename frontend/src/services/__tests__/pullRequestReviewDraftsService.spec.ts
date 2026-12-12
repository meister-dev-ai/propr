// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  addPullRequestReviewDraft,
  changePullRequestReviewDraft,
  deletePullRequestReviewDraft,
  discardPullRequestReview,
  listPullRequestReviewDrafts,
  postPullRequestReviewDraft,
  submitPullRequestReview,
} from '@/services/pullRequestReviewDraftsService'

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }
const stored = { id: 'd1', kind: 'comment', state: 'in_review', text: 'Text' }

function answer(body: unknown, status = 200) {
  const response = status === 204 ? new Response(null, { status }) : Response.json(body, { status })
  const fetch = vi.fn<(request: Request) => Promise<Response>>().mockResolvedValue(response)
  vi.stubGlobal('fetch', fetch)
  return async () => {
    const request = fetch.mock.calls[0]![0]
    const url = new URL(request.url, 'http://localhost')
    const text = await request.text()
    return { method: request.method, path: url.pathname.replace(/^.*\/clients/, '/clients'), number: url.searchParams.get('number'), body: text ? JSON.parse(text) : null }
  }
}

describe('pull request review API', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('lists the drafts and shows an unreachable pull request as an empty review', async () => {
    answer({ drafts: [stored] })
    expect(await listPullRequestReviewDrafts('client-a', identity)).toEqual([
      { id: 'd1', kind: 'comment', state: 'in_review', text: 'Text', threadKey: null, status: null, anchor: null, refusalCode: null, refusalMessage: null },
    ])
    answer({ error: 'The client does not reach this pull request.' }, 404)
    expect(await listPullRequestReviewDrafts('client-a', identity)).toEqual([])
  })

  it('adds a draft, or returns the code of the refusal', async () => {
    const sent = answer(stored, 201)
    expect(await addPullRequestReviewDraft('client-a', identity, { text: 'Text', threadKey: '17' })).toMatchObject({ id: 'd1' })
    expect(await sent()).toEqual({ method: 'POST', path: '/clients/client-a/pull-requests/view/review-drafts', number: '42', body: { text: 'Text', threadKey: '17' } })

    answer({ error: 'The pull request has a new revision.', code: 'revision_changed' }, 409)
    expect(await addPullRequestReviewDraft('client-a', identity, { text: 'Text' })).toMatchObject({ written: false, code: 'revision_changed' })
  })

  it('changes and deletes drafts, and throws the message of a failure', async () => {
    const changed = answer({ ...stored, text: 'New' })
    expect((await changePullRequestReviewDraft('client-a', identity, 'd1', { text: 'New' })).text).toBe('New')
    expect(await changed()).toMatchObject({ method: 'PUT', path: '/clients/client-a/pull-requests/view/review-drafts/d1', body: { text: 'New' } })

    const deleted = answer(null, 204)
    await deletePullRequestReviewDraft('client-a', identity, 'd1')
    expect(await deleted()).toMatchObject({ method: 'DELETE', path: '/clients/client-a/pull-requests/view/review-drafts/d1' })

    const discarded = answer(null, 204)
    await discardPullRequestReview('client-a', identity)
    expect(await discarded()).toMatchObject({ method: 'DELETE', path: '/clients/client-a/pull-requests/view/review-drafts' })

    answer({ error: 'ProPR cannot use this draft.', code: 'draft_unavailable' }, 409)
    await expect(changePullRequestReviewDraft('client-a', identity, 'd1', { general: true })).rejects.toThrow('ProPR cannot use this draft.')
  })

  it('posts one draft and submits the review with one outcome per draft', async () => {
    const posted = answer({ commentId: '9', threadKey: '17' })
    expect(await postPullRequestReviewDraft('client-a', identity, 'd1')).toEqual({ written: true, commentId: '9', threadKey: '17' })
    expect(await posted()).toMatchObject({ method: 'POST', path: '/clients/client-a/pull-requests/view/review-drafts/d1/post' })

    const submitted = answer({
      results: [
        { draftId: 'd1', written: { commentId: '9', threadKey: '17' }, refused: null },
        { draftId: 'd2', written: null, refused: { error: 'The provider did not confirm the comment.', code: 'write_unconfirmed' } },
      ],
      drafts: [{ ...stored, id: 'd2', state: 'unconfirmed' }],
    })
    expect(await submitPullRequestReview('client-a', identity, ['d1', 'd2'])).toMatchObject({
      results: [
        { draftId: 'd1', result: { written: true, commentId: '9' } },
        { draftId: 'd2', result: { written: false, code: 'write_unconfirmed', message: 'The provider did not confirm the comment.' } },
      ],
      drafts: [{ id: 'd2', state: 'unconfirmed' }],
    })
    expect(await submitted()).toMatchObject({
      method: 'POST', path: '/clients/client-a/pull-requests/view/review-drafts/submit', number: '42', body: { draftIds: ['d1', 'd2'] },
    })
  })

  it('reports a submission without an answer as one that can have posted comments', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))
    await expect(submitPullRequestReview('client-a', identity, ['d1'])).rejects.toThrow('some of your comments can exist already')
  })
})
