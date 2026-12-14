// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'
import { submitReviewByCoordinates, type ReviewByCoordinatesResult } from '@/services/jobsService'

type GeneratedList = components['schemas']['PullRequestHubListResponse']
type GeneratedItem = components['schemas']['PullRequestHubItemResponse']
type GeneratedPerson = components['schemas']['PullRequestPersonResponse']
type GeneratedStatus = components['schemas']['PullRequestHubClientStatusResponse']
type GeneratedRefresh = components['schemas']['PullRequestHubRefreshResponse']
type GeneratedLatestReview = components['schemas']['PullRequestLatestReviewResponse']
type GeneratedTeam = components['schemas']['PullRequestTeamResponse']
type GeneratedFilterSet = components['schemas']['PullRequestFilterSetResponse']

export type ScmProvider = components['schemas']['ScmProvider']
export type CodeReviewState = components['schemas']['CodeReviewState']
export type PullRequestVote = components['schemas']['PullRequestVote']
export type PullRequestVoteSummary = components['schemas']['PullRequestVoteSummary']
export type PullRequestBuildStatus = components['schemas']['PullRequestBuildStatus']
export type JobStatus = components['schemas']['JobStatus']
export type ClientRole = components['schemas']['ClientRole']

export interface PullRequestPerson {
  login: string
  displayName: string
}

/** An Azure DevOps team. */
export interface PullRequestTeam {
  id: string
  name: string
  project: string
}

export interface PullRequestReviewer {
  person: PullRequestPerson
  vote: PullRequestVote
  isRequired: boolean
}

export interface PullRequestLatestReview {
  jobId: string
  clientId: string
  status: JobStatus
  submittedAt: string
  headSha: string | null
}

export interface PullRequestClient {
  clientId: string
  clientName: string
  role: ClientRole | null
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
  latestReview: PullRequestLatestReview | null
  automaticReviewsSuppressed: boolean
  /**
   * Whether a review of the pull request in this client is queued, running, or held for budget or admission. The latest
   * review can have finished while an older review still runs, so the list offers the stop from this value.
   */
  hasActiveReview: boolean
  /** Whether a review of the pull request in this client is queued, running or waiting for admission, so the list reads it again. */
  hasRunningReview: boolean
}

export interface PullRequestHubItem {
  key: string
  provider: ScmProvider
  hostBaseUrl: string
  owner: string
  repositoryPath: string
  repositoryName: string
  number: number
  title: string
  state: CodeReviewState
  author: PullRequestPerson | null
  createdAt: string
  updatedAt: string
  closedAt: string | null
  sourceBranch: string | null
  targetBranch: string | null
  headSha: string | null
  webUrl: string | null
  buildStatus: PullRequestBuildStatus
  reviewers: PullRequestReviewer[]
  votes: PullRequestVoteSummary
  clients: PullRequestClient[]
  latestReview: PullRequestLatestReview | null
  /** The area paths of the work items linked to an Azure DevOps pull request. */
  areaPaths: string[]
  /** The Azure DevOps teams that own these area paths. */
  teams: PullRequestTeam[]
}

export interface PullRequestHubClientStatus {
  clientId: string
  clientName: string
  repositories: number
  refreshedAt: string | null
  refreshing: boolean
  /** The failures of the last refreshes; the API sends at most five. */
  failures: string[]
  /** How many distinct failures the client has, including those beyond `failures`. */
  failureCount: number
  /** How many repositories a client administrator selected for the pull request list. */
  selectedRepositories: number
}

export interface PullRequestHubList {
  items: PullRequestHubItem[]
  total: number
  clients: PullRequestHubClientStatus[]
  facets: {
    owners: string[]
    repositories: string[]
    authors: PullRequestPerson[]
    areaPaths: string[]
    teams: PullRequestTeam[]
  }
}

export interface PullRequestHubFilter {
  clientId?: string | null
  states?: CodeReviewState[]
  providers?: ScmProvider[]
  owner?: string | null
  repositories?: string[]
  authors?: string[]
  votes?: PullRequestVoteSummary[]
  search?: string | null
  areaPath?: string | null
  team?: string | null
  limit?: number
}

export interface PullRequestHubRefresh {
  clientId: string
  forced: boolean
  retryAt: string | null
}

// The API always fills these fields; the generated schema marks every response property optional, so the
// service fills the gaps once instead of every component checking each field.
function toPerson(person: GeneratedPerson): PullRequestPerson {
  return { login: person.login ?? '', displayName: person.displayName ?? person.login ?? '' }
}

function toTeam(team: GeneratedTeam): PullRequestTeam {
  return { id: team.id ?? '', name: team.name ?? team.id ?? '', project: team.project ?? '' }
}

