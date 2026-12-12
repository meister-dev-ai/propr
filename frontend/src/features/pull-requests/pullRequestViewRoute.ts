// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { LocationQuery, LocationQueryRaw, RouteLocationRaw } from 'vue-router'
import type { ScmProvider } from '@/services/pullRequestHubService'

/**
 * The identity of a pull request in the PR view: provider family, host, repository and number. The pull request list
 * merges the copies of several clients by the same four values, so one link opens the pull request in every client
 * that reaches it.
 */
export interface PullRequestViewIdentity {
  provider: ScmProvider
  host: string
  repository: string
  number: number
}

/** The coordinates of a pull request in one client, as old links and the review jobs of the client name it. */
export interface LegacyPullRequestCoordinates {
  clientId: string
  scope: string | null
  project: string | null
  repository: string
  number: number
}

/** The tabs of the PR view, as the `tab` parameter of the route names them. */
export type PullRequestViewTab = 'conversation' | 'changes' | 'commits' | 'reviews' | 'code-quality'

export const PULL_REQUEST_VIEW_TABS: readonly PullRequestViewTab[] = ['conversation', 'changes', 'commits', 'reviews', 'code-quality']

export const DEFAULT_PULL_REQUEST_VIEW_TAB: PullRequestViewTab = 'conversation'

/** The list that opened the PR view. Only the Pull Requests tab names itself in the route; every other origin counts as the review history. */
export type PullRequestViewOrigin = 'pull-requests' | 'reviews'

const PROVIDERS: readonly ScmProvider[] = ['azureDevOps', 'github', 'gitLab', 'forgejo']

function single(value: LocationQuery[string] | undefined): string | null {
  const raw = Array.isArray(value) ? value[0] : value
  return typeof raw === 'string' && raw.trim().length > 0 ? raw.trim() : null
}

function positiveNumber(value: LocationQuery[string] | undefined): number | null {
  const raw = single(value)
  if (raw === null || !/^\d+$/.test(raw)) return null
  const number = Number(raw)
  return number > 0 ? number : null
}

function provider(value: LocationQuery[string] | undefined): ScmProvider | null {
  const raw = single(value)
  return PROVIDERS.find((candidate) => candidate.toLowerCase() === raw?.toLowerCase()) ?? null
}

/** Reads the identity from the query of the PR view, or null when a part is missing. */
export function readIdentity(query: LocationQuery): PullRequestViewIdentity | null {
  const family = provider(query.provider)
  const host = single(query.host)
  const repository = single(query.repository)
  const number = positiveNumber(query.number)
  return family && host && repository && number !== null ? { provider: family, host, repository, number } : null
}

/**
 * Reads legacy coordinates from the query of the PR view: a link without provider and host, which ProPR maps to the
 * identity through the client.
 */
export function readLegacyCoordinates(query: LocationQuery): LegacyPullRequestCoordinates | null {
  if (readIdentity(query)) return null
  const clientId = single(query.clientId)
  const repository = single(query.repository)
  const number = positiveNumber(query.number)
  return clientId && repository && number !== null
    ? { clientId, scope: single(query.scope), project: single(query.project), repository, number }
    : null
}

export function readTab(query: LocationQuery): PullRequestViewTab {
  const raw = single(query.tab)
  return PULL_REQUEST_VIEW_TABS.find((tab) => tab === raw) ?? DEFAULT_PULL_REQUEST_VIEW_TAB
}

/**
 * Reads the commit that the Commits tab shows from the `commit` parameter: a full commit hash of 40 or 64 hexadecimal
 * characters, in lower case. Returns null for a missing or malformed value, so the tab then lists the commits.
 */
export function readCommit(query: LocationQuery): string | null {
  const raw = single(query.commit)?.toLowerCase() ?? null
  return raw !== null && /^([0-9a-f]{40}|[0-9a-f]{64})$/.test(raw) ? raw : null
}

export function readOrigin(query: LocationQuery): PullRequestViewOrigin {
  return single(query.from) === 'pull-requests' ? 'pull-requests' : 'reviews'
}

/**
 * Builds the query of the PR view. The default tab and the review history as origin stay out of the query, so a link
 * names only what differs from the defaults.
 */
export function pullRequestViewQuery(
  identity: PullRequestViewIdentity,
  options: { clientId?: string | null; tab?: PullRequestViewTab; from?: PullRequestViewOrigin } = {},
): LocationQueryRaw {
  const query: LocationQueryRaw = {
    provider: identity.provider,
    host: identity.host,
    repository: identity.repository,
    number: String(identity.number),
  }
  if (options.clientId) query.clientId = options.clientId
  if (options.tab && options.tab !== DEFAULT_PULL_REQUEST_VIEW_TAB) query.tab = options.tab
  if (options.from === 'pull-requests') query.from = 'pull-requests'
  return query
}

/** The route of the PR view of a pull request. */
export function pullRequestViewRoute(
  identity: PullRequestViewIdentity,
  options: { clientId?: string | null; tab?: PullRequestViewTab; from?: PullRequestViewOrigin } = {},
): RouteLocationRaw {
  return { name: 'pull-request-view', query: pullRequestViewQuery(identity, options) }
}

/**
 * The route of the PR view for the coordinates of a review job. The view asks the server for the identity behind the
 * coordinates and replaces the address with the canonical one.
 */
export function legacyPullRequestViewRoute(
  coordinates: LegacyPullRequestCoordinates,
  options: { tab?: PullRequestViewTab } = {},
): RouteLocationRaw {
  const query: LocationQueryRaw = {
    clientId: coordinates.clientId,
    repository: coordinates.repository,
    number: String(coordinates.number),
  }
  if (coordinates.scope) query.scope = coordinates.scope
  if (coordinates.project) query.project = coordinates.project
  if (options.tab && options.tab !== DEFAULT_PULL_REQUEST_VIEW_TAB) query.tab = options.tab
  return { name: 'pull-request-view', query }
}

/**
 * Maps an old `/pr-review` address to the PR view. The old parameters name the coordinates of a review job, which the
 * view resolves to the identity of the pull request.
 */
export function redirectLegacyPrReview(to: { query: LocationQuery }): RouteLocationRaw {
  const query: LocationQueryRaw = {}
  const clientId = single(to.query.clientId)
  const scope = single(to.query.providerScopePath)
  const project = single(to.query.providerProjectKey)
  const repository = single(to.query.repositoryId)
  const number = single(to.query.pullRequestId)
  if (clientId) query.clientId = clientId
  if (scope) query.scope = scope
  if (project) query.project = project
  if (repository) query.repository = repository
  if (number) query.number = number
  return { name: 'pull-request-view', query }
}

/** The list the back link of the PR view returns to. */
export function originRoute(origin: PullRequestViewOrigin): RouteLocationRaw {
  return { name: origin === 'pull-requests' ? 'pull-requests' : 'reviews' }
}

export function originLabel(origin: PullRequestViewOrigin): string {
  return origin === 'pull-requests' ? 'Back to pull requests' : 'Back to reviews'
}

/**
 * Whether the previous entry of the browser history is the list the view was opened from. The back link then goes
 * back in the history, which restores the list with its filters and its scroll position.
 */
export function previousEntryIsOrigin(back: unknown, origin: PullRequestViewOrigin): boolean {
  if (typeof back !== 'string') return false
  const path = back.split(/[?#]/, 1)[0]
  return origin === 'pull-requests' ? path === '/pull-requests' : path === '/reviews'
}
