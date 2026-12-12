// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock data of the votes of users in the PR view. The votes act for the persona of the comment mocks: alice holds the
// role Client user and the personal tokens of the comment mocks, so she votes with the token that her comments use, and
// victor holds the role Client viewer, so `action-access` answers action_role for him. The votes and the rules of each
// provider follow ProPR: the five votes of Azure DevOps, Approve, Request changes and its withdrawal on GitLab, and
// Approve and Request changes without a reset on GitHub and Forgejo, where a change request needs a text. GitHub and
// Forgejo refuse every vote of the author, and Azure DevOps disables voting on a draft. Without the capability
// pull-request-actions of the license mocks, `action-access` answers unlicensed and keeps the readiness, and a vote answers
// 409 with the payload of an unavailable capability.
//
// `action-access` also lists the actions on the pull request under the labels of each provider, with the rules of
// ProPR: the state decides, and a merge also needs no queued completion, no conflicts and no blockers. An available
// conversion to a draft on Azure DevOps carries the note that Azure DevOps removes all votes, and an available
// publishing or conversion on Forgejo the note that ProPR changes the title. The bypass of branch policies exists on
// Azure DevOps only. alice holds the role Client user, so she is refused it with bypass_role where a blocking policy keeps
// the completion back, until POST {base}/__mock/pull-requests/view/action-role?role=clientAdministrator gives her the
// role Client administrator through a membership; role=clientUser takes it back. The readiness carries the merge options
// of the repository and the queued completion of the merge mocks, and a read of action-access counts against a queued
// completion. A draft carries the blocker of a draft, so the readiness follows a publishing and a conversion to a draft.
// The merge mocks answer the merge, and the state action mocks the close, the reopening, the publishing and the
// conversion to a draft.
//
// POST {base}/__mock/pull-requests/view/vote-outcome?code=… sets the answer of the next vote: revision_changed, which
// pushes a commit to the pull request first, so the answer carries the new revision, own_pull_request, or
// token_permission.
//
// The votes of alice stay in the local storage of the browser per pull request, as the comments do, and hold in every
// client that reaches the pull request. The reviewers of the pull request list and of the PR view list her vote, and the
// conversation lists each vote as the provider does: an activity entry on Azure DevOps and GitLab, a review on GitHub
// and Forgejo, with the text of a change request. The readiness follows her vote where ProPR's readiness would: her
// approval counts toward the required approvals, and her change request blocks a GitLab merge request.

import { http, HttpResponse, delay } from 'msw'
import { mockPersonalToken, mockPersona, mockTokenRefused, readMockState, writeMockState } from '@/mocks/pullRequestCommentMocks'
import { advanceQueuedCompletion, mockCompletionQueued, mockMergeOptions } from '@/mocks/pullRequestStateMocks'
import { mockUnlicensedAccess, mockUnlicensedWrite } from '@/mocks/pullRequestLicenseMocks'

type Provider = 'azureDevOps' | 'github' | 'gitLab' | 'forgejo'
type IndexVote = 'none' | 'approved' | 'approvedWithSuggestions' | 'waitingForAuthor' | 'changesRequested'
type Outcome = 'revision_changed' | 'own_pull_request' | 'token_permission'

const OUTCOMES: Outcome[] = ['revision_changed', 'own_pull_request', 'token_permission']
const VOTES_PREFIX = 'propr.mock.votes.'
const OUTCOME_KEY = 'propr.mock.voteOutcome'
const ROLE_KEY = 'propr.mock.actionRole'
const ROLES = ['clientUser', 'clientAdministrator'] as const
const TEXT_LIMIT = 8_000
const ACCOUNT = { login: 'alice', displayName: 'Alice Example' }
const PROVIDER_NAMES: Record<Provider, string> = { azureDevOps: 'Azure DevOps', github: 'GitHub', gitLab: 'GitLab', forgejo: 'Forgejo' }
const ALL_VOTES = ['approve', 'approveWithSuggestions', 'waitForAuthor', 'requestChanges', 'reject', 'reset']

/** A reviewer of the pull request list. */
export interface MockReviewer {
  person: { login: string; displayName: string }
  vote: IndexVote
  isRequired: boolean
}

/**
 * A reason why the provider does not merge the pull request now. A blocker of the required approvals counts the
 * approvals without a vote of alice and names them as ProPR does.
 */
type MockBlocker =
  | { kind: string; name: string; status?: string | null }
  | { kind: 'approvals'; given: number; required: number }

/** The readiness of a pull request without its state, revision and votes. */
interface MockReadiness {
  mergeability: 'mergeable' | 'blocked' | 'conflicts' | 'checking' | 'unknown'
  blockers: MockBlocker[]
  checksState?: string | null
  autoCompleteSetBy?: string | null
  completionQueued?: boolean
  authorApprovalCounts?: boolean | null
}

