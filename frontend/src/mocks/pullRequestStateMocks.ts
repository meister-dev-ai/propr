// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock state of the pull requests that the actions in the PR view change, and the merge options of their repositories.
// A merge, a close, a reopening, a publishing and a conversion to a draft store the new state of the pull request in the
// local storage of the browser under the key of the vote mocks, and the pull request list, the overview and the state
// of the PR view, the readiness and action-access all read it, so they agree after an action and after a reload. A
// queued Azure DevOps completion keeps the number of reads of action-access after which Azure DevOps completes it, and
// a Forgejo or GitLab draft keeps the title with which the provider marked or published it.

import { readMockState, writeMockState } from '@/mocks/pullRequestCommentMocks'

type State = 'open' | 'draft' | 'merged' | 'closed'
type Provider = 'azureDevOps' | 'github' | 'gitLab' | 'forgejo'

/** The state that the mock stores for a pull request after an action. */
export interface StoredPullRequestState {
  state: State
  closedAt: string | null
  /** The time of the action, which the pull request list shows as the last update; absent in states stored before. */
  updatedAt?: string | null
  /** The reads of action-access after which a queued Azure DevOps completion completes, or null without one. */
  completionReads: number | null
  /** The title after a publishing or a conversion to a draft on Forgejo or GitLab, or null for the title of the mock data. */
  title?: string | null
  /** Whether the pull request was a draft when it was closed. Every provider reopens such a pull request as a draft. */
  draft?: boolean
}

/** The merge options of a repository, in the shape of `mergeOptions` of the readiness. */
export interface MockMergeOptions {
  strategies: { name: string; label: string }[]
  defaultStrategy: string | null
  squash: { mode: 'never' | 'optional' | 'always'; default: boolean } | null
  deleteSourceBranch: { available: boolean; default: boolean; fixed: boolean }
  takesMessage: boolean
  transitionWorkItems: boolean
  note: string | null
}

const PREFIX = 'propr.mock.pullRequestState.'

const ADO_STRATEGIES = {
  noFastForward: { name: 'noFastForward', label: 'Merge (no fast forward)' },
  squash: { name: 'squash', label: 'Squash commit' },
  rebase: { name: 'rebase', label: 'Rebase and fast-forward' },
  rebaseMerge: { name: 'rebaseMerge', label: 'Semi-linear merge' },
}
const GITHUB_STRATEGIES = {
  merge: { name: 'merge', label: 'Create a merge commit' },
  squash: { name: 'squash', label: 'Squash and merge' },
  rebase: { name: 'rebase', label: 'Rebase and merge' },
}
const FORGEJO_STRATEGIES = {
  merge: { name: 'merge', label: 'Create merge commit' },
  rebase: { name: 'rebase', label: 'Rebase then fast-forward' },
  rebaseMerge: { name: 'rebase-merge', label: 'Rebase then create merge commit' },
  squash: { name: 'squash', label: 'Create squash commit' },
  fastForwardOnly: { name: 'fast-forward-only', label: 'Fast-forward only' },
}

/** The strategy names of each provider's API that ProPR accepts in a merge request. */
export const KNOWN_STRATEGIES: Record<Provider, string[]> = {
  azureDevOps: Object.values(ADO_STRATEGIES).map((strategy) => strategy.name),
  github: Object.values(GITHUB_STRATEGIES).map((strategy) => strategy.name),
  gitLab: ['merge', 'rebase_merge', 'ff'],
  forgejo: Object.values(FORGEJO_STRATEGIES).map((strategy) => strategy.name),
}

const keep = (deletes = false) => ({ available: true, default: deletes, fixed: false })

// The merge options of the repositories of the mock, by provider, host and repository. The merge strategy policy of
// Azure DevOps allows three of the four merge types; acme/storefront deletes merged branches itself; the GitLab project
// acme/web makes squashing optional and acme/platform/shop squashes every merge; Forgejo acme/billing defaults to squash.
const MERGE_OPTIONS: Record<string, MockMergeOptions> = {
  'azuredevops|https://dev.azure.com|repo-propr': {
    strategies: [ADO_STRATEGIES.noFastForward, ADO_STRATEGIES.squash, ADO_STRATEGIES.rebaseMerge],
    defaultStrategy: 'noFastForward', squash: null, deleteSourceBranch: keep(), takesMessage: true, transitionWorkItems: true, note: null,
  },
  'github|https://github.com|acme/handbook': {
    strategies: [GITHUB_STRATEGIES.merge, GITHUB_STRATEGIES.squash],
    defaultStrategy: 'merge', squash: null, deleteSourceBranch: keep(), takesMessage: true, transitionWorkItems: false, note: null,
  },
  'github|https://github.com|acme/storefront': {
    strategies: Object.values(GITHUB_STRATEGIES),
    defaultStrategy: 'merge', squash: null, deleteSourceBranch: { available: true, default: true, fixed: true }, takesMessage: true,
    transitionWorkItems: false, note: null,
  },
  'gitlab|https://gitlab.com|402': {
    strategies: [{ name: 'merge', label: 'Merge commit' }], defaultStrategy: 'merge', squash: { mode: 'optional', default: false },
    deleteSourceBranch: keep(true), takesMessage: true, transitionWorkItems: false, note: null,
  },
  'gitlab|https://gitlab.example.com|301': {
    strategies: [{ name: 'ff', label: 'Fast-forward merge' }], defaultStrategy: 'ff', squash: { mode: 'always', default: true },
    deleteSourceBranch: keep(), takesMessage: true, transitionWorkItems: false, note: null,
  },
  'forgejo|https://git.example.com|7': {
    strategies: [FORGEJO_STRATEGIES.merge, FORGEJO_STRATEGIES.rebase, FORGEJO_STRATEGIES.rebaseMerge, FORGEJO_STRATEGIES.squash],
    defaultStrategy: 'merge', squash: null, deleteSourceBranch: keep(), takesMessage: true, transitionWorkItems: false, note: null,
  },
  'forgejo|https://git.example.com|8': {
    strategies: [FORGEJO_STRATEGIES.merge, FORGEJO_STRATEGIES.squash],
    defaultStrategy: 'squash', squash: null, deleteSourceBranch: keep(true), takesMessage: true, transitionWorkItems: false, note: null,
  },
}

