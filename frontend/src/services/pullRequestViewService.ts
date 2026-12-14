// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'
import { ElevationRequiredError, readElevationRequired } from '@/services/elevationRequirement'
import type {
  ContributingMemorySummaryDto,
  PendingReviewDto,
  ThreadMemorySummaryDto,
} from '@/services/jobsService'
import type {
  ClientRole,
  CodeReviewState,
  JobStatus,
  PullRequestBuildStatus,
  PullRequestLatestReview,
  PullRequestPerson,
  PullRequestReviewer,
  PullRequestVoteSummary,
  ScmProvider,
} from '@/services/pullRequestHubService'
import type { LegacyPullRequestCoordinates, PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'

type GeneratedClients = components['schemas']['PullRequestViewClientsResponse']
type GeneratedOverview = components['schemas']['PullRequestViewResponse']
type GeneratedReviews = components['schemas']['PullRequestViewReviewsResponse']
type GeneratedThreads = components['schemas']['PullRequestViewThreadsResponse']
type GeneratedThread = components['schemas']['PullRequestViewThreadResponse']
type GeneratedState = components['schemas']['PullRequestViewStateResponse']
type GeneratedRefreshRefused = components['schemas']['PullRequestViewRefreshRefusedResponse']
type GeneratedFiles = components['schemas']['PullRequestViewFilesResponse']
type GeneratedFileDiff = components['schemas']['PullRequestViewFileDiffResponse']
type GeneratedRevision = components['schemas']['PullRequestViewRevisionResponse']
type GeneratedRevisionChanged = components['schemas']['PullRequestViewRevisionChangedResponse']
type GeneratedRevisions = components['schemas']['PullRequestViewRevisionsResponse']
type GeneratedCommits = components['schemas']['PullRequestViewCommitsResponse']
type GeneratedReviewMarks = components['schemas']['PullRequestReviewMarksResponse']

/**
 * Where the content of the PR view comes from: `live` when the request read the provider, `copy` when the temporary
 * copy of a read within the last minute answered, `retained` when ProPR could not read live and shows the data it
 * retained, and `unavailable` when ProPR could not read live and retained nothing.
 */
export type PullRequestViewContentSource = components['schemas']['PullRequestViewContentSource']

/** Why ProPR could not read the pull request live. */
export type PullRequestViewLiveFailure = components['schemas']['PullRequestViewLiveFailure']

/** What a thread of the conversation is: a general discussion, a file thread, a review summary or provider activity. */
export type PullRequestViewThreadKind = components['schemas']['PullRequestViewThreadKind']

export type ThreadPassJobStatus = components['schemas']['ThreadPassJobStatus']

/** The tokens of a connection category and model, as the API names the category. */
export type TokenBreakdownEntry = components['schemas']['TokenBreakdownEntry']

/** A client that reaches the pull request, with the coordinates that its review jobs record. */
export interface PullRequestViewClient {
  clientId: string
  clientName: string
  role: ClientRole | null
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
  indexed: boolean
  liveReadable: boolean
  contentReadable: boolean
}

export interface PullRequestViewClients {
  clients: PullRequestViewClient[]
  defaultClientId: string | null
}

/** The coordinates of the pull request in one client, as a store of the client records them. */
export interface PullRequestViewCoordinates {
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
}

/** A work item or issue linked to the pull request. */
export interface PullRequestViewLinkedItem {
  key: string
  type: string
  title: string
  state: string | null
  url: string | null
}

/**
 * The overview of the pull request in one client: the values of the live read when ProPR can read the provider, and
 * the values of the pull request list or the newest review job of the client.
 */
export interface PullRequestViewOverview {
  identity: PullRequestViewIdentity
  clientId: string
  clientName: string
  providerScopePath: string
  providerProjectKey: string
  clientRepositoryId: string
  source: 'index' | 'reviewJob'
  owner: string | null
  repositoryPath: string
  repositoryName: string | null
  title: string | null
  state: CodeReviewState | null
  author: PullRequestPerson | null
  createdAt: string | null
  updatedAt: string | null
  closedAt: string | null
  sourceBranch: string | null
  targetBranch: string | null
  headSha: string | null
  webUrl: string | null
  buildStatus: PullRequestBuildStatus
  reviewers: PullRequestReviewer[]
  votes: PullRequestVoteSummary
  latestReview: PullRequestLatestReview | null
  blocked: boolean
  /**
   * The coordinates under which the pull request is blocked, empty when it is not blocked. Lifting the block names
   * these coordinates, because ProPR compares them exactly.
   */
  blockedCoordinates: PullRequestViewCoordinates[]
  automaticReviewsSuppressed: boolean
  pendingReview: PendingReviewDto | null
  /** The coordinates of the newest review job in the client. The retained data and the findings are stored under them. */
  reviewProviderScopePath: string | null
  reviewProviderProjectKey: string | null
  reviewRepositoryId: string | null
  /** The description in the markup of the provider; null without a live read or when the pull request has none. */
  description: string | null
  /** The linked work items or issues; empty without a live read. */
  linkedItems: PullRequestViewLinkedItem[]
  contentSource: PullRequestViewContentSource
  contentReadAt: string | null
  liveFailure: PullRequestViewLiveFailure | null
  /**
   * Whether a review of the pull request in the client is queued, running, or held for budget or admission. The latest
   * review can have finished while an older review still runs, so the header offers the stop from this value.
   */
  hasActiveReview: boolean
  /** Whether a review of the pull request in the client is queued, running or waiting for admission, so the view reads it again. */
  hasRunningReview: boolean
}

/** A comment of the conversation, live or retained. */
export interface PullRequestViewComment {
  commentId: string | null
  authorIdentity: string
  authorDisplayName: string
  isAiAuthored: boolean
  /** Whether the provider wrote the comment itself to record an activity, such as a vote or a push. */
  isSystem: boolean
  publishedAt: string | null
  editedAt: string | null
  body: string
  originatingJobId: string | null
}

/** A thread of the conversation: a general discussion, a file thread, a review summary or provider activity. */
export interface PullRequestViewThread {
  threadId: string | null
  kind: PullRequestViewThreadKind
  filePath: string | null
  /** The line on the new side, and for a range its last line; null for a thread on the old side. */
  line: number | null
  /** The line on the old side, and for a range its last line, for a thread on the old side; null otherwise. */
  oldLine?: number | null
  /** The first line of a range on the side of the thread; null for a thread on one line. */
  startLine?: number | null
  /** The status as the provider names it, such as `Active` or `Fixed`, or null when the thread has none. */
  status: string | null
  updatedAt: string | null
  /** For a review summary, the state of the review as the provider names it, such as `APPROVED`. */
  reviewState: string | null
  comments: PullRequestViewComment[]
}

/**
 * The conversation of the pull request in one client. For retained threads, `readAt` is the time of the newest
 * provider activity among them, not the time of a read.
 */
export interface PullRequestViewConversation {
  source: PullRequestViewContentSource
  readAt: string | null
  liveFailure: PullRequestViewLiveFailure | null
  threads: PullRequestViewThread[]
}

/**
 * The state of the pull request in one client, without content. The stamp changes whenever the content changes. The
 * head commit is null when ProPR could not read the pull request.
 */
export interface PullRequestViewState {
  source: PullRequestViewContentSource
  liveFailure: PullRequestViewLiveFailure | null
  stamp: string
  headSha: string | null
}

/** A revision of the pull request: its head and base commits, and the iteration on Azure DevOps. */
export interface PullRequestViewRevision {
  /** The key that a diff request passes, so ProPR can tell whether the pull request has a new revision since. */
  key: string
  headSha: string | null
  baseSha: string | null
  iteration: number | null
}

/** A changed file of the pull request. The line counts are null where the provider lists none, such as Azure DevOps. */
export interface PullRequestViewChangedFile {
  filePath: string
  /** The path before a rename, or null. */
  originalPath: string | null
  /** `Added`, `Modified`, `Deleted` or `Renamed`. */
  changeType: string
  revisionKey: string
  additions: number | null
  deletions: number | null
}

/**
 * The changed files of the pull request in one client at its current revision. When ProPR cannot read live, the list
 * is empty, the revision is null, and `liveFailure` holds the reason.
 */
export interface PullRequestViewFiles {
  source: PullRequestViewContentSource
  readAt: string | null
  liveFailure: PullRequestViewLiveFailure | null
  /** What failed in the live read, for example that the provider left out part of the changes, or null. */
  liveFailureMessage: string | null
  revision: PullRequestViewRevision | null
  /** The head commit of the earlier review that the files are compared with, or null for every change. */
  compareTo: string | null
  /** The head commit of the newest completed ProPR review of the pull request in the client, or null. */
  lastReviewedHeadSha: string | null
  files: PullRequestViewChangedFile[]
  /** The commit whose changes against its first parent the files are, or null for the changes of the pull request. */
  commit: string | null
  /** The first parent of `commit`, or null. */
  commitParent: string | null
}

/** The diff of one changed file. `availability` is `Available`, `Binary` or `ProviderUnavailable`. */
export interface PullRequestViewFileDiff {
  filePath: string
  originalPath: string | null
  changeType: string | null
  unifiedDiff: string | null
  isBinary: boolean
  availability: string
  availabilityMessage: string | null
  additions: number | null
  deletions: number | null
  revisionKey: string | null
  compareTo: string | null
  source: PullRequestViewContentSource
  liveFailure: PullRequestViewLiveFailure | null
}

/** An iteration of an Azure DevOps pull request, or a commit of a GitHub, GitLab or Forgejo pull request. */
export interface PullRequestViewRevisionEntry {
  headSha: string
  /** The number of the Azure DevOps iteration; null for the other providers. */
  iteration: number | null
  title: string | null
  author: string | null
  createdAt: string | null
}

/** A commit of a pull request, as the Commits tab lists it. */
export interface PullRequestViewCommit {
  sha: string
  /** The parent commits, the first parent first; empty when the provider lists none, as Azure DevOps and GitLab. */
  parents: string[]
  /** The first line of the message, or null for an empty message. */
  subject: string | null
  message: string | null
  /** Whether the provider shortened the message, as Azure DevOps does with long messages. */
  messageTruncated: boolean
  authorName: string | null
  authoredAt: string | null
}

/** The commits of a pull request in the order of the provider. When ProPR cannot read live, the list is empty. */
export interface PullRequestViewCommits {
  source: PullRequestViewContentSource
  liveFailure: PullRequestViewLiveFailure | null
  liveFailureMessage: string | null
  revision: PullRequestViewRevision | null
  commits: PullRequestViewCommit[]
  /** Whether the pull request has more commits than the list holds. */
  truncated: boolean
  /** The number of commits that the list holds at most. */
  limit: number
}

/** The revisions of a pull request, newest first. */
export interface PullRequestViewRevisions {
  source: PullRequestViewContentSource
  liveFailure: PullRequestViewLiveFailure | null
  liveFailureMessage: string | null
  revision: PullRequestViewRevision | null
  revisions: PullRequestViewRevisionEntry[]
  /** Whether the pull request has more revisions than the list holds. */
  truncated: boolean
}

/**
 * Whether a reviewed mark still applies: `valid` when the pull request changes the file as it did when the user marked
 * it, `outdated` when the file changed since then or ProPR could not compare.
 */
export type PullRequestReviewMarkStatus = components['schemas']['PullRequestReviewMarkStatus']

/** A file that the calling user marked as reviewed. */
export interface PullRequestReviewMark {
  filePath: string
  /** The head commit of the file list in which the user marked the file. */
  headSha: string
  status: PullRequestReviewMarkStatus
}

/** The reviewed marks of the calling user on a pull request in one client. */
export interface PullRequestReviewMarks {
  /** The head commit of the newest mark that is not at the current head, for "Since my last review". */
  lastMarkedHeadSha: string | null
  /** Why ProPR could not compare marks at earlier head commits with the current changes; those marks count as outdated. */
  liveFailure: PullRequestViewLiveFailure | null
  liveFailureMessage: string | null
  marks: PullRequestReviewMark[]
}

/** A file to mark as reviewed, or to unmark. */
export interface PullRequestReviewMarkChange {
  path: string
  reviewed: boolean
}

/** The answer to a diff request: the diff, or the current revision when the pull request has a new one. */
export type PullRequestViewFileDiffResult =
  | { revisionChanged: false; diff: PullRequestViewFileDiff }
  | { revisionChanged: true; message: string; revision: PullRequestViewRevision | null }

/** The answer to a refresh: the state after the new read, or the seconds to wait when the copy was refreshed just before. */
export type PullRequestViewRefreshResult =
  | { refreshed: true; state: PullRequestViewState }
  | { refreshed: false; retryAfterSeconds: number; message: string }

export interface PullRequestViewJob {
  clientId: string
  jobId: string
  status: JobStatus
  submittedAt: string
  completedAt: string | null
  findingCount: number | null
  totalInputTokens: number | null
  totalOutputTokens: number | null
  tokenBreakdown: TokenBreakdownEntry[]
  totalEstimatedCostUsd: number | null
  costIsApproximate: boolean
  /** Whether the job page can show a protocol of the job. A job that ended before it reached its first file has none. */
  hasProtocol: boolean
}

export interface PullRequestViewThreadPass {
  clientId: string
  threadPassId: string
  status: ThreadPassJobStatus
  createdAt: string
  completedAt: string | null
  threadCount: number
  totalInputTokens: number
  totalOutputTokens: number
  totalEstimatedCostUsd: number | null
  costIsApproximate: boolean
  errorMessage: string | null
  budgetBlockCapKind: string | null
  budgetBlockThresholdUsd: number | null
  budgetBlockSpentUsd: number | null
  /** Whether the pass recorded a protocol. A pass that failed before it evaluated a thread has none. */
  hasProtocol: boolean
}

export interface PullRequestViewMemories {
  clientId: string
  originatedMemoryCount: number
  originatedMemories: ThreadMemorySummaryDto[]
  contributedMemoryCount: number
  contributedMemories: ContributingMemorySummaryDto[]
  /** The number of newest reviews of the client whose protocols name the contributing records; null when every review was read. */
  contributionsLimitedToNewestJobs: number | null
}

export interface PullRequestViewReviews {
  clients: { clientId: string; clientName: string }[]
  totalJobs: number
  totalInputTokens: number
  totalOutputTokens: number
  aggregatedTokenBreakdown: TokenBreakdownEntry[]
  breakdownConsistent: boolean
  totalEstimatedCostUsd: number | null
  costIsApproximate: boolean
  page: number
  pageSize: number
  jobs: PullRequestViewJob[]
  threadPasses: PullRequestViewThreadPass[]
  /** How many thread passes the readable clients have for the pull request; the answer lists the newest 50. */
  totalThreadPasses: number
  threadPassTotalEstimatedCostUsd: number | null
  threadPassCostIsApproximate: boolean
  memories: PullRequestViewMemories | null
}

function identityQuery(identity: PullRequestViewIdentity) {
  return { provider: identity.provider, host: identity.host, repository: identity.repository, number: identity.number }
}

function failure(response: Response, error: unknown, fallback: string): Error {
  if (response.status === 403) {
    const requirement = readElevationRequired(error)
    if (requirement) return new ElevationRequiredError(requirement)
  }
  return new Error(getApiErrorMessage(error, fallback))
}

/** Lists the clients the caller reaches that reach the pull request. */
export async function listPullRequestViewClients(identity: PullRequestViewIdentity): Promise<PullRequestViewClients> {
  const { data, error, response } = await createAdminClient().GET('/pull-requests/view/clients', {
    params: { query: identityQuery(identity) },
  })
  if (!data) throw failure(response, error, 'The clients of the pull request could not be loaded.')
  const list = data as GeneratedClients
  return {
    clients: (list.clients ?? []).map((client) => ({
      clientId: client.clientId ?? '',
      clientName: client.clientName ?? '',
      role: client.role ?? null,
      providerScopePath: client.providerScopePath ?? '',
      providerProjectKey: client.providerProjectKey ?? '',
      repositoryId: client.repositoryId ?? '',
      indexed: client.indexed ?? false,
      liveReadable: client.liveReadable ?? false,
      contentReadable: client.contentReadable ?? false,
    })),
    defaultClientId: list.defaultClientId ?? null,
  }
}

/**
 * Maps the coordinates of a review job to the identity of the pull request. Returns null when ProPR does not know the
 * pull request in the client.
 */
export async function resolvePullRequestView(coordinates: LegacyPullRequestCoordinates): Promise<PullRequestViewIdentity | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/resolve', {
    params: {
      path: { clientId: coordinates.clientId },
      query: {
        scope: coordinates.scope ?? undefined,
        project: coordinates.project ?? undefined,
        repository: coordinates.repository,
        number: coordinates.number,
      },
    },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The pull request could not be found.')
  return {
    provider: data.provider ?? 'github',
    host: data.hostBaseUrl ?? '',
    repository: data.repositoryId ?? coordinates.repository,
    number: data.number ?? coordinates.number,
  }
}