/** The pull request of a vote request in the client of the path, as the PR view mocks find it. */
export interface VoteTarget {
  provider: Provider
  hostBaseUrl: string
  repositoryId: string
  number: number
  clientName: string
  /** The current title, which marks a draft on Forgejo. */
  title?: string
  /** The owner or group of the repository, which a missing token names. */
  owner: string
  /** Whether the client reads the pull request live. */
  live: boolean
  state: string | null
  authorLogin: string | null
  /** The source branch, which the note on a branch that the provider did not delete names. */
  sourceBranch?: string | null
  /** The reviewers of the pull request list, without the stored votes of alice. */
  reviewers: MockReviewer[]
  revision: () => { key: string; headSha: string | null; baseSha: string | null; iteration: number | null }
  /** Simulates a push and returns the new revision. */
  push: () => { key: string; headSha: string | null; baseSha: string | null; iteration: number | null }
}

/** A vote of alice that the conversation lists. */
interface VoteEvent {
  id: number
  vote: string
  /** The vote before a reset, which decides whether GitLab revoked an approval or removed a change request. */
  previous: string | null
  text: string | null
  at: string
}

interface StoredVotes {
  /** The current vote of alice in the names of the vote menu, or null after a reset. */
  vote: string | null
  events: VoteEvent[]
  /** Whether Azure DevOps removed every vote when the pull request became a draft, so the votes of the mock data are gone. */
  cleared?: boolean
}

interface VoteOffer {
  name: string
  label: string
  requiresText?: boolean
}

// The votes of each provider in the order of the vote menu.
const OFFERS: Record<Provider, VoteOffer[]> = {
  azureDevOps: [
    { name: 'approve', label: 'Approve' },
    { name: 'approveWithSuggestions', label: 'Approve with suggestions' },
    { name: 'waitForAuthor', label: 'Wait for author' },
    { name: 'reject', label: 'Reject' },
    { name: 'reset', label: 'Reset feedback' },
  ],
  github: [
    { name: 'approve', label: 'Approve' },
    { name: 'requestChanges', label: 'Request changes', requiresText: true },
  ],
  gitLab: [
    { name: 'approve', label: 'Approve' },
    { name: 'requestChanges', label: 'Request changes' },
    { name: 'reset', label: 'Revoke approval' },
  ],
  forgejo: [
    { name: 'approve', label: 'Approve' },
    { name: 'requestChanges', label: 'Request changes', requiresText: true },
  ],
}

// The readiness of the pull requests of the mock, by the key of the pull request. A pull request without an entry can be
// merged.
const READINESS: Record<string, MockReadiness> = {
  'forgejo|https://git.example.com|7|42': {
    mergeability: 'blocked',
    blockers: [{ kind: 'approvals', given: 0, required: 1 }, { kind: 'checks', name: 'ci/build', status: 'failure' }],
    checksState: 'failure',
  },
  'forgejo|https://git.example.com|7|39': { mergeability: 'mergeable', blockers: [], checksState: 'success' },
  'forgejo|https://git.example.com|8|15': {
    mergeability: 'blocked',
    blockers: [{ kind: 'draft', name: 'The pull request is a draft.' }, { kind: 'checks', name: 'No status check has reported yet', status: 'expected' }],
    checksState: null,
  },
  'azuredevops|https://dev.azure.com|repo-propr|1187': {
    mergeability: 'blocked',
    blockers: [
      { kind: 'approvals', name: 'Minimum number of reviewers', status: 'rejected' },
      { kind: 'checks', name: 'Build propr-ci', status: 'running' },
    ],
    autoCompleteSetBy: 'Dana Ops',
    authorApprovalCounts: false,
  },
  'azuredevops|https://dev.azure.com|repo-propr|1201': {
    mergeability: 'checking',
    blockers: [],
    authorApprovalCounts: false,
  },
  'github|https://github.com|acme/storefront|7': {
    mergeability: 'conflicts',
    blockers: [
      { kind: 'conflicts', name: 'The branch has conflicts with the target branch.' },
      { kind: 'approvals', name: 'Required approvals are missing' },
    ],
    checksState: 'success',
  },
  'gitlab|https://gitlab.example.com|301|12': {
    mergeability: 'blocked',
    blockers: [{ kind: 'checks', name: 'The pipeline is still running', status: 'running' }],
  },
  'gitlab|https://gitlab.com|402|5': {
    mergeability: 'blocked',
    blockers: [{ kind: 'approvals', given: 0, required: 1 }],
    authorApprovalCounts: null,
  },
}

