// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { LocationQuery, LocationQueryRaw } from 'vue-router'
import type {
  CodeReviewState,
  PullRequestFilterSetFilters,
  PullRequestVoteSummary,
  ScmProvider,
} from '@/services/pullRequestHubService'
import { PROVIDERS, STATES, VOTE_SUMMARIES } from '@/features/pull-requests/pullRequestFormat'

/** The filters of the Pull Requests tab. */
export interface PullRequestFilters {
  clientId: string | null
  search: string
  states: CodeReviewState[]
  provider: ScmProvider | ''
  owner: string
  /** The paths of the repositories; an empty list shows every repository. */
  repositories: string[]
  /** The logins of the authors; an empty list shows every author. */
  authors: string[]
  vote: PullRequestVoteSummary | ''
  /** An Azure DevOps area path; the list also shows the pull requests of the paths below it. */
  areaPath: string
  /** The identifier of an Azure DevOps team. */
  team: string
}

/** The states the list shows when the query names none. */
export const DEFAULT_STATES: readonly CodeReviewState[] = ['open', 'draft']

function single(value: LocationQuery[string] | undefined): string {
  const raw = Array.isArray(value) ? value[0] : value
  return typeof raw === 'string' ? raw : ''
}

// A filter with several values repeats its name in the query. The values are sorted, so the order in which the user
// selected them changes neither the address nor a saved set.
function several(value: LocationQuery[string] | undefined): string[] {
  const named = Array.isArray(value) ? value : [value]
  return sorted(named.filter((entry): entry is string => typeof entry === 'string'))
}

// The API compares repositories and authors without case, so values that differ only in case count once.
function sorted(values: readonly string[]): string[] {
  const kept = new Map<string, string>()
  for (const value of values.map((entry) => entry.trim()).filter((entry) => entry.length > 0)) {
    if (!kept.has(value.toLowerCase())) kept.set(value.toLowerCase(), value)
  }
  return [...kept.values()].sort()
}

/**
 * Reads the filters from the query of the Pull Requests tab. A value that names no known state, provider or vote is
 * ignored, so an edited address shows the list with the default for that filter.
 */
export function readPullRequestFilters(query: LocationQuery): PullRequestFilters {
  const named = single(query.state).split(',').map((state) => state.trim())
  const states = STATES.filter((state) => named.includes(state))
  const provider = single(query.provider)
  const vote = single(query.vote)
  const clientId = single(query.clientId).trim()
  return {
    clientId: clientId.length > 0 ? clientId : null,
    search: single(query.search),
    states: states.length > 0 ? states : [...DEFAULT_STATES],
    provider: PROVIDERS.find((candidate) => candidate === provider) ?? '',
    owner: single(query.owner),
    repositories: several(query.repository),
    authors: several(query.author),
    vote: VOTE_SUMMARIES.find((candidate) => candidate === vote) ?? '',
    areaPath: single(query.areaPath),
    team: single(query.team),
  }
}

/** Builds the query of the Pull Requests tab. A filter at its default stays out of the query. */
export function pullRequestFilterQuery(filters: PullRequestFilters): LocationQueryRaw {
  const query: LocationQueryRaw = {}
  if (filters.clientId) query.clientId = filters.clientId
  if (filters.search.trim().length > 0) query.search = filters.search
  const states = STATES.filter((state) => filters.states.includes(state))
  if (states.join(',') !== DEFAULT_STATES.join(',')) query.state = states.join(',')
  if (filters.provider) query.provider = filters.provider
  if (filters.owner) query.owner = filters.owner
  if (filters.repositories.length > 0) query.repository = sorted(filters.repositories)
  if (filters.authors.length > 0) query.author = sorted(filters.authors)
  if (filters.vote) query.vote = filters.vote
  if (filters.areaPath) query.areaPath = filters.areaPath
  if (filters.team) query.team = filters.team
  return query
}

/** Returns whether two sets of filters show the same list. */
export function sameFilters(left: PullRequestFilters, right: PullRequestFilters): boolean {
  return JSON.stringify(pullRequestFilterQuery(left)) === JSON.stringify(pullRequestFilterQuery(right))
}

function blankToNull(value: string): string | null {
  return value.trim().length > 0 ? value.trim() : null
}

/** Returns the filters that a filter set stores. A filter at its default is stored as null. */
export function toFilterSetFilters(filters: PullRequestFilters): PullRequestFilterSetFilters {
  const states = STATES.filter((state) => filters.states.includes(state))
  return {
    clientId: filters.clientId,
    search: blankToNull(filters.search),
    states: states.join(',') === DEFAULT_STATES.join(',') ? null : states,
    provider: filters.provider || null,
    owner: blankToNull(filters.owner),
    repositories: filters.repositories.length > 0 ? sorted(filters.repositories) : null,
    authors: filters.authors.length > 0 ? sorted(filters.authors) : null,
    vote: filters.vote || null,
    areaPath: blankToNull(filters.areaPath),
    team: blankToNull(filters.team),
  }
}

/**
 * Returns whether two sets of filters store the same filter set. The comparison uses the stored form, so a search with
 * surrounding spaces equals the trimmed search that a saved set holds.
 */
export function sameFilterSetFilters(left: PullRequestFilters, right: PullRequestFilters): boolean {
  return JSON.stringify(toFilterSetFilters(left)) === JSON.stringify(toFilterSetFilters(right))
}

/** Returns the filters of the tab that a filter set holds. */
export function fromFilterSetFilters(filters: PullRequestFilterSetFilters): PullRequestFilters {
  const states = STATES.filter((state) => filters.states?.includes(state))
  return {
    clientId: filters.clientId,
    search: filters.search ?? '',
    states: states.length > 0 ? states : [...DEFAULT_STATES],
    provider: filters.provider ?? '',
    owner: filters.owner ?? '',
    repositories: sorted(filters.repositories ?? []),
    authors: sorted(filters.authors ?? []),
    vote: filters.vote ?? '',
    areaPath: filters.areaPath ?? '',
    team: filters.team ?? '',
  }
}