type GeneratedPerson = NonNullable<GeneratedOverview['author']>
type GeneratedReviewer = NonNullable<GeneratedOverview['reviewers']>[number]
type GeneratedLatestReview = NonNullable<GeneratedOverview['latestReview']>
type GeneratedPendingReview = NonNullable<GeneratedOverview['pendingReview']>
type GeneratedBlockedCoordinates = NonNullable<GeneratedOverview['blockedCoordinates']>[number]
type GeneratedLinkedItem = NonNullable<GeneratedOverview['linkedItems']>[number]

function toPerson(person: GeneratedPerson | null | undefined): PullRequestPerson {
  const login = person?.login ?? ''
  return { login, displayName: person?.displayName ?? login }
}

function toReviewer(reviewer: GeneratedReviewer): PullRequestReviewer {
  return {
    person: toPerson(reviewer.person),
    vote: reviewer.vote ?? 'none',
    isRequired: reviewer.isRequired ?? false,
  }
}

function toLatestReview(review: GeneratedLatestReview | null | undefined): PullRequestLatestReview | null {
  if (!review) return null
  return {
    jobId: review.jobId ?? '',
    clientId: review.clientId ?? '',
    status: review.status ?? 'pending',
    submittedAt: review.submittedAt ?? '',
    headSha: review.headSha ?? null,
  }
}