// The refusals of the providers that the forced outcomes answer, as ProPR passes them on.
const OWN_PULL_REQUEST_MESSAGES: Record<Provider, string> = {
  azureDevOps: 'Azure DevOps does not let authors vote on their own pull requests in this project.',
  github: 'GitHub does not let authors review their own pull requests.',
  gitLab: 'This GitLab project does not let authors approve their own merge requests.',
  forgejo: 'Forgejo does not let authors approve or reject their own pull requests.',
}
const VOTE_ACTIONS: Record<Provider, string> = {
  azureDevOps: 'cast the vote',
  github: 'submit the review',
  gitLab: 'approve the merge request',
  forgejo: 'submit the review',
}
const VOTE_ADVICE: Record<Provider, string> = {
  azureDevOps: 'Voting needs a token with the scope Code (read and write) and an account with the permission Contribute to pull requests on the repository.',
  github: 'Approving and requesting changes need a token with Pull requests read and write on the repository, or the repo scope on a classic token.',
  gitLab: 'Approving and requesting changes need a token with the api scope and an account that may approve the merge request, which is the Developer role or a higher role on GitLab Free.',
  forgejo: 'Approving and requesting changes need a token with the scope write:repository and an account that can review in the repository.',
}

const MERGED: MockReadiness = { mergeability: 'unknown', blockers: [] }
const MERGEABLE: MockReadiness = { mergeability: 'mergeable', blockers: [] }

const hostKey = (host: string) => host.trim().replace(/\/+$/, '').toLowerCase()

/** The key of a pull request at the provider, under which the votes of alice are stored. */
export function mockVoteKey(provider: string, host: string, repositoryId: string, number: number): string {
  return `${provider.toLowerCase()}|${hostKey(host)}|${repositoryId.toLowerCase()}|${number}`
}

function keyOf(target: VoteTarget): string {
  return mockVoteKey(target.provider, target.hostBaseUrl, target.repositoryId, target.number)
}

function storedOf(key: string): StoredVotes | null {
  const stored = readMockState(VOTES_PREFIX + key)
  return stored ? JSON.parse(stored) as StoredVotes : null
}

// The vote of the pull request list as the names of the vote menu give it. The list does not tell a rejection on Azure
// DevOps from a change request, and the other providers know no wait for the author.
function menuVoteOf(provider: string, vote: IndexVote): string | null {
  const azureDevOps = provider.toLowerCase() === 'azuredevops'
  switch (vote) {
    case 'approved':
      return 'approve'
    case 'approvedWithSuggestions':
      return azureDevOps ? 'approveWithSuggestions' : 'approve'
    case 'waitingForAuthor':
      return azureDevOps ? 'waitForAuthor' : null
    case 'changesRequested':
      return azureDevOps ? 'reject' : 'requestChanges'
    default:
      return null
  }
}

function indexVoteOf(vote: string | null): IndexVote {
  switch (vote) {
    case 'approve':
      return 'approved'
    case 'approveWithSuggestions':
      return 'approvedWithSuggestions'
    case 'waitForAuthor':
      return 'waitingForAuthor'
    case 'requestChanges':
    case 'reject':
      return 'changesRequested'
    default:
      return 'none'
  }
}

/**
 * The reviewers of a pull request with the stored vote of alice. A vote adds alice as a reviewer, and a reset leaves
 * her without a vote. The removal of all votes when an Azure DevOps pull request becomes a draft adds no reviewer.
 */
export function withStoredVotes(key: string, reviewers: MockReviewer[]): MockReviewer[] {
  const stored = storedOf(key)
  if (!stored) return reviewers
  const vote = indexVoteOf(stored.vote)
  const listed = stored.cleared ? reviewers.map((reviewer) => ({ ...reviewer, vote: 'none' as const })) : reviewers
  const own = listed.find((reviewer) => reviewer.person.login === ACCOUNT.login)
  if (own) return listed.map((reviewer) => (reviewer === own ? { ...reviewer, vote } : reviewer))
  // Every vote of alice, a reset included, adds an event. Without one she never voted on the pull request.
  if (stored.events.length === 0) return listed
  return [...listed, { person: ACCOUNT, vote, isRequired: false }]
}

/** Removes every vote of the pull request, as Azure DevOps does when the pull request becomes a draft. */
export function clearMockVotes(key: string): void {
  writeMockState(VOTES_PREFIX + key, JSON.stringify({ vote: null, events: storedOf(key)?.events ?? [], cleared: true }))
}

/** The vote summary of the pull request list: a change request outweighs a wait, and a wait outweighs an approval. */
export function summarizeMockVotes(reviewers: MockReviewer[]): 'none' | 'approved' | 'waitingForAuthor' | 'changesRequested' {
  if (reviewers.some((reviewer) => reviewer.vote === 'changesRequested')) return 'changesRequested'
  if (reviewers.some((reviewer) => reviewer.vote === 'waitingForAuthor')) return 'waitingForAuthor'
  if (reviewers.some((reviewer) => reviewer.vote === 'approved' || reviewer.vote === 'approvedWithSuggestions')) return 'approved'
  return 'none'
}

