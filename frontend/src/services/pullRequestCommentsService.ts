// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'
import { ELEVATION_REQUIRED_CODE } from '@/services/elevationRequirement'
import type { ScmProvider } from '@/services/pullRequestHubService'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import { UNLICENSED_CODE, unlicensedMessageOf } from '@/features/pull-requests/pullRequestActionsLicense'

type GeneratedAccess = components['schemas']['PullRequestCommentAccessResponse']
export type GeneratedWritten = components['schemas']['PullRequestCommentWrittenResponse']
export type GeneratedRefused = components['schemas']['PullRequestCommentRefusedResponse']

/** The personal token with which ProPR writes the comments of the user, and the account under which they appear. */
export interface PullRequestCommentToken {
  credentialId: string
  displayName: string
  accountLogin: string
}

/** Whether the user can comment on the pull request in the client, with which token, and which statuses the provider accepts. */
export interface PullRequestCommentAccess {
  canComment: boolean
  /** Why the user cannot comment, such as `comment_role` or `no_covering_token`; null when the user can comment. */
  code: string | null
  /** What the user needs to know or do when the user cannot comment. */
  message: string | null
  provider: ScmProvider
  token: PullRequestCommentToken | null
  /** The thread statuses that the user can set on this provider, in the names of the API, such as `wontFix`. */
  statuses: string[]
  /** Why the provider offers no status change, when it offers none. */
  statusNote: string | null
  /** The kinds of thread in which the user can edit own comments, such as `general`, `file` and on GitHub `reviewSummary`. */
  editableThreadKinds: string[]
  /** The kinds of thread in which the user can delete own comments. */
  deletableThreadKinds: string[]
}

/** A write that the provider confirmed. */
export interface PullRequestCommentWritten {
  written: true
  /** The provider identifier of the new, edited or deleted comment; null for a status change. */
  commentId: string | null
  /**
   * The key of the thread that holds the comment or whose status changed. After a deletion, the key of the thread that
   * holds the other comments of the thread, which changes on Forgejo when the first comment of a thread on a line is
   * deleted, and null when no comment remains.
   */
  threadKey: string | null
}

/** A write that ProPR or the provider refused, or whose outcome the provider did not confirm. */
export interface PullRequestCommentRefusal {
  written: false
  code: string
  message: string
  /** For `throttled`, the seconds to wait before the next write. */
  retryAfterSeconds: number | null
  /** The HTTP status of the provider's answer, when the provider answered. */
  providerStatus: number | null
}

export type PullRequestCommentResult = PullRequestCommentWritten | PullRequestCommentRefusal

/** The status names of the API. Azure DevOps accepts all of them, GitHub and GitLab `active` and `fixed`. */
export type PullRequestThreadStatusName = 'active' | 'pending' | 'fixed' | 'wontFix' | 'closed' | 'byDesign'

/** The query parameters that name the pull request of a request. */
export function identityQuery(identity: PullRequestViewIdentity) {
  return { provider: identity.provider, host: identity.host, repository: identity.repository, number: identity.number }
}

function toAccess(access: GeneratedAccess): PullRequestCommentAccess {
  const token = access.token
  return {
    canComment: access.canComment ?? false,
    code: access.code ?? null,
    message: access.message ?? null,
    provider: access.provider ?? 'forgejo',
    token: token?.credentialId
      ? { credentialId: token.credentialId, displayName: token.displayName ?? '', accountLogin: token.accountLogin ?? '' }
      : null,
    statuses: access.statuses ?? [],
    statusNote: access.statusNote ?? null,
    editableThreadKinds: access.editableThreadKinds ?? [],
    deletableThreadKinds: access.deletableThreadKinds ?? [],
  }
}

/** The refusal of one write, as the API describes it in an error answer and in the result of a submitted review. */
export function toRefusal(refused: GeneratedRefused, retryAfterSeconds: number | null = refused.retryAfterSeconds ?? null): PullRequestCommentRefusal {
  const fallback = refused.code === ELEVATION_REQUIRED_CODE
    ? 'This pull request belongs to a tenant. Start an elevation for the client to comment on it.'
    : 'The provider did not accept the write.'
  return {
    written: false,
    code: refused.code ?? '',
    message: refused.error?.trim() || fallback,
    retryAfterSeconds: retryAfterSeconds != null ? Math.max(1, retryAfterSeconds) : null,
    providerStatus: refused.providerStatus ?? null,
  }
}

// The API answers a refusal with a code and a message: 403 for the role, the tenant switch, the token and a comment of
// another account, 404 for a thread or a comment that no longer exists, 409 when ProPR cannot read the pull request live
// or the thread or the comment takes no such action, 429 when the provider limits the account, and 502 when the
// provider refused, did not confirm or could not be reached.
// A platform administrator without an elevation gets 403 with the code `elevation_required`. An installation whose
// license does not cover pull request actions gets 409 with the payload of an unavailable capability, which the reader
// reports with the code `unlicensed`. Any other answer, and a 404 without a code, which means that the client does not
// reach the pull request, is a failed request.
export function readRefusal(response: Response, error: unknown): PullRequestCommentRefusal | null {
  const unlicensed = unlicensedMessageOf(response, error)
  if (unlicensed) return { written: false, code: UNLICENSED_CODE, message: unlicensed, retryAfterSeconds: null, providerStatus: null }
  if (![403, 404, 409, 429, 502].includes(response.status) || !error || typeof error !== 'object') return null
  const refused = error as GeneratedRefused
  if (!refused.code) return null
  const header = Number.parseInt(response.headers.get('Retry-After') ?? '', 10)
  const retryAfterSeconds = refused.retryAfterSeconds ?? (response.status === 429 && Number.isFinite(header) ? header : null)
  return toRefusal(refused, retryAfterSeconds)
}