function toPendingReview(pending: GeneratedPendingReview | null | undefined): PendingReviewDto | null {
  if (!pending) return null
  return {
    revisionKey: pending.revisionKey ?? '',
    reviewedRevisionKey: pending.reviewedRevisionKey ?? null,
    detectedAt: pending.detectedAt ?? null,
  }
}

function toBlockedCoordinates(coordinates: GeneratedBlockedCoordinates): PullRequestViewCoordinates {
  return {
    providerScopePath: coordinates.providerScopePath ?? '',
    providerProjectKey: coordinates.providerProjectKey ?? '',
    repositoryId: coordinates.repositoryId ?? '',
  }
}

function toLinkedItem(item: GeneratedLinkedItem): PullRequestViewLinkedItem {
  return {
    key: item.key ?? '',
    type: item.type ?? '',
    title: item.title ?? '',
    state: item.state ?? null,
    url: item.url ?? null,
  }
}

function toOverviewIdentity(overview: GeneratedOverview): PullRequestViewIdentity {
  return {
    provider: overview.provider ?? 'github',
    host: overview.hostBaseUrl ?? '',
    repository: overview.repositoryId ?? '',
    number: overview.number ?? 0,
  }
}

// The location of the pull request in the client and in the provider.
function toOverviewLocation(overview: GeneratedOverview) {
  return {
    clientId: overview.clientId ?? '',
    clientName: overview.clientName ?? '',
    providerScopePath: overview.providerScopePath ?? '',
    providerProjectKey: overview.providerProjectKey ?? '',
    clientRepositoryId: overview.clientRepositoryId ?? '',
    source: overview.source === 'reviewJob' ? ('reviewJob' as const) : ('index' as const),
    owner: overview.owner ?? null,
    repositoryPath: overview.repositoryPath ?? '',
    repositoryName: overview.repositoryName ?? null,
  }
}

