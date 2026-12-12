// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'
import { ELEVATION_REQUIRED_CODE } from '@/services/elevationRequirement'
import type { PullRequestCommentToken } from '@/services/pullRequestCommentsService'
import type { CodeReviewState, ScmProvider } from '@/services/pullRequestHubService'
import type { PullRequestViewLiveFailure, PullRequestViewRevision } from '@/services/pullRequestViewService'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import { UNLICENSED_CODE, unlicensedMessageOf } from '@/features/pull-requests/pullRequestActionsLicense'

type GeneratedAccess = components['schemas']['PullRequestActionAccessResponse']
type GeneratedReadiness = components['schemas']['PullRequestReadinessResponse']
type GeneratedRevision = components['schemas']['PullRequestViewRevisionResponse']
type GeneratedResult = components['schemas']['PullRequestActionResultResponse']
type GeneratedRefused = components['schemas']['PullRequestActionRefusedResponse']
type GeneratedMergeOptions = components['schemas']['PullRequestMergeOptionsResponse']

/** The votes of the API: `approve`, `approveWithSuggestions`, `waitForAuthor`, `requestChanges`, `reject` and `reset`. */
export type PullRequestVoteName = 'approve' | 'approveWithSuggestions' | 'waitForAuthor' | 'requestChanges' | 'reject' | 'reset'

/** Whether the provider can merge the pull request now. */
export type PullRequestMergeability = components['schemas']['PullRequestMergeability']

/** A vote of the vote menu, with whether the user can cast it now. */
export interface PullRequestVoteOption {
  name: string
  /** The label of the provider for the vote, such as Approve with suggestions or Revoke approval. */
  label: string
  available: boolean
  /** Why the user cannot cast the vote, such as `own_pull_request`; null for an available vote. */
  code: string | null
  /** Why the user cannot cast the vote, or for an available vote a note, such as an approval that the policy does not count. */
  message: string | null
  /** Whether the provider requires a text with the vote, as GitHub and Forgejo do for a change request. */
  requiresText: boolean
}

/** A reason why the provider does not merge the pull request now. */
export interface PullRequestReadinessBlocker {
  /** `policy`, `approvals`, `changesRequested`, `checks`, `discussions`, `behind`, `conflicts`, `draft` or `other`. */
  kind: string
  /** The reason as the readiness line shows it, such as a policy or the context of a check. */
  name: string
  /** The status that the provider reports, such as `rejected` or `running`, `expected` for a check that has not reported. */
  status: string | null
}

/** A reviewer of the pull request with the vote that the provider lists. */
export interface PullRequestReadinessReviewer {
  login: string
  displayName: string | null
  /** The vote as the names of the vote menu give it, or null without a vote. */
  vote: string | null
  isRequired: boolean
}

/** A merge strategy that the repository allows, with the label of the provider. */
export interface PullRequestMergeStrategy {
  /** The name of the provider's API, such as `squash` or `rebaseMerge`. */
  name: string
  label: string
}

/** How a GitLab project squashes: `never`, `optional` or `always`. */
export type PullRequestSquashMode = components['schemas']['PullRequestSquashMode']

/** The options of a merge that the repository allows, which decide the fields of the merge dialog. */
export interface PullRequestMergeOptions {
  /** The strategies that the repository allows. On GitLab, the merge method of the project. */
  strategies: PullRequestMergeStrategy[]
  /** The strategy of the repository, otherwise the default of the provider's API, otherwise the first allowed one. */
  defaultStrategy: string | null
  /** The squash setting of a GitLab project, null on the other providers. */
  squash: { mode: PullRequestSquashMode; default: boolean } | null
  /**
   * Whether ProPR can delete the source branch, which it does not for a fork, the default of the repository, and
   * whether the repository deletes merged branches itself.
   */
  deleteSourceBranch: { available: boolean; default: boolean; fixed: boolean }
  /** Whether the provider takes a message for the merge commit. */
  takesMessage: boolean
  /** Whether Azure DevOps can complete the linked work items. */
  transitionWorkItems: boolean
  /** A note on the options, such as strategies that ProPR could not read, or null. */
  note: string | null
}

