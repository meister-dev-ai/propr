// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type {
  CodeReviewState,
  PullRequestBuildStatus,
  PullRequestHubItem,
  PullRequestReviewer,
  PullRequestVote,
  PullRequestVoteSummary,
  ScmProvider,
} from '@/services/pullRequestHubService'
import type { RouteLocationRaw } from 'vue-router'
import { pullRequestViewRoute } from '@/features/pull-requests/pullRequestViewRoute'

export const STATES: CodeReviewState[] = ['open', 'draft', 'merged', 'closed']

export const VOTE_SUMMARIES: PullRequestVoteSummary[] = ['approved', 'waitingForAuthor', 'changesRequested', 'none']

export const PROVIDERS: ScmProvider[] = ['azureDevOps', 'github', 'gitLab', 'forgejo']

// The effect of a stop on the automatic reviews of a pull request. The sentence holds in a repository without automatic
// reviews as well, where ProPR starts no automatic review anyway.
export const AUTOMATIC_REVIEW_PAUSE_TEXT = 'ProPR starts no automatic review of this pull request until the next push.'

export function stateLabel(state: CodeReviewState): string {
  switch (state) {
    case 'open': return 'Open'
    case 'draft': return 'Draft'
    case 'merged': return 'Merged'
    case 'closed': return 'Closed'
    default: return state
  }
}

export function providerLabel(provider: ScmProvider): string {
  switch (provider) {
    case 'azureDevOps': return 'Azure DevOps'
    case 'github': return 'GitHub'
    case 'gitLab': return 'GitLab'
    case 'forgejo': return 'Forgejo'
    default: return provider
  }
}

export function voteSummaryLabel(votes: PullRequestVoteSummary): string {
  switch (votes) {
    case 'approved': return 'Approved'
    case 'waitingForAuthor': return 'Waiting for author'
    case 'changesRequested': return 'Changes requested'
    default: return 'No votes'
  }
}

export function voteSummaryIcon(votes: PullRequestVoteSummary): string {
  switch (votes) {
    case 'approved': return 'fi fi-rr-user-check'
    case 'waitingForAuthor': return 'fi fi-rr-user-time'
    case 'changesRequested': return 'fi fi-rr-hand'
    default: return 'fi fi-rr-users-alt'
  }
}

export function voteLabel(vote: PullRequestVote): string {
  switch (vote) {
    case 'approved': return 'approved'
    case 'approvedWithSuggestions': return 'approved with suggestions'
    case 'waitingForAuthor': return 'waits for the author'
    case 'changesRequested': return 'requested changes'
    default: return 'has not voted'
  }
}

export function reviewersTitle(reviewers: PullRequestReviewer[]): string {
  if (reviewers.length === 0) return 'No reviewers'
  return reviewers
    .map((reviewer) => `${reviewer.person.displayName}${reviewer.isRequired ? ' (required)' : ''} ${voteLabel(reviewer.vote)}`)
    .join('\n')
}

export function buildStatusLabel(status: PullRequestBuildStatus): string {
  switch (status) {
    case 'succeeded': return 'Build succeeded'
    case 'failed': return 'Build failed'
    case 'pending': return 'Build running'
    default: return 'No build'
  }
}

export function buildStatusIcon(status: PullRequestBuildStatus): string {
  switch (status) {
    case 'succeeded': return 'fi fi-rr-check-circle'
    case 'failed': return 'fi fi-rr-cross-circle'
    case 'pending': return 'fi fi-rr-clock'
    default: return 'fi fi-rr-minus-circle'
  }
}

/** Formats a time relative to now, such as "5 min ago" or "3 days ago"; older than 30 days shows the date. */
export function relativeTime(iso: string | null | undefined, now: Date = new Date()): string {
  if (!iso) return '—'
  const then = new Date(iso)
  const seconds = Math.round((now.getTime() - then.getTime()) / 1000)
  if (seconds < 60) return 'just now'
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min ago`
  const hours = Math.floor(minutes / 60)
  if (hours < 24) return `${hours} h ago`
  const days = Math.floor(hours / 24)
  if (days <= 30) return days === 1 ? 'yesterday' : `${days} days ago`
  return then.toLocaleDateString()
}

/**
 * The route of the PR view of a pull request, opened through the first client in which the user can read it. The link
 * names the Pull Requests tab as origin, so the view highlights that tab and its back link returns to the list.
 */
export function pullRequestViewLink(item: PullRequestHubItem, canInspect: (clientId: string) => boolean): RouteLocationRaw | null {
  const client = item.clients.find((candidate) => canInspect(candidate.clientId))
  if (!client) return null
  return pullRequestViewRoute(
    { provider: item.provider, host: item.hostBaseUrl, repository: client.repositoryId, number: item.number },
    { clientId: client.clientId, from: 'pull-requests' },
  )
}