// The options of a repository without an entry: every strategy of the provider and no deletion of merged branches.
const DEFAULT_OPTIONS: Record<Provider, MockMergeOptions> = {
  azureDevOps: { ...MERGE_OPTIONS['azuredevops|https://dev.azure.com|repo-propr']!, strategies: Object.values(ADO_STRATEGIES) },
  github: { ...MERGE_OPTIONS['github|https://github.com|acme/storefront']!, deleteSourceBranch: keep() },
  gitLab: { ...MERGE_OPTIONS['gitlab|https://gitlab.com|402']!, deleteSourceBranch: keep() },
  forgejo: { ...MERGE_OPTIONS['forgejo|https://git.example.com|7']!, strategies: Object.values(FORGEJO_STRATEGIES) },
}

// How the provider carries out the merge of a pull request, by the key of the pull request. Azure DevOps queues the
// completion of #1201 and completes it after two reads of action-access; GitHub refuses the deletion of the source
// branch of acme/handbook #9 after the merge. Every other merge completes at once.
const COMPLETION_READS: Record<string, number> = { 'azuredevops|https://dev.azure.com|repo-propr|1201': 2 }
const REFUSED_BRANCH_DELETIONS: Record<string, number> = { 'github|https://github.com|acme/handbook|9': 403 }

const hostKey = (host: string) => host.trim().replace(/\/+$/, '').toLowerCase()

/** The merge options of the repository of a pull request. */
export function mockMergeOptions(provider: Provider, host: string, repositoryId: string): MockMergeOptions {
  return MERGE_OPTIONS[`${provider.toLowerCase()}|${hostKey(host)}|${repositoryId.toLowerCase()}`] ?? DEFAULT_OPTIONS[provider]
}

/** The reads after which Azure DevOps completes a queued completion of the pull request, or null when it completes at once. */
export function mockCompletionReads(key: string): number | null {
  return COMPLETION_READS[key] ?? null
}

/** The HTTP status with which the provider refuses to delete the source branch after the merge, or null. */
export function mockRefusedBranchDeletion(key: string): number | null {
  return REFUSED_BRANCH_DELETIONS[key] ?? null
}

/** The stored state of a pull request, or null when no action changed it. */
export function storedPullRequestState(key: string): StoredPullRequestState | null {
  const stored = readMockState(PREFIX + key)
  return stored ? JSON.parse(stored) as StoredPullRequestState : null
}

/** Stores a new state of the pull request and keeps the stored title, which only a Forgejo or GitLab draft action changes. */
export function writePullRequestState(key: string, value: StoredPullRequestState): void {
  const title = value.title === undefined ? storedPullRequestState(key)?.title ?? null : value.title
  writeMockState(PREFIX + key, JSON.stringify({ ...value, title }))
}

/** The item with the stored state, closing time, title and time of the last update of its pull request. */
export function withStoredState<T extends { state: string | null; closedAt: string | null; title?: string; updatedAt?: string | null }>(key: string, item: T): T {
  const stored = storedPullRequestState(key)
  if (!stored) return item
  const next = { ...item, state: stored.state, closedAt: stored.closedAt, ...(stored.title ? { title: stored.title } : {}) }
  if (stored.updatedAt && 'updatedAt' in item) next.updatedAt = stored.updatedAt
  return next
}

/** Whether Azure DevOps keeps a queued completion of the pull request. */
export function mockCompletionQueued(key: string): boolean {
  return storedPullRequestState(key)?.completionReads != null
}

/**
 * Counts a read of action-access against a queued completion. After the last read Azure DevOps has completed the pull
 * request, and the stored state is merged. Returns whether the state changed.
 */
export function advanceQueuedCompletion(key: string): boolean {
  const stored = storedPullRequestState(key)
  if (stored?.completionReads == null) return false
  if (stored.completionReads > 1) {
    writePullRequestState(key, { ...stored, completionReads: stored.completionReads - 1 })
    return false
  }
  const now = new Date().toISOString()
  writePullRequestState(key, { state: 'merged', closedAt: now, updatedAt: now, completionReads: null })
  return true
}