function currentVoteOf(target: VoteTarget): string | null {
  const stored = storedOf(keyOf(target))
  if (stored) return stored.vote
  const own = target.reviewers.find((reviewer) => reviewer.person.login === ACCOUNT.login)
  return own ? menuVoteOf(target.provider, own.vote) : null
}

// The mergeability and the blockers after the vote of alice. Her approval counts toward the required approvals, and the
// blocker of the approvals ends when they are complete. Her change request on GitLab blocks a merge request that GitLab
// could merge otherwise, as `detailed_merge_status` requested_changes does; GitLab names one reason, so a merge request
// that is blocked already keeps its reason. ProPR's readiness of Forgejo derives no blocker from a change request, so a
// change request on Forgejo changes nothing here. A reset restores the readiness of the fixture.
function mergeabilityOf(target: VoteTarget, fixture: MockReadiness) {
  const vote = currentVoteOf(target)
  const approved = vote === 'approve' || vote === 'approveWithSuggestions'
  const blockers = fixture.blockers.flatMap((blocker) => {
    if (!('required' in blocker)) return [{ kind: blocker.kind, name: blocker.name, status: blocker.status ?? null }]
    const given = blocker.given + (approved ? 1 : 0)
    return given >= blocker.required ? [] : [{ kind: 'approvals', name: `${given} of ${blocker.required} required approvals`, status: null }]
  })
  const mergeability = fixture.mergeability === 'blocked' && blockers.length === 0 ? 'mergeable' : fixture.mergeability
  if (mergeability === 'mergeable' && target.provider === 'gitLab' && vote === 'requestChanges') {
    return { mergeability: 'blocked' as const, blockers: [{ kind: 'changesRequested', name: 'A reviewer requested changes', status: null }] }
  }
  return { mergeability, blockers }
}

/** The role of alice in the clients of the mock: Client user, or Client administrator through a membership. */
export function mockActionRole(): (typeof ROLES)[number] {
  return readMockState(ROLE_KEY) === 'clientAdministrator' ? 'clientAdministrator' : 'clientUser'
}

// The readiness of the mock data with the blocker of a draft for a draft, and without it for a pull request that is no
// draft.
function draftAware(fixture: MockReadiness, state: string | null): MockReadiness {
  const others = fixture.blockers.filter((blocker) => blocker.kind !== 'draft')
  if (state === 'draft') return { ...fixture, mergeability: 'blocked', blockers: [{ kind: 'draft', name: 'The pull request is a draft.' }, ...others] }
  return { ...fixture, mergeability: fixture.mergeability === 'blocked' && others.length === 0 ? 'mergeable' : fixture.mergeability, blockers: others }
}

function readinessOf(target: VoteTarget) {
  const fixture = target.state === 'merged' || target.state === 'closed' ? MERGED : READINESS[keyOf(target)] ?? MERGEABLE
  const { mergeability, blockers } = mergeabilityOf(target, draftAware(fixture, target.state))
  const queued = target.state === 'open' && mockCompletionQueued(keyOf(target))
  return {
    state: target.state,
    revision: target.revision(),
    authorLogin: target.authorLogin,
    reviewers: withStoredVotes(keyOf(target), target.reviewers).map((reviewer) => ({
      login: reviewer.person.login,
      displayName: reviewer.person.displayName,
      vote: menuVoteOf(target.provider, reviewer.vote),
      isRequired: reviewer.isRequired,
    })),
    mergeability,
    blockers,
    sourceIsFork: false,
    completionQueued: (fixture.completionQueued ?? false) || queued,
    autoCompleteSetBy: fixture.autoCompleteSetBy ?? null,
    mergeFailureMessage: null,
    authorApprovalCounts: fixture.authorApprovalCounts ?? null,
    checksState: fixture.checksState ?? null,
    mergeOptions: mockMergeOptions(target.provider, target.hostBaseUrl, target.repositoryId),
  }
}