function toLatestReview(review: GeneratedLatestReview | null | undefined): PullRequestLatestReview | null {
  return review
    ? {
        jobId: review.jobId ?? '',
        clientId: review.clientId ?? '',
        status: review.status ?? 'pending',
        submittedAt: review.submittedAt ?? '',
        headSha: review.headSha ?? null,
      }
    : null
}

function toItem(item: GeneratedItem): PullRequestHubItem {
  return {
    key: item.key ?? '',
    provider: item.provider ?? 'github',
    hostBaseUrl: item.hostBaseUrl ?? '',
    owner: item.owner ?? '',
    repositoryPath: item.repositoryPath ?? '',
    repositoryName: item.repositoryName ?? '',
    number: item.number ?? 0,
    title: item.title ?? '',
    state: item.state ?? 'open',
    author: item.author ? toPerson(item.author) : null,
    createdAt: item.createdAt ?? '',
    updatedAt: item.updatedAt ?? '',
    closedAt: item.closedAt ?? null,
    sourceBranch: item.sourceBranch ?? null,
    targetBranch: item.targetBranch ?? null,
    headSha: item.headSha ?? null,
    webUrl: item.webUrl ?? null,
    buildStatus: item.buildStatus ?? 'none',
    reviewers: (item.reviewers ?? []).map((reviewer) => ({
      person: toPerson(reviewer.person ?? {}),
      vote: reviewer.vote ?? 'none',
      isRequired: reviewer.isRequired ?? false,
    })),
    votes: item.votes ?? 'none',
    clients: (item.clients ?? []).map((client) => ({
      clientId: client.clientId ?? '',
      clientName: client.clientName ?? '',
      role: client.role ?? null,
      providerScopePath: client.providerScopePath ?? '',
      providerProjectKey: client.providerProjectKey ?? '',
      repositoryId: client.repositoryId ?? '',
      latestReview: toLatestReview(client.latestReview),
      automaticReviewsSuppressed: client.automaticReviewsSuppressed ?? false,
      hasActiveReview: client.hasActiveReview ?? false,
      hasRunningReview: client.hasRunningReview ?? false,
    })),
    latestReview: toLatestReview(item.latestReview),
    areaPaths: item.areaPaths ?? [],
    teams: (item.teams ?? []).map(toTeam),
  }
}

function toStatus(status: GeneratedStatus): PullRequestHubClientStatus {
  return {
    clientId: status.clientId ?? '',
    clientName: status.clientName ?? '',
    repositories: status.repositories ?? 0,
    refreshedAt: status.refreshedAt ?? null,
    refreshing: status.refreshing ?? false,
    failures: status.failures ?? [],
    failureCount: status.failureCount ?? status.failures?.length ?? 0,
    selectedRepositories: status.selectedRepositories ?? 0,
  }
}

function toList(list: GeneratedList): PullRequestHubList {
  return {
    items: (list.items ?? []).map(toItem),
    total: list.total ?? 0,
    clients: (list.clients ?? []).map(toStatus),
    facets: {
      owners: list.facets?.owners ?? [],
      repositories: list.facets?.repositories ?? [],
      authors: (list.facets?.authors ?? []).map(toPerson),
      areaPaths: list.facets?.areaPaths ?? [],
      teams: (list.facets?.teams ?? []).map(toTeam),
    },
  }
}

function blankToUndefined(value: string | null | undefined): string | undefined {
  return value && value.trim().length > 0 ? value.trim() : undefined
}

export async function listPullRequests(filter: PullRequestHubFilter): Promise<PullRequestHubList> {
  const { data, error } = await createAdminClient().GET('/pull-requests', {
    params: {
      query: {
        clientId: blankToUndefined(filter.clientId),
        state: filter.states && filter.states.length > 0 ? filter.states : undefined,
        provider: filter.providers && filter.providers.length > 0 ? filter.providers : undefined,
        owner: blankToUndefined(filter.owner),
        repository: filter.repositories && filter.repositories.length > 0 ? filter.repositories : undefined,
        author: filter.authors && filter.authors.length > 0 ? filter.authors : undefined,
        vote: filter.votes && filter.votes.length > 0 ? filter.votes : undefined,
        search: blankToUndefined(filter.search),
        areaPath: blankToUndefined(filter.areaPath),
        team: blankToUndefined(filter.team),
        limit: filter.limit,
      },
    },
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'Could not load the pull requests.'))
  return toList(data)
}