/** What the header of the PR view needs to know about the pull request at the provider, read with the connection of the client. */
export interface PullRequestReadiness {
  state: CodeReviewState | null
  revision: PullRequestViewRevision | null
  authorLogin: string | null
  reviewers: PullRequestReadinessReviewer[]
  mergeability: PullRequestMergeability
  blockers: PullRequestReadinessBlocker[]
  sourceIsFork: boolean
  /** Whether an Azure DevOps completion of the pull request is queued. */
  completionQueued: boolean
  /** Who set auto-complete on an Azure DevOps pull request, or null. */
  autoCompleteSetBy: string | null
  mergeFailureMessage: string | null
  /** Whether an approval of the author counts, or null when the repository has no such setting or ProPR cannot read it. */
  authorApprovalCounts: boolean | null
  /** The combined state of every check of the head commit on GitHub and Forgejo, such as `success`, or null. */
  checksState: string | null
  /** The merge options of the repository, or null when ProPR has none. */
  mergeOptions: PullRequestMergeOptions | null
}

/** An action on the pull request, such as `merge` or `close`, with the label of the provider and whether the user can take it now. */
export interface PullRequestActionEntry {
  /** `merge`, `close`, `reopen`, `ready` or `draft`. */
  name: string
  /** The label of the provider, such as Complete, Abandon or Mark as ready. */
  label: string
  available: boolean
  /** Why the user cannot take the action, such as `state_changed`; null for an available action. */
  code: string | null
  /** Why the user cannot take the action, or for an available action a note, such as the bypass that a blocked completion needs. */
  message: string | null
}

/** Whether ProPR offers the user a completion despite blocking branch policies, which exists on Azure DevOps only. */
export interface PullRequestBypass {
  available: boolean
  /** Why ProPR does not offer the bypass, such as `bypass_role` or `no_blocking_policy`; null when it does. */
  code: string | null
  message: string | null
}

/** Which votes the user can cast on the pull request in the client, with which token, and the readiness of the pull request. */
export interface PullRequestActionAccess {
  provider: ScmProvider
  /** The personal token with which ProPR votes; the token that the comments of the user use. */
  token: PullRequestCommentToken | null
  /**
   * Why the user can take no action at all, such as `action_role` or `no_covering_token`; null when the rules of the
   * provider decide each vote.
   */
  code: string | null
  message: string | null
  /** Whether the account of the token wrote the pull request. */
  isAuthor: boolean
  /** The current vote of the account of the token, as the names of the vote menu give it, or null. */
  currentVote: string | null
  /** The votes of the provider in the order of the vote menu. */
  votes: PullRequestVoteOption[]
  /** The readiness, or null when ProPR did not read it or the read failed. */
  readiness: PullRequestReadiness | null
  readinessReadAt: string | null
  /** Why the read of the readiness failed, or null. */
  readinessFailure: PullRequestViewLiveFailure | null
  /** The actions on the pull request in the order of the header. */
  actions: PullRequestActionEntry[]
  /** The bypass of branch policies on Azure DevOps, null on the other providers. */
  bypass: PullRequestBypass | null
}

/** The merge that the user chose in the merge dialog. An option that the request leaves out takes the default of the repository. */
export interface PullRequestMergeRequest {
  /** The head commit of the readiness that the merge dialog showed. */
  headSha: string
  strategy?: string
  /** Whether GitLab squashes the commits, for a project that makes squashing optional. */
  squash?: boolean
  deleteSourceBranch?: boolean
  /** The message of the merge commit; without it, the provider writes its default message. */
  message?: string
  /** Whether Azure DevOps completes the linked work items. */
  transitionWorkItems?: boolean
  bypassPolicies?: boolean
  /** The reason of the bypass, 1 to 500 characters. */
  bypassReason?: string
}

/** The actions of the header that change the state of the pull request without a merge. */
export type PullRequestStateActionName = 'close' | 'reopen' | 'ready' | 'draft'

/** An action that the provider confirmed. */
export interface PullRequestActionApplied {
  applied: true
  /**
   * `voted` for a vote, `merged`, `queued` for an Azure DevOps completion that runs later, `closed`, `reopened`, `ready`
   * or `drafted`.
   */
  outcome: string
  /** The access after a new read of the readiness, or null when that read failed. */
  access: PullRequestActionAccess | null
  /** A note on the merge, such as a source branch that the provider did not delete, or null. */
  note: string | null
}