// Why alice cannot cast the vote under the rules of the provider, or null. The order follows ProPR: the state of the
// pull request, a reset without a vote, and the rule for the votes of the author.
function ruleOf(target: VoteTarget, vote: string, current: string | null, isAuthor: boolean, authorApprovalCounts: boolean | null) {
  if (target.state === 'merged') return { code: 'state_changed', message: 'The pull request is merged, so it takes no votes.' }
  if (target.state === 'closed') return { code: 'state_changed', message: 'The pull request is closed, so it takes no votes.' }
  if (target.state === 'draft' && target.provider === 'azureDevOps') {
    return { code: 'state_changed', message: 'Azure DevOps disables voting while the pull request is a draft.' }
  }
  if (vote === 'reset') {
    return current === null ? { code: 'state_changed', message: 'You have not voted on this pull request, so there is no vote to reset.' } : null
  }
  if (!isAuthor) return null
  if (target.provider === 'github') return { code: 'own_pull_request', message: 'GitHub does not let authors review their own pull requests.' }
  if (target.provider === 'forgejo') return { code: 'own_pull_request', message: 'Forgejo does not let authors approve or reject their own pull requests.' }
  if (target.provider === 'gitLab' && vote === 'approve' && authorApprovalCounts === false) {
    return { code: 'own_pull_request', message: 'This GitLab project does not let authors approve their own merge requests.' }
  }
  return null
}

// The refusal of the write access, in the order of ProPR: the license, the role, the live read, the token and a refused
// token.
function accessRefusalOf(target: VoteTarget) {
  const unlicensed = mockUnlicensedAccess()
  if (unlicensed) return unlicensed
  if (mockPersona() === 'victor') {
    return { code: 'action_role', message: `Your role in ${target.clientName} allows reading this pull request. Voting and changing it need the role Client user.` }
  }
  if (!target.live) {
    return { code: 'not_live', message: `${target.clientName} does not cover the repository of this pull request, so voting and changing it are not possible.` }
  }
  const token = mockPersonalToken(target.hostBaseUrl)
  if (!token) {
    return {
      code: 'no_covering_token',
      message: `To vote on and change pull requests, add a source control account for ${target.owner} on ${new URL(target.hostBaseUrl).host} in your settings.`,
    }
  }
  if (mockTokenRefused(target.hostBaseUrl)) {
    return {
      code: 'token_refused',
      message: `${PROVIDER_NAMES[target.provider]} refused your token ${token.displayName} at its last check. Check or replace it in your settings.`,
    }
  }
  return null
}

type ActionName = 'merge' | 'close' | 'reopen' | 'ready' | 'draft'

// The actions in the order of the header of the PR view.
const ACTIONS: ActionName[] = ['merge', 'close', 'reopen', 'ready', 'draft']
const ACTION_LABELS: Record<Provider, Record<ActionName, string>> = {
  azureDevOps: { merge: 'Complete', close: 'Abandon', reopen: 'Reactivate', ready: 'Publish', draft: 'Mark as draft' },
  github: { merge: 'Merge', close: 'Close', reopen: 'Reopen', ready: 'Ready for review', draft: 'Convert to draft' },
  gitLab: { merge: 'Merge', close: 'Close', reopen: 'Reopen', ready: 'Mark as ready', draft: 'Mark as draft' },
  forgejo: { merge: 'Merge', close: 'Close', reopen: 'Reopen', ready: 'Mark as ready', draft: 'Mark as draft' },
}
// The blockers that come from branch policies on Azure DevOps, which a bypass of branch policies clears.
const POLICY_KINDS = ['policy', 'approvals', 'checks', 'discussions', 'changesRequested']
const STATE_RULES: Record<Exclude<ActionName, 'merge'>, Record<string, string>> = {
  close: { merged: 'This pull request is merged, so it cannot be closed.', closed: 'This pull request is already closed.' },
  reopen: {
    merged: 'This pull request is merged, and a merged pull request cannot be reopened.',
    open: 'This pull request is open.',
    draft: 'This pull request is open.',
  },
  ready: {
    open: 'This pull request is not a draft.',
    closed: 'This pull request is closed. Reopen it before you publish it.',
    merged: 'This pull request is merged.',
  },
  draft: {
    draft: 'This pull request is already a draft.',
    closed: 'This pull request is closed. Reopen it before you convert it to a draft.',
    merged: 'This pull request is merged.',
  },
}

type Readiness = ReturnType<typeof readinessOf>
type Refusal = { code: string; message: string }

// Why the state of the pull request does not allow a merge: every provider refuses the merge of a draft, and Azure
// DevOps keeps a queued completion.
function mergeStateRuleOf(readiness: Readiness): Refusal | null {
  switch (readiness.state) {
    case 'merged':
      return { code: 'state_changed', message: 'This pull request is already merged.' }
    case 'closed':
      return { code: 'state_changed', message: 'This pull request is closed. Reopen it before you merge it.' }
    case 'draft':
      return { code: 'state_changed', message: 'This pull request is a draft. Publish it before you merge it.' }
    default:
      return readiness.completionQueued
        ? {
            code: 'completion_queued',
            message: 'The completion of this pull request is already queued. Wait until the provider completes it, or cancel the completion at the provider.',
          }
        : null
  }
}