// The pull request as the provider describes it.
function toOverviewDetails(overview: GeneratedOverview) {
  return {
    title: overview.title ?? null,
    state: overview.state ?? null,
    author: overview.author ? toPerson(overview.author) : null,
    createdAt: overview.createdAt ?? null,
    updatedAt: overview.updatedAt ?? null,
    closedAt: overview.closedAt ?? null,
    sourceBranch: overview.sourceBranch ?? null,
    targetBranch: overview.targetBranch ?? null,
    headSha: overview.headSha ?? null,
    webUrl: overview.webUrl ?? null,
    buildStatus: overview.buildStatus ?? 'none',
    reviewers: (overview.reviewers ?? []).map(toReviewer),
    votes: overview.votes ?? 'none',
    description: overview.description ?? null,
    linkedItems: (overview.linkedItems ?? []).map(toLinkedItem),
    contentSource: overview.contentSource ?? 'retained',
    contentReadAt: overview.contentReadAt ?? null,
    liveFailure: overview.liveFailure ?? null,
  }
}

// The reviews of ProPR on the pull request and the settings that hold them back.
function toOverviewReviewState(overview: GeneratedOverview) {
  return {
    latestReview: toLatestReview(overview.latestReview),
    blocked: overview.blocked ?? false,
    blockedCoordinates: (overview.blockedCoordinates ?? []).map(toBlockedCoordinates),
    automaticReviewsSuppressed: overview.automaticReviewsSuppressed ?? false,
    pendingReview: toPendingReview(overview.pendingReview),
    reviewProviderScopePath: overview.reviewProviderScopePath ?? null,
    reviewProviderProjectKey: overview.reviewProviderProjectKey ?? null,
    reviewRepositoryId: overview.reviewRepositoryId ?? null,
    hasActiveReview: overview.hasActiveReview ?? false,
    hasRunningReview: overview.hasRunningReview ?? false,
  }
}