/** An action that ProPR or the provider refused, or whose outcome the provider did not confirm. */
export interface PullRequestActionRefusal {
  applied: false
  code: string
  message: string
  /** For `throttled`, the seconds to wait before the next write. */
  retryAfterSeconds: number | null
  /** The HTTP status of the provider's answer, when the provider answered. */
  providerStatus: number | null
  /** For `revision_changed`, the current revision of the pull request. */
  revision: PullRequestViewRevision | null
  /** For `state_changed`, the current state of the pull request. */
  state: CodeReviewState | null
  /** For `merge_blocked`, the reasons why the provider refused the merge, or null. */
  blockers: PullRequestReadinessBlocker[] | null
}

export type PullRequestActionResult = PullRequestActionApplied | PullRequestActionRefusal

function identityQuery(identity: PullRequestViewIdentity) {
  return { provider: identity.provider, host: identity.host, repository: identity.repository, number: identity.number }
}

function toRevision(revision: GeneratedRevision | null | undefined): PullRequestViewRevision | null {
  if (!revision?.key) return null
  return { key: revision.key, headSha: revision.headSha ?? null, baseSha: revision.baseSha ?? null, iteration: revision.iteration ?? null }
}

function toMergeOptions(options: GeneratedMergeOptions | null | undefined): PullRequestMergeOptions | null {
  if (!options) return null
  const deletion = options.deleteSourceBranch
  return {
    strategies: (options.strategies ?? []).map((strategy) => ({ name: strategy.name ?? '', label: strategy.label ?? strategy.name ?? '' })),
    defaultStrategy: options.defaultStrategy ?? null,
    squash: options.squash ? { mode: options.squash.mode ?? 'never', default: options.squash.default ?? false } : null,
    deleteSourceBranch: { available: deletion?.available ?? false, default: deletion?.default ?? false, fixed: deletion?.fixed ?? false },
    takesMessage: options.takesMessage ?? false,
    transitionWorkItems: options.transitionWorkItems ?? false,
    note: options.note ?? null,
  }
}

function toBlockers(blockers: GeneratedReadiness['blockers']): PullRequestReadinessBlocker[] {
  return (blockers ?? []).map((blocker) => ({ kind: blocker.kind ?? 'other', name: blocker.name ?? '', status: blocker.status ?? null }))
}

function toReadiness(readiness: GeneratedReadiness | null | undefined): PullRequestReadiness | null {
  if (!readiness) return null
  return {
    state: readiness.state ?? null,
    revision: toRevision(readiness.revision),
    authorLogin: readiness.authorLogin ?? null,
    reviewers: (readiness.reviewers ?? []).map((reviewer) => ({
      login: reviewer.login ?? '',
      displayName: reviewer.displayName ?? null,
      vote: reviewer.vote ?? null,
      isRequired: reviewer.isRequired ?? false,
    })),
    mergeability: readiness.mergeability ?? 'unknown',
    blockers: toBlockers(readiness.blockers),
    sourceIsFork: readiness.sourceIsFork ?? false,
    completionQueued: readiness.completionQueued ?? false,
    autoCompleteSetBy: readiness.autoCompleteSetBy ?? null,
    mergeFailureMessage: readiness.mergeFailureMessage ?? null,
    authorApprovalCounts: readiness.authorApprovalCounts ?? null,
    checksState: readiness.checksState ?? null,
    mergeOptions: toMergeOptions(readiness.mergeOptions),
  }
}

function toAccess(access: GeneratedAccess): PullRequestActionAccess {
  const token = access.token
  return {
    provider: access.provider ?? 'forgejo',
    token: token?.credentialId
      ? { credentialId: token.credentialId, displayName: token.displayName ?? '', accountLogin: token.accountLogin ?? '' }
      : null,
    code: access.code ?? null,
    message: access.message ?? null,
    isAuthor: access.isAuthor ?? false,
    currentVote: access.currentVote ?? null,
    votes: (access.votes ?? []).map((vote) => ({
      name: vote.name ?? '',
      label: vote.label ?? vote.name ?? '',
      available: vote.available ?? false,
      code: vote.code ?? null,
      message: vote.message ?? null,
      requiresText: vote.requiresText ?? false,
    })),
    readiness: toReadiness(access.readiness),
    readinessReadAt: access.readinessReadAt ?? null,
    readinessFailure: access.readinessFailure ?? null,
    actions: (access.actions ?? []).map((action) => ({
      name: action.name ?? '',
      label: action.label ?? action.name ?? '',
      available: action.available ?? false,
      code: action.code ?? null,
      message: action.message ?? null,
    })),
    // The document declares the bypass as always present, but ProPR leaves it out outside Azure DevOps.
    bypass: access.bypass ? { available: access.bypass.available ?? false, code: access.bypass.code ?? null, message: access.bypass.message ?? null } : null,
  }
}