// Whether ProPR offers alice a completion despite blocking branch policies, in the order of ProPR. As a Client user, a
// blocking policy refuses her the bypass with bypass_role; as a Client administrator through a membership she has it.
function bypassOf(target: VoteTarget, readiness: Readiness | null, refusal: Refusal | null) {
  if (target.provider !== 'azureDevOps') return null
  const unavailable = (code: string, message: string) => ({ available: false, code, message })
  if (refusal) return unavailable(refusal.code, refusal.message)
  if (!readiness) return unavailable('not_live', 'ProPR did not read this pull request, so it cannot tell whether a branch policy blocks it.')
  const state = mergeStateRuleOf(readiness)
  if (state) return unavailable(state.code, state.message)
  if (readiness.mergeability === 'conflicts') {
    return unavailable('merge_conflict', 'The source and the target branch have conflicts, which a bypass of branch policies does not resolve.')
  }
  if (!readiness.blockers.some((blocker) => POLICY_KINDS.includes(blocker.kind))) {
    return unavailable('no_blocking_policy', 'No branch policy blocks the completion, so it needs no bypass.')
  }
  if (mockActionRole() === 'clientAdministrator') return { available: true, code: null, message: null }
  return unavailable('bypass_role', `Bypassing branch policies needs your membership in ${target.clientName} with the role Client administrator.`)
}

// The merge entry: the state of a merge, no conflicts, and no blockers unless the bypass clears every blocker.
function mergeRuleOf(target: VoteTarget, readiness: Readiness, bypassAvailable: boolean): Refusal | null {
  const state = mergeStateRuleOf(readiness)
  if (state) return state
  const provider = PROVIDER_NAMES[target.provider]
  if (readiness.mergeability === 'conflicts') {
    return { code: 'merge_conflict', message: `${provider} reports conflicts between the source and the target branch. Resolve them before you merge.` }
  }
  const cleared = bypassAvailable && readiness.blockers.length > 0 && readiness.blockers.every((blocker) => POLICY_KINDS.includes(blocker.kind))
  if (readiness.mergeability !== 'blocked' || cleared) return null
  return {
    code: 'merge_blocked',
    message: readiness.blockers.length === 0
      ? `${provider} does not merge the pull request now.`
      : `${provider} does not merge the pull request now: ${readiness.blockers.map((blocker) => blocker.name).join('; ')}.`,
  }
}

// Why alice cannot take the action on the pull request that passed the write access, or null.
function actionRuleOf(target: VoteTarget, name: ActionName, readiness: Readiness, bypassAvailable: boolean): Refusal | null {
  if (name === 'merge') return mergeRuleOf(target, readiness, bypassAvailable)
  const message = STATE_RULES[name][readiness.state ?? '']
  return message ? { code: 'state_changed', message } : null
}

/** The note of an available action: the bypass of a blocked completion, the votes of a new Azure DevOps draft, the title on Forgejo. */
function actionNoteOf(target: VoteTarget, name: ActionName, readiness: Readiness | null): string | null {
  if (name === 'merge' && readiness?.mergeability === 'blocked') {
    return 'Blocking branch policies keep the completion back. You can complete the pull request with a bypass of the branch policies and a reason.'
  }
  if (target.provider === 'azureDevOps' && name === 'draft') return 'Azure DevOps removes all votes of the pull request when it becomes a draft.'
  if (target.provider === 'forgejo' && (name === 'ready' || name === 'draft')) {
    return 'Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.'
  }
  return null
}

/** The actions of the header with their availability for alice. */
function actionsOf(target: VoteTarget, readiness: Readiness | null, refusal: Refusal | null, bypassAvailable: boolean) {
  return ACTIONS.map((name) => {
    const rule = refusal
      ?? (readiness ? actionRuleOf(target, name, readiness, bypassAvailable) : { code: 'not_live', message: 'ProPR cannot read this pull request live now.' })
    const note = rule ? null : actionNoteOf(target, name, readiness)
    return { name, label: ACTION_LABELS[target.provider][name], available: !rule, code: rule?.code ?? null, message: rule?.message ?? note }
  })
}

/** The answer of `GET …/action-access` for the persona. */
export function mockActionAccess(target: VoteTarget) {
  return accessOf(target)
}

