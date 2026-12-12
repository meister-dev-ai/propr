// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock data of the review of a user in the PR view: the drafts per pull request and client, which stay in the local
// storage of the browser. Posting a draft sends it through the comment mocks, so a forced outcome of
// POST {base}/__mock/pull-requests/view/comment-outcome applies to the next draft that the mock posts. After a simulated
// push, the mock moves no comment on lines, so such a draft stays with the code revision_changed.

import { http, HttpResponse, delay } from 'msw'
import { mockUnlicensedWrite } from '@/mocks/pullRequestLicenseMocks'
import {
  mockPersona,
  postMockComment,
  postMockReply,
  readMockState,
  setMockStatus,
  writeMockState,
  type CommentTarget,
} from '@/mocks/pullRequestCommentMocks'

interface MockDraft {
  id: string
  kind: 'comment' | 'line' | 'reply' | 'status'
  state: 'in_review' | 'unconfirmed'
  text: string | null
  threadKey: string | null
  status: string | null
  anchor: Record<string, unknown> | null
  refusalCode: string | null
  refusalMessage: string | null
  createdAt: string
  updatedAt: string
}

const PREFIX = 'propr.mock.reviewDrafts.'
// The refusals after which ProPR posts no further draft.
const ENDS_SUBMISSION = new Set(['token_refused', 'same_account_as_connection', 'throttled', 'comment_role', 'no_covering_token', 'not_live'])

// What each persona did with the comments that the chat prepared, by the id of their message. The draft has the same id.
const chatCommentsKey = () => `propr.mock.chatComments.${mockPersona()}`
type ChatCommentState = 'inReview' | 'posted' | 'discarded'

const chatComments = () => JSON.parse(readMockState(chatCommentsKey()) ?? '{}') as Record<string, ChatCommentState>

export const mockChatCommentState = (messageId: string): ChatCommentState | 'open' => chatComments()[messageId] ?? 'open'

/** Stores the decision about a comment of the chat. Another draft has no such decision. */
export function decideMockChatComment(messageId: string, state: ChatCommentState): void {
  writeMockState(chatCommentsKey(), JSON.stringify({ ...chatComments(), [messageId]: state }))
}

// Each persona has a review of its own.
const storageKey = (target: CommentTarget) => `${PREFIX}${mockPersona()}.${target.key}`
const draftsOf = (target: CommentTarget) => JSON.parse(readMockState(storageKey(target)) ?? '[]') as MockDraft[]
const save = (target: CommentTarget, drafts: MockDraft[]) => writeMockState(storageKey(target), drafts.length > 0 ? JSON.stringify(drafts) : null)

const unavailable = () => HttpResponse.json({
  error: 'ProPR cannot use this draft. It was already posted, changed or deleted, or another request posts it now. Load the review again.',
  code: 'draft_unavailable',
}, { status: 409 })

// Posts a draft through the comment mocks, and removes it from the review or keeps it with the reason of the refusal.
async function post(target: CommentTarget, draft: MockDraft) {
  const answer = draft.kind === 'status'
    ? setMockStatus(target, draft)
    : draft.kind === 'reply' ? postMockReply(target, draft) : postMockComment(target, { text: draft.text, anchor: draft.anchor })
  const body = await answer.clone().json() as { error?: string; code?: string }
  const others = draftsOf(target)
  if (answer.ok) {
    save(target, others.filter((candidate) => candidate.id !== draft.id))
    decideMockChatComment(draft.id, 'posted')
  } else {
    save(target, others.map((candidate) => (candidate.id === draft.id
      ? {
          ...candidate,
          // The refusal of a second attempt does not tell whether the first one created the comment.
          state: body.code === 'write_unconfirmed' ? 'unconfirmed' : candidate.state,
          refusalCode: body.code ?? null,
          refusalMessage: body.code === 'revision_changed'
            ? 'The lines of this comment changed since you wrote it. Post it as a general comment, or choose the lines again.'
            : body.error ?? null,
        }
      : candidate)))
  }
  return { answer, body }
}

/**
 * The handlers of the review endpoints. `find` returns the pull request of a request in the client of the path, or null
 * when the client does not reach it.
 */