function toOverview(overview: GeneratedOverview): PullRequestViewOverview {
  return {
    identity: toOverviewIdentity(overview),
    ...toOverviewLocation(overview),
    ...toOverviewDetails(overview),
    ...toOverviewReviewState(overview),
  }
}

/** Reads the overview of the pull request in the client. Returns null when the client does not reach the pull request. */
export async function getPullRequestViewOverview(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestViewOverview | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The pull request could not be loaded.')
  return toOverview(data)
}

function toThread(thread: GeneratedThread): PullRequestViewThread {
  return {
    threadId: thread.threadId ?? null,
    kind: thread.kind ?? (thread.filePath ? 'file' : 'general'),
    filePath: thread.filePath ?? null,
    line: thread.line ?? null,
    oldLine: thread.oldLine ?? null,
    startLine: thread.startLine ?? null,
    status: thread.status ?? null,
    updatedAt: thread.updatedAt ?? null,
    reviewState: thread.reviewState ?? null,
    comments: (thread.comments ?? []).map((comment) => ({
      commentId: comment.commentId ?? null,
      authorIdentity: comment.authorIdentity ?? '',
      authorDisplayName: comment.authorDisplayName ?? comment.authorIdentity ?? '',
      isAiAuthored: comment.isAiAuthored ?? false,
      isSystem: comment.isSystem ?? false,
      publishedAt: comment.publishedAt ?? null,
      editedAt: comment.editedAt ?? null,
      body: comment.body ?? '',
      originatingJobId: comment.originatingJobId ?? null,
    })),
  }
}