function accessOf(target: VoteTarget) {
  const token = mockPersonalToken(target.hostBaseUrl)
  const refusal = accessRefusalOf(target)
  const offers = OFFERS[target.provider]
  const readiness = target.live ? readinessOf(target) : null
  const base = {
    provider: target.provider,
    token: token && mockPersona() === 'alice' ? token : null,
    readiness,
    readinessReadAt: readiness ? new Date().toISOString() : null,
    readinessFailure: null,
  }
  const bypass = bypassOf(target, readiness, refusal)
  if (refusal) {
    return {
      ...base,
      code: refusal.code,
      message: refusal.message,
      isAuthor: false,
      currentVote: null,
      votes: offers.map((offer) => ({ ...offer, requiresText: offer.requiresText ?? false, available: false, code: refusal.code, message: refusal.message })),
      actions: actionsOf(target, readiness, refusal, false),
      bypass,
    }
  }
  const isAuthor = target.authorLogin?.toLowerCase() === ACCOUNT.login
  const current = currentVoteOf(target)
  const authorApprovalCounts = readiness?.authorApprovalCounts ?? null
  return {
    ...base,
    code: null,
    message: null,
    isAuthor,
    currentVote: current,
    votes: offers.map((offer) => {
      // GitLab withdraws a change request with another label than an approval.
      const label = target.provider === 'gitLab' && offer.name === 'reset' && current === 'requestChanges' ? 'Remove change request' : offer.label
      const rule = ruleOf(target, offer.name, current, isAuthor, authorApprovalCounts)
      const note = !rule && target.provider === 'azureDevOps' && isAuthor && authorApprovalCounts === false
        && (offer.name === 'approve' || offer.name === 'approveWithSuggestions')
        ? 'Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes.'
        : null
      return {
        name: offer.name,
        label,
        available: !rule,
        code: rule?.code ?? null,
        message: rule?.message ?? note,
        requiresText: offer.requiresText ?? false,
      }
    }),
    actions: actionsOf(target, readiness, null, bypass?.available ?? false),
    bypass,
  }
}

const refusal = (status: number, code: string, error: string, extra: Record<string, unknown> = {}) =>
  HttpResponse.json({ error, code, retryAfterSeconds: null, providerStatus: null, ...extra }, { status })

// The checks of ProPR before it looks for a token. Returns the message of the 400 answer, or null.
function invalid(provider: Provider, body: { vote?: unknown; headSha?: unknown; text?: unknown }): string | null {
  const vote = typeof body.vote === 'string' ? body.vote : ''
  if (!ALL_VOTES.includes(vote)) return `Unknown vote. Send one of ${ALL_VOTES.join(', ')}.`
  const head = typeof body.headSha === 'string' ? body.headSha.trim() : ''
  if (vote !== 'reset' && !/^([0-9a-f]{40}|[0-9a-f]{64})$/i.test(head)) return 'Send the full head commit of the revision that you voted on in headSha.'
  const text = typeof body.text === 'string' && body.text.trim() ? body.text : null
  if (text && text.length > TEXT_LIMIT) return 'The text of a vote can have at most 8000 characters.'
  const offer = OFFERS[provider].find((candidate) => candidate.name === vote)
  if (offer?.requiresText && !text) return `${PROVIDER_NAMES[provider]} requires a text with this vote.`
  if (offer && !offer.requiresText && text) return `${PROVIDER_NAMES[provider]} takes no text with this vote. Post the text as a comment.`
  return null
}

function store(target: VoteTarget, vote: string, text: string | null): void {
  const key = keyOf(target)
  const stored: StoredVotes = storedOf(key) ?? { vote: null, events: [] }
  const event: VoteEvent = { id: 9500 + stored.events.length, vote, previous: currentVoteOf(target), text, at: new Date().toISOString() }
  const next: StoredVotes = { ...stored, vote: vote === 'reset' ? null : vote, events: [...stored.events, event] }
  writeMockState(VOTES_PREFIX + key, JSON.stringify(next))
}

const ADO_VALUES: Record<string, number> = { approve: 10, approveWithSuggestions: 5, waitForAuthor: -5, reject: -10, reset: 0 }
const GITLAB_NOTES: Record<string, string> = { approve: 'approved this merge request', requestChanges: 'requested changes' }
// GitHub names a change request CHANGES_REQUESTED, Forgejo REQUEST_CHANGES.
const REVIEW_STATES: Record<string, Record<string, string>> = {
  github: { approve: 'APPROVED', requestChanges: 'CHANGES_REQUESTED' },
  forgejo: { approve: 'APPROVED', requestChanges: 'REQUEST_CHANGES' },
}

/**
 * The entries of the conversation that the votes of alice on the pull request add: an activity entry on Azure DevOps
 * and GitLab, and a review with the text of a change request on GitHub and Forgejo.
 */