type WriteAction = 'vote' | 'merge' | 'state'

// The texts of a refusal without a message of the API.
const WRITE_TEXTS: Record<WriteAction, { verb: string; refused: string }> = {
  vote: { verb: 'vote on', refused: 'The provider did not accept the vote.' },
  merge: { verb: 'merge', refused: 'The provider did not merge the pull request.' },
  state: { verb: 'change', refused: 'The provider did not change the pull request.' },
}

// The outcome of each state action, which the answer of the API carries as well.
const STATE_OUTCOMES: Record<PullRequestStateActionName, string> = { close: 'closed', reopen: 'reopened', ready: 'ready', draft: 'drafted' }

// The API answers a refusal with a code and a message: 403 for the role, the tenant switch, the token and a bypass
// without the role, 409 when ProPR cannot read the pull request live, the head commit or the state changed, the provider
// refuses the vote to the author or has no such vote or action, or the merge is blocked, 429 when the provider limits
// the account, 502 when the provider refused, did not confirm or could not be reached, and 503 when ProPR could not
// record a bypass in the audit history. A platform administrator without an elevation gets 403 with the code
// `elevation_required`. An installation whose license does not cover pull request actions gets 409 with the payload of
// an unavailable capability, which the reader reports with the code `unlicensed`. Any other answer, such as a 400 for a
// request that ProPR does not accept or a 404 when the client does not reach the pull request, is a failed request.
function readRefusal(response: Response, error: unknown, action: WriteAction): PullRequestActionRefusal | null {
  const unlicensed = unlicensedMessageOf(response, error)
  if (unlicensed) {
    return {
      applied: false,
      code: UNLICENSED_CODE,
      message: unlicensed,
      retryAfterSeconds: null,
      providerStatus: null,
      revision: null,
      state: null,
      blockers: null,
    }
  }
  if (![403, 409, 429, 502, 503].includes(response.status) || !error || typeof error !== 'object') return null
  const refused = error as GeneratedRefused
  if (!refused.code) return null
  const header = Number.parseInt(response.headers.get('Retry-After') ?? '', 10)
  const retryAfterSeconds = refused.retryAfterSeconds ?? (response.status === 429 && Number.isFinite(header) ? header : null)
  const fallback = refused.code === ELEVATION_REQUIRED_CODE
    ? `This pull request belongs to a tenant. Start an elevation for the client to ${WRITE_TEXTS[action].verb} it.`
    : WRITE_TEXTS[action].refused
  return {
    applied: false,
    code: refused.code,
    message: refused.error?.trim() || fallback,
    retryAfterSeconds: retryAfterSeconds != null ? Math.max(1, retryAfterSeconds) : null,
    providerStatus: refused.providerStatus ?? null,
    revision: toRevision(refused.revision),
    state: refused.state ?? null,
    blockers: refused.blockers ? toBlockers(refused.blockers) : null,
  }
}

/**
 * Reads which votes the user can cast on the pull request in the client, and the readiness of the pull request. With
 * `fresh`, ProPR reads the readiness from the provider again when it is older than ten seconds. Returns null when the
 * client does not reach the pull request.
 */
export async function getPullRequestActionAccess(
  clientId: string,
  identity: PullRequestViewIdentity,
  fresh = false,
): Promise<PullRequestActionAccess | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/action-access', {
    params: { path: { clientId }, query: { ...identityQuery(identity), ...(fresh ? { fresh: true } : {}) } },
  })
  if (response.status === 404) return null
  if (!data) throw new Error(getApiErrorMessage(error, 'ProPR could not check which actions you can take on this pull request.'))
  return toAccess(data)
}

/**
 * Casts the vote of the user on the pull request with the user's personal token, or withdraws it with `reset`. Every
 * vote except `reset` carries the head commit that the user saw, and ProPR refuses it with `revision_changed` when the
 * pull request has new commits. `text` is the text of a change request where the provider requires one.
 */