/**
 * Reads the conversation of the pull request in the client: live, from the temporary copy, or from the retained data
 * when ProPR cannot read live. Returns null when the client does not reach the pull request.
 */
export async function getPullRequestViewThreads(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestViewConversation | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/threads', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The conversation of the pull request could not be loaded.')
  const conversation = data as GeneratedThreads
  return {
    source: conversation.source ?? 'unavailable',
    readAt: conversation.readAt ?? null,
    liveFailure: conversation.liveFailure ?? null,
    threads: (conversation.threads ?? []).map(toThread),
  }
}

function toState(state: GeneratedState): PullRequestViewState {
  return { source: state.source ?? 'unavailable', liveFailure: state.liveFailure ?? null, stamp: state.stamp ?? '', headSha: state.headSha ?? null }
}

/** Reads the state of the pull request in the client for polling. Returns null when the client does not reach the pull request. */
export async function getPullRequestViewState(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestViewState | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/state', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The state of the pull request could not be read.')
  return toState(data)
}

/**
 * Makes ProPR read the overview and the conversation from the provider again. ProPR accepts one refresh per pull
 * request and client every 10 seconds and answers an earlier one with the seconds to wait. Returns null when the
 * client does not reach the pull request.
 */
export async function refreshPullRequestView(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestViewRefreshResult | null> {
  const { data, error, response } = await createAdminClient().POST('/clients/{clientId}/pull-requests/view/refresh', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (response.status === 429) {
    const refused = (error ?? {}) as GeneratedRefreshRefused
    const header = Number.parseInt(response.headers.get('Retry-After') ?? '', 10)
    const seconds = refused.retryAfterSeconds ?? (Number.isFinite(header) ? header : 10)
    return { refreshed: false, retryAfterSeconds: Math.max(1, seconds), message: refused.error ?? 'ProPR refreshed this pull request a moment ago.' }
  }
  if (!data) throw failure(response, error, 'The pull request could not be refreshed.')
  return { refreshed: true, state: toState(data) }
}

function toRevision(revision: GeneratedRevision | null | undefined): PullRequestViewRevision | null {
  if (!revision?.key) return null
  return { key: revision.key, headSha: revision.headSha ?? null, baseSha: revision.baseSha ?? null, iteration: revision.iteration ?? null }
}

/**
 * Reads the changed files of the pull request in the client at its current revision, live or from the temporary copy.
 * With `compareTo`, the head commit of a completed ProPR review, the list holds the files that changed since that
 * review. With `commit`, a commit of the commit list, the list holds the files that the commit changes against its first
 * parent. Returns null when the client does not reach the pull request.
 */
export async function getPullRequestViewFiles(
  clientId: string,
  identity: PullRequestViewIdentity,
  compareTo: string | null = null,
  commit: string | null = null,
): Promise<PullRequestViewFiles | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/files', {
    params: { path: { clientId }, query: { ...identityQuery(identity), compareTo: compareTo ?? undefined, commit: commit ?? undefined } },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The changed files of the pull request could not be loaded.')
  const files = data as GeneratedFiles
  return {
    source: files.source ?? 'unavailable',
    readAt: files.readAt ?? null,
    liveFailure: files.liveFailure ?? null,
    liveFailureMessage: files.liveFailureMessage ?? null,
    revision: toRevision(files.revision),
    compareTo: files.compareTo ?? null,
    lastReviewedHeadSha: files.lastReviewedHeadSha ?? null,
    files: (files.files ?? []).map((file) => ({
      filePath: file.filePath ?? '',
      originalPath: file.originalPath ?? null,
      changeType: file.changeType ?? 'Modified',
      revisionKey: file.revisionKey ?? '',
      additions: file.additions ?? null,
      deletions: file.deletions ?? null,
    })),
    commit: files.commit ?? null,
    commitParent: files.commitParent ?? null,
  }
}

/**
 * Reads the diff of one changed file at the revision of the file list that holds it. When the pull request has a new
 * revision since, the answer holds the current revision and the caller loads the file list again. With `commit`, the
 * diff shows the change of the file in that commit against its first parent. Returns null when the client does not reach
 * the pull request or the pull request does not change the file in this revision.
 */
export async function getPullRequestViewFileDiff(
  clientId: string,
  identity: PullRequestViewIdentity,
  revision: string,
  path: string,
  compareTo: string | null = null,
  commit: string | null = null,
): Promise<PullRequestViewFileDiffResult | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/file-diff', {
    params: { path: { clientId }, query: { ...identityQuery(identity), revision, path, compareTo: compareTo ?? undefined, commit: commit ?? undefined } },
  })
  if (response.status === 404) return null
  if (response.status === 409) {
    const changed = (error ?? {}) as GeneratedRevisionChanged
    return {
      revisionChanged: true,
      message: changed.error ?? 'The pull request has a new revision. Load its changes again.',
      revision: toRevision(changed.revision),
    }
  }
  if (!data) throw failure(response, error, 'The diff of the file could not be loaded.')
  const diff = data as GeneratedFileDiff
  return {
    revisionChanged: false,
    diff: {
      filePath: diff.filePath ?? path,
      originalPath: diff.originalPath ?? null,
      changeType: diff.changeType ?? null,
      unifiedDiff: diff.unifiedDiff ?? null,
      isBinary: diff.isBinary ?? false,
      availability: diff.availability ?? 'ProviderUnavailable',
      availabilityMessage: diff.availabilityMessage ?? null,
      additions: diff.additions ?? null,
      deletions: diff.deletions ?? null,
      revisionKey: diff.revisionKey ?? null,
      compareTo: diff.compareTo ?? null,
      source: diff.source ?? 'unavailable',
      liveFailure: diff.liveFailure ?? null,
    },
  }
}