function toResult(data: GeneratedWritten | undefined, error: unknown, response: Response, fallback: string): PullRequestCommentResult {
  if (response.ok && data) {
    return { written: true, commentId: data.commentId ?? null, threadKey: data.threadKey ?? null }
  }
  const refusal = readRefusal(response, error)
  if (refusal) return refusal
  throw new Error(getApiErrorMessage(error, fallback))
}

// A request that ends without an answer, such as after a network failure, may have reached ProPR and the provider. Its
// outcome is unknown, so the result is an unconfirmed write: the caller keeps the draft and reads the conversation again.
export async function sendWrite(
  request: () => Promise<{ data?: GeneratedWritten; error?: unknown; response: Response }>,
  fallback: string,
  unanswered: string,
): Promise<PullRequestCommentResult> {
  let answer: { data?: GeneratedWritten; error?: unknown; response: Response }
  try {
    answer = await request()
  } catch {
    return { written: false, code: 'write_unconfirmed', message: unanswered, retryAfterSeconds: null, providerStatus: null }
  }
  return toResult(answer.data, answer.error, answer.response, fallback)
}

/**
 * Reads whether the user can comment on the pull request in the client. Returns null when the client does not reach the
 * pull request.
 */
export async function getPullRequestCommentAccess(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestCommentAccess | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/comment-access', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw new Error(getApiErrorMessage(error, 'ProPR could not check whether you can comment.'))
  return toAccess(data)
}

/**
 * The lines of a changed file that a comment starts a thread on: the revision and the path of the file list, the side
 * and the line, for a range its first line, for a context line its line on the old side, and for a selection its
 * columns and its text, which ProPR appends as a quote.
 */
export type PullRequestCommentAnchor = components['schemas']['PullRequestCommentAnchorRequest']

/**
 * Posts a comment on the pull request with the personal token of the user: a general comment, or with an anchor a new
 * thread on lines of a changed file. A comment on lines is refused with `revision_changed` when the pull request has new
 * commits, with `line_outside_diff` when the lines are not part of one hunk of the diff, and with `anchor_refused` when
 * the provider refuses the position.
 */
export async function postPullRequestComment(
  clientId: string,
  identity: PullRequestViewIdentity,
  text: string,
  anchor: PullRequestCommentAnchor | null = null,
): Promise<PullRequestCommentResult> {
  return sendWrite(
    () => createAdminClient().POST('/clients/{clientId}/pull-requests/view/comments', {
      params: { path: { clientId }, query: identityQuery(identity) },
      body: anchor ? { text, anchor } : { text },
    }),
    'ProPR could not post the comment.',
    'ProPR received no answer to the comment. Check whether the comment appears before you post it again.',
  )
}

/** Posts a reply to a thread of the pull request. `threadKey` is the `threadId` of the thread in the conversation. */
export async function replyToPullRequestThread(
  clientId: string,
  identity: PullRequestViewIdentity,
  threadKey: string,
  text: string,
): Promise<PullRequestCommentResult> {
  return sendWrite(
    () => createAdminClient().POST('/clients/{clientId}/pull-requests/view/comments/replies', {
      params: { path: { clientId }, query: identityQuery(identity) },
      body: { threadKey, text },
    }),
    'ProPR could not post the reply.',
    'ProPR received no answer to the reply. Check whether the reply appears before you post it again.',
  )
}

/** Changes the status of a thread of the pull request. */
export async function setPullRequestThreadStatus(
  clientId: string,
  identity: PullRequestViewIdentity,
  threadKey: string,
  status: PullRequestThreadStatusName,
): Promise<PullRequestCommentResult> {
  return sendWrite(
    () => createAdminClient().PUT('/clients/{clientId}/pull-requests/view/comments/status', {
      params: { path: { clientId }, query: identityQuery(identity) },
      body: { threadKey, status },
    }),
    'ProPR could not change the status of the thread.',
    'ProPR received no answer to the status change. Check the status of the thread before you change it again.',
  )
}

/**
 * Replaces the text of a comment of the user. ProPR edits only a comment whose author is the account of the user's
 * token, and refuses another comment with `not_own_comment` and a comment that no longer exists with `comment_not_found`.
 */
export async function editOwnPullRequestComment(
  clientId: string,
  identity: PullRequestViewIdentity,
  threadKey: string,
  commentId: string,
  text: string,
): Promise<PullRequestCommentResult> {
  return sendWrite(
    () => createAdminClient().PUT('/clients/{clientId}/pull-requests/view/comments/own', {
      params: { path: { clientId }, query: identityQuery(identity) },
      body: { threadKey, commentId, text },
    }),
    'ProPR could not save the comment.',
    'ProPR received no answer to the edit. Check the text of the comment before you save it again.',
  )
}

/**
 * Deletes a comment of the user. The result carries the key of the thread that holds the other comments of the thread
 * after the deletion, or null when no comment remains. The refusals are those of an edit.
 */
export async function deleteOwnPullRequestComment(
  clientId: string,
  identity: PullRequestViewIdentity,
  threadKey: string,
  commentId: string,
): Promise<PullRequestCommentResult> {
  return sendWrite(
    () => createAdminClient().DELETE('/clients/{clientId}/pull-requests/view/comments/own', {
      params: { path: { clientId }, query: { ...identityQuery(identity), threadKey, commentId } },
    }),
    'ProPR could not delete the comment.',
    'ProPR received no answer to the deletion. Check whether the comment still appears before you delete it again.',
  )
}