export function voteThreadsOf(provider: string, key: string) {
  const stored = storedOf(key)
  if (!stored) return []
  const entry = (event: VoteEvent, body: string, isSystem: boolean) => ({
    commentId: String(event.id),
    authorIdentity: ACCOUNT.login,
    authorDisplayName: ACCOUNT.displayName,
    isAiAuthored: false,
    isSystem,
    publishedAt: event.at,
    editedAt: null,
    body,
    originatingJobId: null,
  })
  return stored.events.map((event) => {
    const base = { filePath: null, line: null, status: null, updatedAt: event.at }
    if (provider === 'azureDevOps') {
      return { ...base, threadId: `vote-${event.id}`, kind: 'activity', reviewState: null, comments: [entry(event, `${ACCOUNT.displayName} voted ${ADO_VALUES[event.vote] ?? 0}`, true)] }
    }
    if (provider === 'gitLab') {
      const withdrawn = event.previous === 'requestChanges' ? 'removed the change request' : 'revoked the approval'
      const note = event.vote === 'reset' ? withdrawn : GITLAB_NOTES[event.vote] ?? 'voted'
      return { ...base, threadId: `vote-${event.id}`, kind: 'activity', reviewState: null, comments: [entry(event, note, true)] }
    }
    return {
      ...base,
      threadId: `review-${event.id}`,
      kind: 'reviewSummary',
      reviewState: REVIEW_STATES[provider]?.[event.vote] ?? 'COMMENTED',
      comments: [entry(event, event.text ?? '', false)],
    }
  })
}

/**
 * The handlers of the vote endpoints. `find` returns the pull request of a request in the client of the path, or null
 * when the client does not reach it.
 */
export function pullRequestVoteHandlers(base: string, find: (request: Request, clientId: string) => VoteTarget | null) {
  const notFound = () => HttpResponse.json({ error: 'The client does not reach this pull request.' }, { status: 404 })

  return [
    http.post(`${base}/__mock/pull-requests/view/vote-outcome`, ({ request }) => {
      const code = new URL(request.url).searchParams.get('code')
      if (!OUTCOMES.includes(code as Outcome)) return HttpResponse.json({ error: `code must be one of ${OUTCOMES.join(', ')}.` }, { status: 400 })
      writeMockState(OUTCOME_KEY, code)
      return HttpResponse.json({ code })
    }),

    http.post(`${base}/__mock/pull-requests/view/action-role`, ({ request }) => {
      const role = new URL(request.url).searchParams.get('role')
      if (!ROLES.includes(role as (typeof ROLES)[number])) return HttpResponse.json({ error: `role must be one of ${ROLES.join(', ')}.` }, { status: 400 })
      writeMockState(ROLE_KEY, role)
      return HttpResponse.json({ role })
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/action-access`, async ({ request, params }) => {
      await delay(150)
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      // A queued completion that completes with this read changes the state, so the pull request is read again.
      const completed = advanceQueuedCompletion(keyOf(target))
      return HttpResponse.json(accessOf(completed ? find(request, params.clientId as string) ?? target : target))
    }),

    http.put(`${base}/clients/:clientId/pull-requests/view/vote`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as { vote?: unknown; headSha?: unknown; text?: unknown }
      const problem = invalid(target.provider, body)
      if (problem) return HttpResponse.json({ error: problem }, { status: 400 })
      const vote = body.vote as string
      const text = typeof body.text === 'string' && body.text.trim() ? body.text : null
      const access = accessOf(target)
      if (access.code) return refusal(access.code === 'not_live' ? 409 : 403, access.code, access.message!)

      const provider = PROVIDER_NAMES[target.provider]
      const outcome = readMockState(OUTCOME_KEY) as Outcome | null
      writeMockState(OUTCOME_KEY, null)
      switch (outcome) {
        case 'revision_changed':
          return refusal(409, outcome, 'New commits arrived after you loaded the pull request. Review the new changes before you vote.', { revision: target.push() })
        case 'own_pull_request':
          return refusal(409, outcome, OWN_PULL_REQUEST_MESSAGES[target.provider], { providerStatus: 422 })
        case 'token_permission':
          return refusal(403, outcome, `${provider} refused to ${VOTE_ACTIONS[target.provider]} with your token (HTTP 403). ${VOTE_ADVICE[target.provider]}`, {
            providerStatus: 403,
          })
        default:
          break
      }

      const offer = access.votes.find((candidate) => candidate.name === vote)
      if (!offer) return refusal(409, 'action_unsupported', `${provider} has no such vote, so ProPR cannot cast it.`)
      if (!offer.available) return refusal(409, offer.code!, offer.message!, offer.code === 'state_changed' ? { state: target.state } : {})
      const revision = target.revision()
      if (vote !== 'reset' && (body.headSha as string).toLowerCase() !== (revision.headSha ?? '').toLowerCase()) {
        return refusal(409, 'revision_changed', 'New commits arrived after you loaded the pull request. Review the new changes before you vote.', { revision })
      }
      store(target, vote, text)
      return HttpResponse.json({ outcome: 'voted', state: null, access: accessOf(target) })
    }),
  ]
}