export async function castPullRequestVote(
  clientId: string,
  identity: PullRequestViewIdentity,
  vote: PullRequestVoteName,
  headSha: string | null,
  text: string | null = null,
): Promise<PullRequestActionResult> {
  let answer: { data?: GeneratedResult; error?: unknown; response: Response }
  try {
    answer = await createAdminClient().PUT('/clients/{clientId}/pull-requests/view/vote', {
      params: { path: { clientId }, query: identityQuery(identity) },
      body: { vote, ...(headSha ? { headSha } : {}), ...(text !== null ? { text } : {}) },
    })
  } catch {
    // A request that ends without an answer may have reached ProPR and the provider, so its outcome is unknown.
    return unconfirmed('ProPR received no answer to the vote. Check your vote in the header before you vote again.')
  }
  const { data, error, response } = answer
  if (response.ok && data) return appliedOf(data, 'voted')
  const refusal = readRefusal(response, error, 'vote')
  if (refusal) return refusal
  // A server error without a refusal code can follow a vote that the provider recorded, such as for a platform
  // administrator whose elevation ended during the vote, so its outcome is unknown as well.
  if (response.status >= 500) {
    return unconfirmed('ProPR could not confirm the vote. Check your vote in the header before you vote again.')
  }
  throw new Error(getApiErrorMessage(error, 'ProPR could not send the vote.'))
}

/**
 * Merges the pull request with the user's personal token, or on Azure DevOps completes it. The request carries the head
 * commit of the readiness that the merge dialog showed, and ProPR refuses it with `revision_changed` when the pull
 * request has new commits. Azure DevOps can queue the completion, and the answer is then `queued`.
 */
export async function mergePullRequest(
  clientId: string,
  identity: PullRequestViewIdentity,
  request: PullRequestMergeRequest,
): Promise<PullRequestActionResult> {
  let answer: { data?: GeneratedResult; error?: unknown; response: Response }
  try {
    answer = await createAdminClient().POST('/clients/{clientId}/pull-requests/view/merge', {
      params: { path: { clientId }, query: identityQuery(identity) },
      body: request,
    })
  } catch {
    return unconfirmed('ProPR received no answer to the merge. Check the state of the pull request before you merge again.')
  }
  const { data, error, response } = answer
  if (response.ok && data) return appliedOf(data, 'merged')
  const refusal = readRefusal(response, error, 'merge')
  if (refusal) return refusal
  if (response.status >= 500) {
    return unconfirmed('ProPR could not confirm the merge. Check the state of the pull request before you merge again.')
  }
  throw new Error(getApiErrorMessage(error, 'ProPR could not send the merge.'))
}

/**
 * Closes, reopens, publishes or converts the pull request to a draft with the user's personal token; on Azure DevOps the
 * close abandons and the reopening reactivates the pull request. The request carries no head commit, because the state
 * of a pull request does not depend on its code.
 */
export async function changePullRequestState(
  clientId: string,
  identity: PullRequestViewIdentity,
  action: PullRequestStateActionName,
): Promise<PullRequestActionResult> {
  const path = `/clients/{clientId}/pull-requests/view/${action}` as const
  let answer: { data?: GeneratedResult; error?: unknown; response: Response }
  try {
    answer = await createAdminClient().POST(path, { params: { path: { clientId }, query: identityQuery(identity) } })
  } catch {
    return unconfirmed('ProPR received no answer. Check the state of the pull request before you try again.')
  }
  const { data, error, response } = answer
  if (response.ok && data) return appliedOf(data, STATE_OUTCOMES[action])
  const refusal = readRefusal(response, error, 'state')
  if (refusal) return refusal
  if (response.status >= 500) {
    return unconfirmed('ProPR could not confirm the change. Check the state of the pull request before you try again.')
  }
  throw new Error(getApiErrorMessage(error, 'ProPR could not send the change of the pull request.'))
}

// The state and the access of the answer are null when ProPR could not read the pull request again after the write.
function appliedOf(data: GeneratedResult, outcome: string): PullRequestActionApplied {
  return {
    applied: true,
    outcome: data.outcome ?? outcome,
    access: data.access ? toAccess(data.access) : null,
    note: data.note ?? null,
  }
}

function unconfirmed(message: string): PullRequestActionRefusal {
  return { applied: false, code: 'write_unconfirmed', message, retryAfterSeconds: null, providerStatus: null, revision: null, state: null, blockers: null }
}