export async function refreshPullRequests(clientId?: string | null): Promise<PullRequestHubRefresh[]> {
  const { data, error } = await createAdminClient().POST('/pull-requests/refresh', {
    body: { clientId: blankToUndefined(clientId) ?? null },
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'The pull requests could not be refreshed.'))
  return (data as GeneratedRefresh[]).map((result) => ({
    clientId: result.clientId ?? '',
    forced: result.forced ?? false,
    retryAt: result.retryAt ?? null,
  }))
}

/** The filters of a filter set, as the API stores them. Null members do not filter. */
export interface PullRequestFilterSetFilters {
  clientId: string | null
  search: string | null
  states: CodeReviewState[] | null
  provider: ScmProvider | null
  owner: string | null
  repositories: string[] | null
  authors: string[] | null
  vote: PullRequestVoteSummary | null
  areaPath: string | null
  team: string | null
}

/** A named filter set of the signed-in user. */
export interface PullRequestFilterSet {
  id: string
  name: string
  filters: PullRequestFilterSetFilters
  /** False when the set names a client whose pull requests the user can no longer list. */
  clientAvailable: boolean
  createdAt: string
  updatedAt: string
}

function toFilterSet(set: GeneratedFilterSet): PullRequestFilterSet {
  const filters = set.filters ?? {}
  return {
    id: set.id ?? '',
    name: set.name ?? '',
    filters: {
      clientId: filters.clientId ?? null,
      search: filters.search ?? null,
      states: filters.states ?? null,
      provider: filters.provider ?? null,
      owner: filters.owner ?? null,
      repositories: filters.repositories ?? null,
      authors: filters.authors ?? null,
      vote: filters.vote ?? null,
      areaPath: filters.areaPath ?? null,
      team: filters.team ?? null,
    },
    clientAvailable: set.clientAvailable ?? true,
    createdAt: set.createdAt ?? '',
    updatedAt: set.updatedAt ?? '',
  }
}

// The OpenAPI document describes the provider and the vote of a set without null, because the schema of an enumeration
// carries no nullability. The API reads a missing member as no filter, so the request leaves an unset one out.
function filterSetBody(name: string, filters: PullRequestFilterSetFilters) {
  return { name, filters: { ...filters, provider: filters.provider ?? undefined, vote: filters.vote ?? undefined } }
}

export async function listPullRequestFilterSets(): Promise<PullRequestFilterSet[]> {
  const { data, error } = await createAdminClient().GET('/pull-requests/filter-sets')
  if (!data) throw new Error(getApiErrorMessage(error, 'Could not load the filter sets.'))
  return data.map(toFilterSet)
}

export async function createPullRequestFilterSet(name: string, filters: PullRequestFilterSetFilters): Promise<PullRequestFilterSet> {
  const { data, error } = await createAdminClient().POST('/pull-requests/filter-sets', { body: filterSetBody(name, filters) })
  if (!data) throw new Error(getApiErrorMessage(error, 'The filter set could not be saved.'))
  return toFilterSet(data)
}

export async function updatePullRequestFilterSet(id: string, name: string, filters: PullRequestFilterSetFilters): Promise<PullRequestFilterSet> {
  const { data, error } = await createAdminClient().PUT('/pull-requests/filter-sets/{id}', {
    params: { path: { id } },
    body: filterSetBody(name, filters),
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'The filter set could not be saved.'))
  return toFilterSet(data)
}

export async function deletePullRequestFilterSet(id: string): Promise<void> {
  const { error, response } = await createAdminClient().DELETE('/pull-requests/filter-sets/{id}', { params: { path: { id } } })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'The filter set could not be deleted.'))
}

export interface PullRequestReviewsStopped {
  stoppedJobIds: string[]
  headSha: string | null
}

function identity(client: PullRequestClient, number: number) {
  return {
    providerScopePath: client.providerScopePath,
    providerProjectKey: client.providerProjectKey,
    repositoryId: client.repositoryId,
    pullRequestId: number,
  }
}

/** Starts a review of the pull request in the client, with the coordinates that the client's review jobs record. */
export function startPullRequestReview(client: PullRequestClient, number: number): Promise<ReviewByCoordinatesResult> {
  return submitReviewByCoordinates(client.clientId, identity(client, number))
}

/**
 * Stops the running and queued reviews of the pull request in the client. ProPR also pauses the automatic reviews of
 * the pull request in that client until the next push or until a user starts a review.
 */
export async function stopPullRequestReview(client: PullRequestClient, number: number): Promise<PullRequestReviewsStopped> {
  const { data, error } = await createAdminClient().POST('/clients/{clientId}/reviewing/jobs/by-coordinates/stop', {
    params: { path: { clientId: client.clientId } },
    body: identity(client, number),
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'The review could not be stopped.'))
  return { stoppedJobIds: data.stoppedJobIds ?? [], headSha: data.headSha ?? null }
}