/**
 * Reads the iterations or commits of the pull request in the client, live or from the temporary copy. The file list
 * accepts the head commit of each in `compareTo`. Returns null when the client does not reach the pull request.
 */
export async function getPullRequestViewRevisions(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestViewRevisions | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/revisions', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The revisions of the pull request could not be loaded.')
  const revisions = data as GeneratedRevisions
  return {
    source: revisions.source ?? 'unavailable',
    liveFailure: revisions.liveFailure ?? null,
    liveFailureMessage: revisions.liveFailureMessage ?? null,
    revision: toRevision(revisions.revision),
    revisions: (revisions.revisions ?? []).map((entry) => ({
      headSha: entry.headSha ?? '',
      iteration: entry.iteration ?? null,
      title: entry.title ?? null,
      author: entry.author ?? null,
      createdAt: entry.createdAt ?? null,
    })),
    truncated: revisions.truncated ?? false,
  }
}

/**
 * Reads the commits of the pull request in the client in the order of the provider, live or from the temporary copy.
 * The file list and the diff accept each commit in `commit`. Returns null when the client does not reach the pull
 * request.
 */
export async function getPullRequestViewCommits(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestViewCommits | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/commits', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'The commits of the pull request could not be loaded.')
  const commits = data as GeneratedCommits
  return {
    source: commits.source ?? 'unavailable',
    liveFailure: commits.liveFailure ?? null,
    liveFailureMessage: commits.liveFailureMessage ?? null,
    revision: toRevision(commits.revision),
    commits: (commits.commits ?? []).map((commit) => ({
      sha: commit.sha ?? '',
      parents: commit.parents ?? [],
      subject: commit.subject ?? null,
      message: commit.message ?? null,
      messageTruncated: commit.messageTruncated ?? false,
      authorName: commit.authorName ?? null,
      authoredAt: commit.authoredAt ?? null,
    })),
    truncated: commits.truncated ?? false,
    limit: commits.limit ?? 250,
  }
}

/** Reads the files that the calling user marked as reviewed. Returns null when the client does not reach the pull request. */
export async function getPullRequestReviewMarks(clientId: string, identity: PullRequestViewIdentity): Promise<PullRequestReviewMarks | null> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/pull-requests/view/review-marks', {
    params: { path: { clientId }, query: identityQuery(identity) },
  })
  if (response.status === 404) return null
  if (!data) throw failure(response, error, 'ProPR could not load your reviewed marks.')
  const marks = data as GeneratedReviewMarks
  return {
    lastMarkedHeadSha: marks.lastMarkedHeadSha ?? null,
    liveFailure: marks.liveFailure ?? null,
    liveFailureMessage: marks.liveFailureMessage ?? null,
    marks: (marks.marks ?? []).map((mark) => ({
      filePath: mark.filePath ?? '',
      headSha: mark.headSha ?? '',
      status: mark.status ?? 'outdated',
    })),
  }
}

/**
 * Marks files as reviewed by the calling user, or removes their marks. `headSha` is the head commit of the file list in
 * which the user marked the files. Returns false when the client does not reach the pull request.
 */