export function pullRequestReviewDraftHandlers(base: string, find: (request: Request, clientId: string) => CommentTarget | null) {
  const path = `${base}/clients/:clientId/pull-requests/view/review-drafts`
  const notFound = () => HttpResponse.json({ error: 'The client does not reach this pull request.' }, { status: 404 })

  return [
    http.get(path, async ({ request, params }) => {
      await delay(80)
      const target = find(request, params.clientId as string)
      return target ? HttpResponse.json({ drafts: draftsOf(target) }) : notFound()
    }),

    http.post(path, async ({ request, params }) => {
      await delay(200)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as {
        text?: string; threadKey?: string; status?: string; anchor?: Record<string, unknown>; chatMessageId?: string
      }
      if (body.chatMessageId && mockChatCommentState(body.chatMessageId) !== 'open') return unavailable()
      if (body.anchor && body.anchor.revisionKey !== target.revision().key) {
        return HttpResponse.json({
          error: 'The pull request has a new revision. Load its changes again and choose the line.',
          code: 'revision_changed',
          revision: target.revision(),
        }, { status: 409 })
      }
      const now = new Date().toISOString()
      const draft: MockDraft = {
        id: body.chatMessageId ?? globalThis.crypto.randomUUID(),
        kind: body.status ? 'status' : body.threadKey ? 'reply' : body.anchor ? 'line' : 'comment',
        state: 'in_review',
        text: body.text ?? null,
        threadKey: body.threadKey ?? null,
        status: body.status ?? null,
        anchor: body.anchor ?? null,
        refusalCode: null,
        refusalMessage: null,
        createdAt: now,
        updatedAt: now,
      }
      save(target, [...draftsOf(target), draft])
      if (body.chatMessageId) decideMockChatComment(body.chatMessageId, 'inReview')
      return HttpResponse.json(draft, { status: 201 })
    }),

    http.post(`${path}/submit`, async ({ request, params }) => {
      await delay(400)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const { draftIds } = await request.json() as { draftIds: string[] }
      const results = []
      for (const draft of draftsOf(target).filter((candidate) => candidate.state === 'in_review' && draftIds.includes(candidate.id))) {
        const { answer, body } = await post(target, draft)
        results.push({ draftId: draft.id, written: answer.ok ? body : null, refused: answer.ok ? null : body })
        if (ENDS_SUBMISSION.has(body.code ?? '')) break
      }
      return HttpResponse.json({ results, drafts: draftsOf(target), state: null })
    }),

    http.post(`${path}/:draftId/post`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const draft = draftsOf(target).find((candidate) => candidate.id === params.draftId)
      return draft ? (await post(target, draft)).answer : unavailable()
    }),

    http.put(`${path}/:draftId`, async ({ request, params }) => {
      await delay(200)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as { text?: string; general?: boolean }
      const drafts = draftsOf(target)
      const draft = drafts.find((candidate) => candidate.id === params.draftId)
      if (!draft) return unavailable()
      const changed: MockDraft = {
        ...draft,
        ...(body.general && draft.kind === 'line' ? { kind: 'comment' as const, anchor: null } : {}),
        text: body.text ?? draft.text,
        refusalCode: null,
        refusalMessage: null,
        updatedAt: new Date().toISOString(),
      }
      save(target, drafts.map((candidate) => (candidate.id === draft.id ? changed : candidate)))
      return HttpResponse.json(changed)
    }),

    http.delete(`${path}/:draftId`, async ({ request, params }) => {
      await delay(150)
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const kept = draftsOf(target).filter((candidate) => candidate.id !== params.draftId)
      if (kept.length < draftsOf(target).length) decideMockChatComment(params.draftId as string, 'discarded')
      save(target, kept)
      return new HttpResponse(null, { status: 204 })
    }),

    http.delete(path, async ({ request, params }) => {
      await delay(150)
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      for (const draft of draftsOf(target)) decideMockChatComment(draft.id, 'discarded')
      save(target, [])
      return new HttpResponse(null, { status: 204 })
    }),
  ]
}
