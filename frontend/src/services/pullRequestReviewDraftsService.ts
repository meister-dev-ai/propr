// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import {
  identityQuery,
  readRefusal,
  sendWrite,
  toRefusal,
  type PullRequestCommentAnchor,
  type PullRequestCommentRefusal,
  type PullRequestCommentResult,
} from '@/services/pullRequestCommentsService'

type GeneratedDraft = components['schemas']['PullRequestReviewDraftResponse']

/** A comment, a reply or a status change of the user that ProPR has not sent to the provider. */
export interface PullRequestReviewDraft {
  id: string
  kind: 'comment' | 'line' | 'reply' | 'status'
  /** `unconfirmed` when the provider did not confirm the write, so the comment can exist already. */
  state: 'in_review' | 'posting' | 'unconfirmed'
  text: string | null
  /** The thread of a reply or a status change, as the conversation names it. */
  threadKey: string | null
  status: string | null
  /** The lines of a comment on a changed file. */
  anchor: PullRequestCommentAnchor | null
  /** Why the last attempt to post the draft failed, or null. */
  refusalCode: string | null
  refusalMessage: string | null
}

/** What a new draft writes: a text, a text with a thread or lines, or a status with a thread. */
export type PullRequestReviewDraftInput = components['schemas']['PullRequestReviewDraftRequest']

/** The result of one draft of a submitted review. */
export interface PullRequestReviewDraftOutcome {
  draftId: string
  result: PullRequestCommentResult
}

/** The result of a submitted review: one outcome per draft that ProPR tried to post, and the drafts that remain. */
export interface PullRequestReviewSubmission {
  results: PullRequestReviewDraftOutcome[]
  drafts: PullRequestReviewDraft[]
}

const DRAFTS = '/clients/{clientId}/pull-requests/view/review-drafts'
const DRAFT = '/clients/{clientId}/pull-requests/view/review-drafts/{draftId}'

const KINDS = new Set(['comment', 'line', 'reply', 'status'])
const STATES = new Set(['in_review', 'posting', 'unconfirmed'])

function toDraft(draft: GeneratedDraft): PullRequestReviewDraft {
  return {
    id: draft.id ?? '',
    kind: (KINDS.has(draft.kind ?? '') ? draft.kind : 'comment') as PullRequestReviewDraft['kind'],
    state: (STATES.has(draft.state ?? '') ? draft.state : 'in_review') as PullRequestReviewDraft['state'],
    text: draft.text ?? null,
    threadKey: draft.threadKey ?? null,
    status: draft.status ?? null,
    anchor: draft.anchor ?? null,
    refusalCode: draft.refusalCode ?? null,
    refusalMessage: draft.refusalMessage ?? null,
  }
}

/** Reads the drafts of the user on the pull request, in the order in which the user wrote them. */
export async function listPullRequestReviewDrafts(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestReviewDraft[]> {
  const { data, error, response } = await createAdminClient().GET(DRAFTS, {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return []
  if (!data) throw new Error(getApiErrorMessage(error, 'ProPR could not load the drafts of your review.'))
  return (data.drafts ?? []).map(toDraft)
}

/** Adds a draft to the review of the user, or returns why ProPR refused it. ProPR sends nothing to the provider. */
export async function addPullRequestReviewDraft(
  clientId: string,
  identity: PullRequestViewIdentity,
  input: PullRequestReviewDraftInput,
): Promise<PullRequestReviewDraft | PullRequestCommentRefusal> {
  const { data, error, response } = await createAdminClient().POST(DRAFTS, {
    params: { path: { clientId }, query: identityQuery(identity) },
    body: input,
  })
  if (data) return toDraft(data)
  const refusal = readRefusal(response, error)
  if (refusal) return refusal
  throw new Error(getApiErrorMessage(error, 'ProPR could not add the comment to your review.'))
}

/** Changes the text of a draft, or makes a comment on lines a general comment. */
export async function changePullRequestReviewDraft(
  clientId: string,
  identity: PullRequestViewIdentity,
  draftId: string,
  change: { text?: string; general?: boolean },
): Promise<PullRequestReviewDraft> {
  const { data, error } = await createAdminClient().PUT(DRAFT, {
    params: { path: { clientId, draftId }, query: identityQuery(identity) },
    body: change,
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'ProPR could not save the draft.'))
  return toDraft(data)
}

/** Deletes a draft. */
export async function deletePullRequestReviewDraft(clientId: string, identity: PullRequestViewIdentity, draftId: string): Promise<void> {
  const { error, response } = await createAdminClient().DELETE(DRAFT, {
    params: { path: { clientId, draftId }, query: identityQuery(identity) },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'ProPR could not delete the draft.'))
}

/** Deletes every draft of the review. */
export async function discardPullRequestReview(clientId: string, identity: PullRequestViewIdentity): Promise<void> {
  const { error, response } = await createAdminClient().DELETE(DRAFTS, {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'ProPR could not discard your review.'))
}

/** Posts one draft now with the personal token of the user. */
export async function postPullRequestReviewDraft(
  clientId: string,
  identity: PullRequestViewIdentity,
  draftId: string,
): Promise<PullRequestCommentResult> {
  return sendWrite(
    () => createAdminClient().POST('/clients/{clientId}/pull-requests/view/review-drafts/{draftId}/post', {
      params: { path: { clientId, draftId }, query: identityQuery(identity) },
    }),
    'ProPR could not post the draft.',
    'ProPR received no answer to the comment. Check whether the comment appears before you post it again.',
  )
}

const SUBMISSION_UNANSWERED =
  'ProPR received no answer to your submission, so some of your comments can exist already. Check the conversation before you submit the drafts that remain.'

/**
 * Posts the given drafts of the review one after the other. A draft that is not among them stays in the review. Returns the refusal when ProPR refuses the whole review, such as
 * without the license for pull request actions.
 */
export async function submitPullRequestReview(
  clientId: string,
  identity: PullRequestViewIdentity,
  draftIds: string[],
): Promise<PullRequestReviewSubmission | PullRequestCommentRefusal> {
  const { data, error, response } = await createAdminClient().POST('/clients/{clientId}/pull-requests/view/review-drafts/submit', {
    params: { path: { clientId }, query: identityQuery(identity) },
    body: { draftIds },
  }).catch(() => {
    throw new Error(SUBMISSION_UNANSWERED)
  })
  if (!data) {
    const refusal = readRefusal(response, error)
    if (refusal) return refusal
    throw new Error(getApiErrorMessage(error, 'ProPR could not submit your review.'))
  }
  return {
    results: (data.results ?? []).map((entry) => ({
      draftId: entry.draftId ?? '',
      result: entry.written
        ? { written: true, commentId: entry.written.commentId ?? null, threadKey: entry.written.threadKey ?? null }
        : toRefusal(entry.refused ?? {}),
    })),
    drafts: (data.drafts ?? []).map(toDraft),
  }
}