export async function setPullRequestReviewMarks(
  clientId: string,
  identity: PullRequestViewIdentity,
  headSha: string,
  files: PullRequestReviewMarkChange[],
): Promise<boolean> {
  const { error, response } = await createAdminClient().PUT('/clients/{clientId}/pull-requests/view/review-marks', {
    params: { path: { clientId }, query: identityQuery(identity) },
    body: { headSha, files },
  })
  if (response.status === 404) return false
  if (!response.ok) throw failure(response, error, 'ProPR could not save your reviewed marks.')
  return true
}

function toReviews(reviews: GeneratedReviews): PullRequestViewReviews {
  return {
    clients: (reviews.clients ?? []).map((client) => ({ clientId: client.clientId ?? '', clientName: client.clientName ?? '' })),
    totalJobs: reviews.totalJobs ?? 0,
    totalInputTokens: reviews.totalInputTokens ?? 0,
    totalOutputTokens: reviews.totalOutputTokens ?? 0,
    aggregatedTokenBreakdown: reviews.aggregatedTokenBreakdown ?? [],
    breakdownConsistent: reviews.breakdownConsistent ?? true,
    totalEstimatedCostUsd: reviews.totalEstimatedCostUsd ?? null,
    costIsApproximate: reviews.costIsApproximate ?? false,
    page: reviews.page ?? 1,
    pageSize: reviews.pageSize ?? 20,
    jobs: (reviews.jobs ?? []).map((job) => ({
      clientId: job.clientId ?? '',
      jobId: job.jobId ?? '',
      status: job.status ?? 'pending',
      submittedAt: job.submittedAt ?? '',
      completedAt: job.completedAt ?? null,
      findingCount: job.findingCount ?? null,
      totalInputTokens: job.totalInputTokens ?? null,
      totalOutputTokens: job.totalOutputTokens ?? null,
      tokenBreakdown: job.tokenBreakdown ?? [],
      totalEstimatedCostUsd: job.totalEstimatedCostUsd ?? null,
      costIsApproximate: job.costIsApproximate ?? false,
      hasProtocol: job.hasProtocol ?? true,
    })),
    threadPasses: (reviews.threadPasses ?? []).map((pass) => ({
      clientId: pass.clientId ?? '',
      threadPassId: pass.threadPassId ?? '',
      status: pass.status ?? 'pending',
      createdAt: pass.createdAt ?? '',
      completedAt: pass.completedAt ?? null,
      threadCount: pass.threadCount ?? 0,
      totalInputTokens: pass.totalInputTokens ?? 0,
      totalOutputTokens: pass.totalOutputTokens ?? 0,
      totalEstimatedCostUsd: pass.totalEstimatedCostUsd ?? null,
      costIsApproximate: pass.costIsApproximate ?? false,
      errorMessage: pass.errorMessage ?? null,
      budgetBlockCapKind: pass.budgetBlockCapKind ?? null,
      budgetBlockThresholdUsd: pass.budgetBlockThresholdUsd ?? null,
      budgetBlockSpentUsd: pass.budgetBlockSpentUsd ?? null,
      hasProtocol: pass.hasProtocol ?? true,
    })),
    totalThreadPasses: reviews.totalThreadPasses ?? reviews.threadPasses?.length ?? 0,
    threadPassTotalEstimatedCostUsd: reviews.threadPassTotalEstimatedCostUsd ?? null,
    threadPassCostIsApproximate: reviews.threadPassCostIsApproximate ?? false,
    memories: reviews.memories
      ? {
          clientId: reviews.memories.clientId ?? '',
          originatedMemoryCount: reviews.memories.originatedMemoryCount ?? 0,
          originatedMemories: (reviews.memories.originatedMemories ?? []) as ThreadMemorySummaryDto[],
          contributedMemoryCount: reviews.memories.contributedMemoryCount ?? 0,
          contributedMemories: (reviews.memories.contributedMemories ?? []) as ContributingMemorySummaryDto[],
          contributionsLimitedToNewestJobs: reviews.memories.contributionsLimitedToNewestJobs ?? null,
        }
      : null,
  }
}

/**
 * Lists the review jobs and thread passes of the pull request in every client the caller may read, and the memory
 * records of the selected client.
 */
export async function listPullRequestViewReviews(
  identity: PullRequestViewIdentity,
  options: { clientId?: string | null; page?: number; pageSize?: number } = {},
): Promise<PullRequestViewReviews> {
  const { data, error, response } = await createAdminClient().GET('/pull-requests/view/reviews', {
    params: {
      query: {
        ...identityQuery(identity),
        clientId: options.clientId ?? undefined,
        page: options.page,
        pageSize: options.pageSize,
      },
    },
  })
  if (!data) throw failure(response, error, 'The reviews of the pull request could not be loaded.')
  return toReviews(data)
}
