// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock data of the PR view. A pull request is known through the pull request list of the mock data, where Acme Corp
// and Umbrella Corp both reach acme/shop, or through the review jobs of the review history, which no pull request list
// lists. The coordinates of an old link resolve to the identity of a known pull request; other coordinates resolve to an
// identity built from them, so every link of the review history opens a view.

import { http, HttpResponse, delay } from 'msw'
import { buildMockPullRequests, setMockListHead } from '@/mocks/pullRequestHubMocks'
import { mockReviewActionsOf, withMockPullRequestActions } from '@/mocks/pullRequestHubActionMocks'
import { pullRequestCommentHandlers, withWrittenComments, writtenStamp, type CommentTarget, type MockThread } from '@/mocks/pullRequestCommentMocks'
import { pullRequestMergeHandlers } from '@/mocks/pullRequestMergeMocks'
import { pullRequestStateActionHandlers } from '@/mocks/pullRequestStateActionMocks'
import { withStoredState } from '@/mocks/pullRequestStateMocks'
import { pullRequestReviewDraftHandlers } from '@/mocks/pullRequestReviewDraftMocks'
import { pullRequestVoteHandlers, summarizeMockVotes, voteThreadsOf, withStoredVotes, type VoteTarget } from '@/mocks/pullRequestVoteMocks'
import { retainedArchiveThreads } from '@/mocks/retainedArchiveMocks'

type Provider = 'azureDevOps' | 'github' | 'gitLab' | 'forgejo'

interface ViewClient {
  clientId: string
  clientName: string
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
}

interface ViewJob {
  jobId: string
  clientId: string
  status: string
  submittedAt: string
  findingCount: number | null
  totalInputTokens: number
  totalOutputTokens: number
  totalEstimatedCostUsd: number | null
  /** The model of the job; the jobs of the pull request list use gpt-5.4-mini. */
  aiModel?: string
  /** When the job finished; a finished job without it finished five minutes after its submission. */
  completedAt?: string
  /** The head commit that the job reviewed, which the changes since the last review compare with. */
  headSha?: string | null
}

interface ViewEntry {
  provider: Provider
  hostBaseUrl: string
  repositoryId: string
  number: number
  source: 'index' | 'reviewJob'
  owner: string | null
  repositoryPath: string
  repositoryName: string | null
  title: string
  state: string | null
  author: { login: string; displayName: string } | null
  createdAt: string | null
  updatedAt: string | null
  closedAt: string | null
  sourceBranch: string | null
  targetBranch: string | null
  headSha: string | null
  webUrl: string | null
  buildStatus: string
  reviewers: Array<{ person: { login: string; displayName: string }; vote: string; isRequired: boolean }>
  votes: string
  clients: ViewClient[]
  jobs: ViewJob[]
  /** The list item of the pull request list, whose review actions the header of the view shares. */
  listKey: string | null
}

/**
 * The latest review, the unfinished reviews and the pause of automatic reviews that the review actions of the list
 * record per client.
 */
interface ListedClientState {
  latestReview: { jobId: string; clientId: string; status: string; submittedAt: string; headSha: string | null } | null
  automaticReviewsSuppressed: boolean
  hasActiveReview: boolean
  hasRunningReview: boolean
}

const UNFINISHED_STATUSES = new Set(['pending', 'processing', 'budgetHeld', 'budgetExceeded', 'admissionHeld'])
const RUNNING_STATUSES = new Set(['pending', 'processing', 'admissionHeld'])

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
// The conversation is dated from the start of the mock, so every read of the same pull request answers the same times.
const CONVERSATION_EPOCH = Date.now()
const conversationAt = (minutesBefore: number) => new Date(CONVERSATION_EPOCH - minutesBefore * 60_000).toISOString()
const hostKey = (host: string) => host.trim().replace(/\/+$/, '').toLowerCase()
const entryKey = (provider: string, host: string, repository: string, number: number) =>
  `${provider.toLowerCase()}|${hostKey(host)}|${repository.toLowerCase()}|${number}`

const usage = (index: number) => ({
  findingCount: (index % 4) + 1,
  totalInputTokens: 18_000 + index * 2_500,
  totalOutputTokens: 1_200 + index * 150,
  totalEstimatedCostUsd: Number((0.04 + index * 0.012).toFixed(4)),
})

function indexedEntries(): ViewEntry[] {
  return buildMockPullRequests().map((item) => ({
    provider: item.provider,
    hostBaseUrl: item.hostBaseUrl,
    repositoryId: item.clients[0]!.repositoryId,
    number: item.number,
    source: 'index' as const,
    owner: item.owner,
    repositoryPath: item.repositoryPath,
    repositoryName: item.repositoryName,
    title: item.title,
    state: item.state,
    author: item.author,
    createdAt: item.createdAt,
    updatedAt: item.updatedAt,
    closedAt: item.closedAt,
    sourceBranch: item.sourceBranch,
    targetBranch: item.targetBranch,
    headSha: item.headSha,
    webUrl: item.webUrl,
    buildStatus: item.buildStatus,
    reviewers: item.reviewers,
    votes: item.votes,
    clients: item.clients.map(({ clientId, clientName, providerScopePath, providerProjectKey, repositoryId }) =>
      ({ clientId, clientName, providerScopePath, providerProjectKey, repositoryId })),
    jobs: item.reviews.map((review, index) => ({
      jobId: review.jobId,
      clientId: review.clientId,
      status: review.status,
      submittedAt: review.submittedAt,
      headSha: review.headSha,
      ...usage(index),
    })),
    listKey: item.key,
  }))
}

// The pull request of the review history and of the retained archive. The client lists no pull request of this
// repository, so the view describes it from its newest review job.
const reviewHistoryEntry: ViewEntry = {
  provider: 'azureDevOps',
  hostBaseUrl: 'https://dev.azure.com',
  repositoryId: 'backend-service',
  number: 42,
  source: 'reviewJob',
  owner: null,
  repositoryPath: 'backend-service',
  repositoryName: 'backend-service',
  title: 'feat: Add authentication middleware',
  state: null,
  author: { login: 'jane.developer', displayName: 'Jane Developer' },
  createdAt: null,
  updatedAt: null,
  closedAt: null,
  sourceBranch: 'feature/auth-middleware',
  targetBranch: 'main',
  headSha: null,
  webUrl: null,
  buildStatus: 'none',
  reviewers: [],
  votes: 'none',
  clients: [{
    clientId: '1',
    clientName: 'Acme Corp',
    providerScopePath: 'https://dev.azure.com/acme',
    providerProjectKey: 'proj-x',
    repositoryId: 'backend-service',
  }],
  // job-123 has the status, the tokens, the cost, the findings and the model of its card in the review history, so its
  // job page shows the same values from both places.
  jobs: [
    {
      jobId: 'job-123',
      clientId: '1',
      status: 'completed',
      submittedAt: minutesAgo(60 * 24),
      findingCount: 3,
      totalInputTokens: 12_000,
      totalOutputTokens: 850,
      totalEstimatedCostUsd: 0.0426,
      aiModel: 'claude-opus-4-5',
      headSha: '5e2c9a1fd96bd6c5bb1292c6a29a3e70d9c8657f',
    },
    { jobId: 'job-122', clientId: '1', status: 'superseded', submittedAt: minutesAgo(60 * 30), ...usage(1) },
  ],
  listKey: null,
}

// Pull requests of Acme Corp that the PR view reads live and the pull request list does not list. The GitHub pull
// request and the GitLab merge request on gitlab.example.com give the comments of the PR view a provider with quote
// replies and Resolve, and a host for which the mock user has no personal token. The GitLab merge request on gitlab.com,
// for which alice has a token, takes her approval and its withdrawal, and the Azure DevOps pull request of alice shows
// the note on an approval of the author that the branch policy does not count. The GitHub pull request on acme/handbook
// changes Markdown files and a script, and its comments hold suggested changes.
type ViewOnlyFields = Pick<ViewEntry, 'provider' | 'hostBaseUrl' | 'repositoryId' | 'number' | 'owner' | 'repositoryPath' | 'repositoryName' | 'title' | 'headSha' | 'webUrl'>
  & { projectKey: string; author?: ViewEntry['author'] }
const viewOnlyEntry = (fields: ViewOnlyFields): ViewEntry => ({
  provider: fields.provider,
  hostBaseUrl: fields.hostBaseUrl,
  repositoryId: fields.repositoryId,
  number: fields.number,
  source: 'index',
  owner: fields.owner,
  repositoryPath: fields.repositoryPath,
  repositoryName: fields.repositoryName,
  title: fields.title,
  state: 'open',
  author: fields.author ?? { login: 'carol', displayName: 'Carol Review' },
  createdAt: minutesAgo(60 * 6),
  updatedAt: minutesAgo(45),
  closedAt: null,
  sourceBranch: 'feature/delivery-date',
  targetBranch: 'main',
  headSha: fields.headSha,
  webUrl: fields.webUrl,
  buildStatus: 'succeeded',
  reviewers: [],
  votes: 'none',
  clients: [{
    clientId: '1',
    clientName: 'Acme Corp',
    providerScopePath: fields.hostBaseUrl,
    providerProjectKey: fields.projectKey,
    repositoryId: fields.repositoryId,
  }],
  jobs: [],
  listKey: null,
})

const handbookEntry = viewOnlyEntry({
  provider: 'github', hostBaseUrl: 'https://github.com', repositoryId: 'acme/handbook', number: 9, owner: 'acme',
  repositoryPath: 'acme/handbook', repositoryName: 'handbook', title: 'Describe the release process in the handbook',
  headSha: '8b2d4f6a1c3e40516273849a0b1c2d3e4f5061dd', webUrl: 'https://github.com/acme/handbook/pull/9', projectKey: 'acme',
  author: { login: 'alice', displayName: 'Alice Example' },
})

const viewOnlyEntries: ViewEntry[] = [
  viewOnlyEntry({
    provider: 'github', hostBaseUrl: 'https://github.com', repositoryId: 'acme/storefront', number: 7, owner: 'acme',
    repositoryPath: 'acme/storefront', repositoryName: 'storefront', title: 'Show the delivery date in the cart',
    headSha: '7a1c4e9b2d3f40516273849a0b1c2d3e4f506172', webUrl: 'https://github.com/acme/storefront/pull/7', projectKey: 'acme',
  }),
  viewOnlyEntry({
    provider: 'gitLab', hostBaseUrl: 'https://gitlab.example.com', repositoryId: '301', number: 12, owner: 'acme/platform',
    repositoryPath: 'acme/platform/shop', repositoryName: 'shop', title: 'Show the delivery date in the cart',
    headSha: '3c5e7a9b1d2f40516273849a0b1c2d3e4f5061aa', webUrl: 'https://gitlab.example.com/acme/platform/shop/-/merge_requests/12',
    projectKey: 'acme/platform',
  }),
  viewOnlyEntry({
    provider: 'gitLab', hostBaseUrl: 'https://gitlab.com', repositoryId: '402', number: 5, owner: 'acme',
    repositoryPath: 'acme/web', repositoryName: 'web', title: 'Cache the product images at the edge',
    headSha: '4d6f8b0c2e3a40516273849a0b1c2d3e4f5061bb', webUrl: 'https://gitlab.com/acme/web/-/merge_requests/5', projectKey: 'acme',
  }),
  viewOnlyEntry({
    provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com', repositoryId: 'repo-propr', number: 1201, owner: 'Platform',
    repositoryPath: 'Platform/propr', repositoryName: 'propr', title: 'Name the token in the vote menu',
    headSha: '6e8a0c2d4f5b40516273849a0b1c2d3e4f5061cc', webUrl: 'https://dev.azure.com/meister-dev/Platform/_git/propr/pullrequest/1201',
    projectKey: 'project-platform', author: { login: 'alice', displayName: 'Alice Example' },
  }),
  handbookEntry,
]

// Acme Corp has reviewed acme/shop #42 often enough to need a second page, and Umbrella Corp reviewed it as well.
function withReviewHistory(entries: ViewEntry[]): ViewEntry[] {
  const cart = entries.find((entry) => entry.repositoryPath === 'acme/shop' && entry.number === 42)
  if (cart) {
    for (let index = 0; index < 22; index++) {
      cart.jobs.push({
        jobId: `job-hub-cart-${index + 1}`,
        clientId: '1',
        status: index % 5 === 4 ? 'failed' : 'completed',
        submittedAt: minutesAgo(60 * 8 + index * 90),
        ...usage(index + 3),
      })
    }
  }
  return [...entries, ...viewOnlyEntries, reviewHistoryEntry]
}

const entries = new Map<string, ViewEntry>(
  withReviewHistory(indexedEntries()).map((entry) => [entryKey(entry.provider, entry.hostBaseUrl, entry.repositoryId, entry.number), entry]),
)

// Identities that the resolution of other coordinates built during this page load, with the client and its
// coordinates. They behave like pull requests described by a review job. An identity that the mock data already
// knows keeps its entry, so its clients and jobs stay as they are.
function remember(entry: ViewEntry): ViewEntry {
  const key = entryKey(entry.provider, entry.hostBaseUrl, entry.repositoryId, entry.number)
  const existing = entries.get(key)
  if (existing) return existing
  entries.set(key, entry)
  return entry
}

const CLIENT_NAMES: Record<string, string> = { '1': 'Acme Corp', '2': 'Globex Inc', '3': 'Umbrella Corp' }

function providerOfScope(scope: string): { provider: Provider; hostBaseUrl: string } {
  let host = scope
  try {
    host = new URL(scope).origin
  } catch {
    // A scope that is no URL stays the host as written.
  }
  if (/dev\.azure\.com|visualstudio\.com/i.test(host)) return { provider: 'azureDevOps', hostBaseUrl: host }
  if (/github/i.test(host)) return { provider: 'github', hostBaseUrl: host }
  if (/gitlab/i.test(host)) return { provider: 'gitLab', hostBaseUrl: host }
  return { provider: 'forgejo', hostBaseUrl: host }
}

function resolveLegacy(clientId: string, scope: string | null, project: string | null, repository: string, number: number) {
  const matches = (client: ViewClient) =>
    client.clientId === clientId &&
    client.repositoryId.toLowerCase() === repository.toLowerCase() &&
    (!scope || hostKey(client.providerScopePath) === hostKey(scope)) &&
    (!project || client.providerProjectKey.toLowerCase() === project.toLowerCase())
  const known = [...entries.values()].find((entry) => entry.number === number && entry.clients.some(matches))
  if (known) return known
  if (!scope) return null

  const { provider, hostBaseUrl } = providerOfScope(scope)
  return remember({
    ...reviewHistoryEntry,
    provider,
    hostBaseUrl,
    repositoryId: repository,
    number,
    repositoryPath: repository,
    repositoryName: repository,
    title: `Pull request #${number}`,
    author: null,
    sourceBranch: null,
    targetBranch: null,
    clients: [{ clientId, clientName: CLIENT_NAMES[clientId] ?? 'Client ' + clientId, providerScopePath: scope, providerProjectKey: project ?? '', repositoryId: repository }],
    jobs: [],
  })
}

/** The key of the current revision of a pull request of the mock installation, as a comment on lines names it. */
export function mockRevisionKey(provider: string, hostBaseUrl: string, repositoryId: string, number: number): string {
  const entry = findEntry(new URL(`http://mock?${new URLSearchParams({ provider, host: hostBaseUrl, repository: repositoryId, number: String(number) })}`))
  return entry ? revisionOf(entry).key : ''
}

function findEntry(url: URL): ViewEntry | null {
  const provider = url.searchParams.get('provider') ?? ''
  const host = url.searchParams.get('host') ?? ''
  const repository = url.searchParams.get('repository') ?? ''
  const number = Number(url.searchParams.get('number'))
  return entries.get(entryKey(provider, host, repository, number)) ?? null
}

const byName = (left: ViewClient, right: ViewClient) => left.clientName.localeCompare(right.clientName)

function identityOf(entry: ViewEntry) {
  return { provider: entry.provider, hostBaseUrl: entry.hostBaseUrl, repositoryId: entry.repositoryId, number: entry.number }
}

// The latest review, the unfinished reviews and the pause of automatic reviews of the pull request in the client. The
// review actions of the Pull Requests tab record them per client, and the header and the state stamp show the same
// values. A pull request outside the list takes them from its review jobs.
function reviewActionsOf(entry: ViewEntry, client: ViewClient) {
  const newest = newestJobOf(entry, client)
  const listed = entry.listKey
    ? (withMockPullRequestActions({ items: [{ key: entry.listKey, number: entry.number, clients: [client] }] })
      .items[0]!.clients[0] as unknown as ListedClientState)
    : null
  const latestReview = listed
    ? listed.latestReview
    : newest
      ? { jobId: newest.jobId, clientId: client.clientId, status: newest.status, submittedAt: newest.submittedAt, headSha: entry.headSha }
      : null
  const statuses = jobsWithActions(entry).filter((job) => job.clientId === client.clientId).map((job) => job.status)
  return {
    latestReview,
    automaticReviewsSuppressed: listed?.automaticReviewsSuppressed ?? false,
    hasActiveReview: listed?.hasActiveReview ?? statuses.some((status) => UNFINISHED_STATUSES.has(status)),
    hasRunningReview: listed?.hasRunningReview ?? statuses.some((status) => RUNNING_STATUSES.has(status)),
  }
}

function newestJobOf(entry: ViewEntry, client: ViewClient) {
  return entry.jobs.filter((job) => job.clientId === client.clientId).sort((left, right) => right.submittedAt.localeCompare(left.submittedAt))[0] ?? null
}

// The reviewers with the votes that alice cast in the PR view, and the vote summary that follows from them. A pull
// request of the review history lists no reviewers.
function reviewersOf(entry: ViewEntry) {
  if (entry.source !== 'index') return { reviewers: entry.reviewers, votes: entry.votes }
  const reviewers = withStoredVotes(keyOfEntry(entry), entry.reviewers as Parameters<typeof withStoredVotes>[1])
  return { reviewers, votes: summarizeMockVotes(reviewers) }
}

// The state, the closing time and the title of the pull request, which the actions of the PR view change.
function currentStateOf(entry: ViewEntry) {
  return withStoredState(keyOfEntry(entry), { state: entry.state, closedAt: entry.closedAt, title: entry.title })
}

function overviewOf(entry: ViewEntry, client: ViewClient) {
  const newest = newestJobOf(entry, client)
  const { latestReview, automaticReviewsSuppressed, hasActiveReview, hasRunningReview } = reviewActionsOf(entry, client)

  return {
    ...identityOf(entry),
    clientId: client.clientId,
    clientName: client.clientName,
    providerScopePath: client.providerScopePath,
    providerProjectKey: client.providerProjectKey,
    clientRepositoryId: client.repositoryId,
    source: entry.source,
    owner: entry.owner,
    repositoryPath: entry.repositoryPath,
    repositoryName: entry.repositoryName,
    author: entry.author,
    createdAt: entry.createdAt,
    updatedAt: entry.updatedAt,
    ...currentStateOf(entry),
    sourceBranch: entry.sourceBranch,
    targetBranch: entry.targetBranch,
    headSha: entry.headSha,
    webUrl: entry.webUrl,
    buildStatus: entry.buildStatus,
    ...reviewersOf(entry),
    latestReview,
    blocked: false,
    blockedCoordinates: [],
    automaticReviewsSuppressed,
    pendingReview: null,
    reviewProviderScopePath: newest ? client.providerScopePath : null,
    reviewProviderProjectKey: newest ? client.providerProjectKey : null,
    reviewRepositoryId: newest ? client.repositoryId : null,
    ...liveOverviewOf(entry, client),
    hasActiveReview,
    hasRunningReview,
  }
}

// The live content of the PR view. A pull request of the pull request list counts as covered, and each part of its
// content, the overview and the conversation, is read live or from the copy of a read of that part within the last
// minute. A pull request that appears only in the review history is not covered, so the view falls back to the
// retained data, and its state is unavailable.
const FRESH_FOR_MS = 60_000
const REFRESH_INTERVAL_MS = 10_000
type ContentPart = 'overview' | 'threads'
const readTimes = new Map<string, number>()
const forcedTimes = new Map<string, number>()
const copyKey = (entry: ViewEntry, client: ViewClient) =>
  `${client.clientId}|${entryKey(entry.provider, entry.hostBaseUrl, entry.repositoryId, entry.number)}`

function readOf(entry: ViewEntry, client: ViewClient, part: ContentPart, forced = false) {
  if (entry.source !== 'index') {
    return { source: 'retained' as const, readAt: null as string | null, liveFailure: 'notCovered' as const }
  }
  const key = `${copyKey(entry, client)}|${part}`
  const now = Date.now()
  const last = readTimes.get(key)
  if (!forced && last !== undefined && now - last < FRESH_FOR_MS) {
    return { source: 'copy' as const, readAt: new Date(last).toISOString(), liveFailure: null }
  }
  readTimes.set(key, now)
  return { source: 'live' as const, readAt: new Date(now).toISOString(), liveFailure: null }
}

// The base commit follows from the first 32 characters of the head commit, which a simulated push keeps.
function baseShaOf(entry: ViewEntry) {
  return entry.headSha ? `${entry.headSha.slice(0, 32)}ba5e0000` : null
}

function liveOverviewOf(entry: ViewEntry, client: ViewClient) {
  const read = readOf(entry, client, 'overview')
  if (read.source === 'retained') {
    return { description: null, linkedItems: [], baseSha: null, contentSource: read.source, contentReadAt: null, liveFailure: read.liveFailure }
  }
  const host = entry.hostBaseUrl.replace(/\/+$/, '')
  return {
    description: `${entry.title}.\n\n- Adds the change behind a setting.\n- Covers it with tests.\n\nRequested in #3.`,
    linkedItems: [{ key: '3', type: 'Issue', title: 'Support discount codes at checkout', state: 'open', url: `${host}/issues/3` }],
    baseSha: baseShaOf(entry),
    contentSource: read.source,
    contentReadAt: read.readAt,
    liveFailure: null,
  }
}

const comment = (id: string, login: string, displayName: string, publishedAt: string, body: string, extra: Partial<{ isAiAuthored: boolean; isSystem: boolean; originatingJobId: string | null }> = {}) => ({
  commentId: id,
  authorIdentity: login,
  authorDisplayName: displayName,
  isAiAuthored: extra.isAiAuthored ?? false,
  isSystem: extra.isSystem ?? false,
  publishedAt,
  editedAt: null,
  body,
  originatingJobId: extra.originatingJobId ?? null,
})

// ProPR writes the classification and the risk of a finding as a first line of shields.io badges.
const shield = (label: string, value: string, colour: string) =>
  `![${label}: ${value}](https://img.shields.io/badge/${encodeURIComponent(label)}-${encodeURIComponent(value)}-${colour}?style=flat-square)`

// ProPR appends a suggested fix between two markers: a fence named `suggestion` where the provider can apply the fix,
// and otherwise a labelled fence in the language of the file.
const suggestedFix = (info: string, lines: string[], labelled = false) =>
  `\n\n<!-- propr-suggested-fix:start -->\n\n${labelled ? '**Suggested change**\n\n' : ''}\`\`\`${info}\n${lines.join('\n')}\n\`\`\`\n\n<!-- propr-suggested-fix:end -->`

// The conversation of a pull request of the pull request list: general comments with an answer, the summary comment of
// ProPR, a review of Bob with a line comment, two findings of ProPR with their badge line and a suggested fix, a comment
// with an uploaded image under an address without a host, and an approval. Azure DevOps and GitLab add activity entries.
function threadsOf(entry: ViewEntry, client: ViewClient) {
  if (entry === handbookEntry) return withWrittenComments(copyKey(entry, client), handbookThreads())
  const author = entry.author ?? { login: 'alice', displayName: 'Alice Example' }
  const jobId = newestJobOf(entry, client)?.jobId ?? null
  const upload = entry.provider === 'gitLab' ? '/uploads/5f2a9c/checkout-total.png' : '/attachments/0f3c9a1e-77b2-4c55-9d1e-6a2b1c3d4e5f'
  const threads: MockThread[] = [
    {
      threadId: 'comment-9001', kind: 'general', filePath: null, line: null, status: null, updatedAt: conversationAt(170), reviewState: null,
      comments: [
        comment('9001', 'bob', 'Bob Example', conversationAt(180), 'Does this also apply to items that are already reduced? The ticket does not say.'),
        comment('9002', author.login, author.displayName, conversationAt(170), '> Does this also apply to items that are already reduced?\n\nYes, for now. I will ask product before we release it.'),
      ],
    },
    {
      threadId: 'comment-9007', kind: 'general', filePath: null, line: null, status: null, updatedAt: conversationAt(150), reviewState: null,
      comments: [
        comment('9007', 'propr-bot', 'Meister ProPR', conversationAt(150),
          '## Review summary\n\nProPR reviewed 4 files and posted 2 findings.\n\n| File | Findings |\n| --- | --- |\n| src/cart.ts | 1 |\n| src/discounts.ts | 1 |',
          { isAiAuthored: true, originatingJobId: jobId }),
      ],
    },
    {
      threadId: 'review-9008', kind: 'reviewSummary', filePath: null, line: null, status: null, updatedAt: conversationAt(140), reviewState: 'COMMENTED',
      comments: [comment('9008', 'bob', 'Bob Example', conversationAt(140), 'Two notes on the discount handling.')],
    },
    {
      threadId: 'file:src/discounts.ts:13:9009', kind: 'file', filePath: 'src/discounts.ts', line: 13, status: 'Active', updatedAt: conversationAt(139), reviewState: null,
      comments: [comment('9009', 'bob', 'Bob Example', conversationAt(139), 'Should a percentage code round down to the cent?')],
    },
    {
      threadId: 'file:src/cart.ts:40:9003', kind: 'file', filePath: 'src/cart.ts', line: 40, status: 'Active', updatedAt: conversationAt(90), reviewState: null,
      comments: [
        comment('9003', 'propr-bot', 'Meister ProPR', conversationAt(120),
          `${shield('Severity', 'Warning', '64748b')} ${shield('Risk', 'Medium', 'ca8a04')} ${shield('Impact', 'Moderate', '64748b')}\nAn unknown code removes a discount that was applied before.${suggestedFix('suggestion', ['  if (discount === 0 && cart.appliedDiscount) return subtotal - cart.appliedDiscount', '  return subtotal - discount'])}`,
          { isAiAuthored: true, originatingJobId: jobId }),
        comment('9004', author.login, author.displayName, conversationAt(90), 'Intended: the last code entered wins.'),
      ],
    },
    {
      threadId: 'file:src/discounts.ts:22:9010', kind: 'file', filePath: 'src/discounts.ts', line: 22, status: 'Fixed', updatedAt: conversationAt(80), reviewState: null,
      comments: [
        comment('9010', 'propr-bot', 'Meister ProPR', conversationAt(110),
          `${shield('Severity', 'Error', '64748b')} ${shield('Risk', 'High', 'ea580c')}\nA code with a negative percentage raises the total.${suggestedFix('typescript', ['  return Math.round(subtotal * Math.max(0, code.percent)) / 100'], true)}`,
          { isAiAuthored: true, originatingJobId: jobId }),
        comment('9011', author.login, author.displayName, conversationAt(80), 'Fixed in the last push: the percentage is checked now.'),
      ],
    },
    {
      threadId: 'comment-9012', kind: 'general', filePath: null, line: null, status: null, updatedAt: conversationAt(75), reviewState: null,
      comments: [comment('9012', 'bob', 'Bob Example', conversationAt(75), `The checkout page after the change:\n\n![Checkout total](${upload})`)],
    },
    {
      threadId: 'review-9005', kind: 'reviewSummary', filePath: null, line: null, status: null, updatedAt: conversationAt(60), reviewState: 'APPROVED',
      comments: [comment('9005', 'bob', 'Bob Example', conversationAt(60), '')],
    },
  ]
  if (entry.provider === 'azureDevOps') {
    threads.push({
      threadId: '9006', kind: 'activity', filePath: null, line: null, status: null, updatedAt: conversationAt(30), reviewState: null,
      comments: [
        comment('9013', 'carol', 'Carol Example', conversationAt(100), 'Carol Example voted -5', { isSystem: true }),
        comment('9006', 'bob', 'Bob Example', conversationAt(30), 'Bob Example voted 10', { isSystem: true }),
      ],
    })
  }
  if (entry.provider === 'gitLab') {
    threads.push({
      threadId: 'system-notes', kind: 'activity', filePath: null, line: null, status: null, updatedAt: conversationAt(30), reviewState: null,
      comments: [
        comment('9014', author.login, author.displayName, conversationAt(85), 'added 1 commit', { isSystem: true }),
        comment('9015', 'bob', 'Bob Example', conversationAt(30), 'approved this merge request', { isSystem: true }),
      ],
    })
  }
  if (entry.source === 'index') threads.push(...voteThreadsOf(entry.provider, keyOfEntry(entry)))
  return withWrittenComments(copyKey(entry, client), threads)
}

// The conversation of acme/handbook #9: suggested changes as GitHub writes them, on a range of lines and several in one
// comment, a fence named suggestion that is not closed, and a finding of ProPR with its fix on a line of a Markdown file.
function handbookThreads(): MockThread[] {
  const file = (id: string, filePath: string, line: number, startLine: number | null, comments: MockThread['comments']): MockThread => ({
    threadId: `file:${filePath}:${line}:${id}`, kind: 'file', filePath, line, startLine, status: 'Active',
    updatedAt: comments.at(-1)!.publishedAt, reviewState: null, comments,
  })
  return [
    {
      threadId: 'comment-9101', kind: 'general', filePath: null, line: null, status: null, updatedAt: conversationAt(200), reviewState: null,
      comments: [comment('9101', 'alice', 'Alice Example', conversationAt(200), 'The release now takes three days. The handbook and the script follow.')],
    },
    file('9102', 'scripts/publish.ts', 12, 11, [
      comment('9102', 'bob', 'Bob Example', conversationAt(180),
        'Read the notes and upload them in one step, so a failed read leaves no tag without notes.\n\n```suggestion\n  await upload(await readNotes(version))\n```'),
    ]),
    file('9103', 'scripts/publish.ts', 13, null, [
      comment('9103', 'carol', 'Carol Review', conversationAt(170),
        'Either keep the old message:\n\n```suggestion\n  console.log(\'published\', tag)\n```\n\nor name the version:\n\n```suggestion\n  console.log(`Published ${version}`)\n```'),
    ]),
    file('9104', 'scripts/publish.ts', 10, null, [
      comment('9104', 'bob', 'Bob Example', conversationAt(160),
        'Does `--follow-tags` also push the tags of earlier releases? Before, the line read:\n\n```suggestion\n  await run(\'git\', [\'push\', \'origin\', tag])'),
    ]),
    file('9105', 'docs/releasing.md', 12, null, [
      comment('9105', 'propr-bot', 'Meister ProPR', conversationAt(150),
        `${shield('Severity', 'Suggestion', '64748b')} ${shield('Risk', 'Low', '16a34a')}\nThe list names no owner for the notes, although the table below assigns them to the writer.${suggestedFix('suggestion', ['4. The writer publishes the notes.'])}`,
        { isAiAuthored: true }),
    ]),
  ]
}

// The findings that Code Insights recorded for the two comments of ProPR on acme/shop #42 in Acme Corp.
function findingsOf(entry: ViewEntry, client: ViewClient) {
  if (entry === handbookEntry) return []
  const jobId = newestJobOf(entry, client)?.jobId ?? null
  const assessment = (impact: string, likelihood: string, severity: string) => ({
    impact, likelihood, severity, confidence: 'high', confidenceReason: 'The code path is visible in the change.',
    impactReason: 'The total of the order is wrong.', likelihoodReason: 'Every order with a discount code reaches the code.',
    source: 'review-generation', rubricVersion: 'finding-risk-v1',
  })
  return [
    {
      id: 'finding-cart-40', clientId: client.clientId, repositoryId: client.repositoryId, pullRequestId: entry.number, jobId,
      filePath: 'src/cart.ts', lineNumber: 40, severity: 'Warning', riskAssessment: assessment('moderate', 'possible', 'medium'),
      message: 'An unknown code removes a discount that was applied before.', coreTags: ['logic-error'], disposition: 'pending',
      providerThreadId: 'file:src/cart.ts:40:9003', observedAt: conversationAt(120),
    },
    {
      id: 'finding-discounts-22', clientId: client.clientId, repositoryId: client.repositoryId, pullRequestId: entry.number, jobId,
      filePath: 'src/discounts.ts', lineNumber: 22, severity: 'Error', riskAssessment: assessment('high', 'likely', 'high'),
      message: 'A code with a negative percentage raises the total.', coreTags: ['data-validation'], disposition: 'addressed',
      providerThreadId: 'file:src/discounts.ts:22:9010', observedAt: conversationAt(110),
    },
  ]
}

// ProPR retained the threads of backend-service #42 in Acme Corp, so the view of it falls back to them. The time of the
// answer is the newest activity among the threads, as the server answers it.
function retainedThreadsOf(entry: ViewEntry, client: ViewClient) {
  if (entry !== reviewHistoryEntry || client.clientId !== '1') return null
  const threads = retainedArchiveThreads.map((thread) => ({
    threadId: thread.threadId,
    kind: thread.filePath ? 'file' : 'general',
    filePath: thread.filePath,
    line: thread.line,
    status: thread.status,
    updatedAt: thread.updatedAt,
    reviewState: null,
    comments: thread.comments.map((retained) =>
      comment(retained.commentId, retained.authorIdentity, retained.authorIdentity, retained.publishedAt, retained.body, {
        isAiAuthored: retained.isAiAuthored,
        originatingJobId: 'originatingJobId' in retained ? retained.originatingJobId : null,
      })),
  }))
  return { readAt: threads.map((thread) => thread.updatedAt).sort().at(-1) ?? null, threads }
}

// The state reads the overview and the conversation, each live or from its copy. A pull request that the client does
// not cover has no live state, so the state is unavailable.
function stateOf(entry: ViewEntry, client: ViewClient, forced = false) {
  if (entry.source !== 'index') {
    return {
      source: 'unavailable' as const,
      liveFailure: 'notCovered' as const,
      stamp: `unavailable:notCovered|${entry.title}|${entry.buildStatus}|${JSON.stringify(reviewActionsOf(entry, client))}`,
      headSha: null,
      baseSha: null,
      iteration: null,
      threadCount: null,
      commentCount: null,
      newestActivityAt: null,
      overviewReadAt: null,
      threadsReadAt: null,
    }
  }
  const overview = readOf(entry, client, 'overview', forced)
  const conversation = readOf(entry, client, 'threads', forced)
  const threads = threadsOf(entry, client)
  const commentCount = threads.reduce((sum, thread) => sum + thread.comments.length, 0)
  const newest = threads.map((thread) => thread.updatedAt).sort().at(-1) ?? null
  return {
    source: overview.source === 'copy' && conversation.source === 'copy' ? 'copy' as const : 'live' as const,
    liveFailure: null,
    stamp: `${entry.headSha ?? ''}:${baseShaOf(entry) ?? ''}:|${currentStateOf(entry).title}|${currentStateOf(entry).state}|${entry.buildStatus}|${JSON.stringify(reviewActionsOf(entry, client))}|${threads.length}:${commentCount}:${writtenStamp(copyKey(entry, client))}`,
    headSha: entry.headSha,
    baseSha: baseShaOf(entry),
    iteration: null,
    threadCount: threads.length,
    commentCount,
    newestActivityAt: newest,
    overviewReadAt: overview.readAt,
    threadsReadAt: conversation.readAt,
  }
}

// The changes of the PR view. A pull request of the pull request list changes five files: one modified, one added,
// one deleted, one renamed and one binary image. backend-service #42 is the large pull request of the review workspace:
// it changes 451 files, each with a diff of 400 lines, and its revision key is rev-2. Acme Corp does not cover it, but
// the mock answers its changes live, so the Changes tab can be tried with a large file list; its conversation stays
// retained. The other pull requests of the review history have no live changes. A file list and a diff are read live
// once per revision and then come from the copy.
//
// POST {base}/__mock/pull-requests/view/push?provider=…&host=…&repository=…&number=… simulates a push: the pull request
// gets a new head commit and therefore a new revision, and a diff request of the earlier revision receives 409. The
// push changes src/cart.ts again, or src/auth/middleware.ts of the large pull request, so the changes since the last
// review list that file.
//
// Commits are full hashes of 40 characters, as the API returns them, and compareTo follows the rules of the API: a value
// that is no full commit hash answers 400, and so does a commit that is no head of a completed review of the client. The
// revision key of the large pull request stays rev-2, the key of its retained files in the review workspace.
type ChangeType = 'Added' | 'Modified' | 'Deleted' | 'Renamed'

interface MockChange {
  filePath: string
  originalPath: string | null
  changeType: ChangeType
  /** The diff with file headers, or null for a binary file. */
  diff: string | null
}

const LARGE_FILE = 'src/auth/middleware.ts'
const LARGE_HEAD = '5e2c9a1fd96bd6c5bb1292c6a29a3e70d9c8657f'
const LARGE_BASE = 'b45e0010fbe8912d3c5417e8e238a9afa129c064'
// The values that each file of the large pull request changes. A push changes value1 of src/auth/middleware.ts as well.
const LARGE_CHANGES = [12, 120, 240, 360]

// The diff of a file of the large pull request: one hunk of 400 lines, in which the changed values replace lines of the
// base, so the diff has real additions and deletions.
function largeDiff(filePath: string, pushed: boolean) {
  const changed = new Set(pushed && filePath === LARGE_FILE ? [1, ...LARGE_CHANGES] : LARGE_CHANGES)
  const body = [` export const source = '${filePath}'`]
  for (let value = 1; body.length < 400; value += 1) {
    if (changed.has(value)) body.push(`-export const value${value} = ${value}`, `+export const value${value} = ${value * 10}`)
    else body.push(` export const value${value} = ${value}`)
  }
  const oldLines = body.filter((line) => !line.startsWith('+')).length
  const newLines = body.filter((line) => !line.startsWith('-')).length
  return [`--- a/${filePath}`, `+++ b/${filePath}`, `@@ -1,${oldLines} +1,${newLines} @@`, ...body].join('\n')
}

const BINARY_MESSAGE = 'Binary files do not have a renderable diff.'
const pushes = new Map<string, number>()
const originalHeads = new Map<string, string | null>()
const changeReads = new Map<string, number>()
const pushTimes = new Map<string, string[]>()
const keyOfEntry = (entry: ViewEntry) => entryKey(entry.provider, entry.hostBaseUrl, entry.repositoryId, entry.number)
const pushesOf = (entry: ViewEntry) => pushes.get(keyOfEntry(entry)) ?? 0
const hasLiveChanges = (entry: ViewEntry) => entry.source === 'index' || entry === reviewHistoryEntry

function revisionOf(entry: ViewEntry) {
  if (entry === reviewHistoryEntry) {
    const iteration = 2 + pushesOf(entry)
    return { key: `rev-${iteration}`, headSha: pushedHead(LARGE_HEAD, pushesOf(entry)), baseSha: LARGE_BASE, iteration }
  }
  return { key: `${entry.headSha ?? ''}:${baseShaOf(entry) ?? ''}:`, headSha: entry.headSha, baseSha: baseShaOf(entry), iteration: null }
}

// The head commits of the completed reviews of the pull request in the client, newest first.
function reviewedHeadsOf(entry: ViewEntry, client: ViewClient): string[] {
  const heads = entry.jobs
    .filter((job) => job.clientId === client.clientId && job.status === 'completed' && job.headSha)
    .sort((left, right) => right.submittedAt.localeCompare(left.submittedAt))
    .map((job) => job.headSha!.toLowerCase())
  return [...new Set(heads)]
}

function cartDiff(pushed: boolean) {
  return ['--- a/src/cart.ts', '+++ b/src/cart.ts', `@@ -38,3 +38,${pushed ? 5 : 4} @@ export function total(cart: Cart): number {`,
    '   const subtotal = sum(cart.items)', '-  return subtotal', '+  const discount = applyDiscount(cart, subtotal)', '+  return subtotal - discount',
    ...(pushed ? ['+  // The discount is rounded to cents.'] : []), ' }'].join('\n')
}

const DISCOUNTS = ['export interface DiscountCode {', '  code: string', '  percent: number', '  expiresAt: string | null', '}', '',
  'const codes = new Map<string, DiscountCode>()', '', 'export function register(code: DiscountCode): void {', '  codes.set(code.code.toUpperCase(), code)',
  '}', '', 'export function find(code: string): DiscountCode | null {', '  return codes.get(code.toUpperCase()) ?? null', '}', '',
  'export function applyDiscount(cart: Cart, subtotal: number): number {', '  const code = cart.discountCode ? find(cart.discountCode) : null',
  '  if (!code) return 0', '  const expired = code.expiresAt !== null && Date.parse(code.expiresAt) < Date.now()', '  if (expired) return 0',
  '  return Math.round(subtotal * code.percent) / 100', '}', '',
  // A block comment and a template string over two lines each show the highlighting of a construct over several lines.
  '/* A code applies to the subtotal before taxes', '   and expires at the end of its day. */', 'export function describe(code: DiscountCode): string {',
  '  return `${code.code}: ${code.percent} % off', 'until ${code.expiresAt ?? \'further notice\'}`', '}']

// The changes of acme/handbook #9: a Markdown file with two changed parts, which change words in a paragraph, a list,
// a code block and a table, add and remove paragraphs and keep a relative image; a Markdown file whose two parts change
// a long code block near its start and near its end; an added Markdown file with a table of contents; an added
// changelog; and a script. A push adds a fifth step to the list of docs/releasing.md.
function releasingDiff(pushed: boolean) {
  return ['--- a/docs/releasing.md', '+++ b/docs/releasing.md', `@@ -1,11 +1,${pushed ? 15 : 14} @@`,
    ' # Releasing the handbook', ' ', '-Each release starts on a Monday and takes two days.', '+Each release starts on a Tuesday and takes three days.', ' ',
    '+The release manager announces the date in the team channel one week ahead.', '+', ' ## Steps', ' ', ' 1. Freeze the `main` branch.',
    '-2. Run the checks.', '+2. Run the checks and the link test.', ' 3. Tag the release.', '+4. Publish the notes.',
    ...(pushed ? ['+5. Close the milestone.'] : []), ' ',
    ' See [the checklist](checklist.md) before you start.',
    `@@ -30,14 +${pushed ? 34 : 33},13 @@ See [the checklist](checklist.md) before you start.`,
    ' ## Build command', ' ', ' ```sh', '-npm run build -- --mode production', '+npm run build -- --mode release', ' ```', ' ',
    ' | Step | Owner | Duration |', ' | --- | --- | --- |', ' | Freeze | Release manager | 1 hour |', '-| Checks | CI | 20 minutes |',
    '+| Checks | CI | 35 minutes |', '+| Notes | Writer | 2 hours |', ' ', '-The old upload script is no longer used.', '-',
    ' ![Release flow](images/release-flow.png)'].join('\n')
}

// The change of the push alone, which a comparison with the head before the push shows.
const RELEASING_PUSH_DIFF = ['--- a/docs/releasing.md', '+++ b/docs/releasing.md', '@@ -11,3 +11,4 @@',
  ' 3. Tag the release.', ' 4. Publish the notes.', '+5. Close the milestone.', ' '].join('\n')

// Both parts start and end inside the code block of the commands. The fences have no info string, so the lines around
// each fence decide whether it opens or closes the block.
const SETUP_DIFF = ['--- a/docs/setup.md', '+++ b/docs/setup.md', '@@ -9,7 +9,7 @@',
  ' ## Install the tools', ' ', ' ```', '-npm install --global handbook-cli', '+npm install --global @acme/handbook-cli',
  ' handbook init', ' handbook check', ' handbook build',
  '@@ -25,7 +25,7 @@',
  ' handbook archive', ' handbook sitemap', ' handbook serve --port 4000', '-handbook publish', '+handbook publish --dry-run',
  ' handbook status', ' ```', ' '].join('\n')

const CONTRIBUTING = ['# Contributing to the handbook', '', '## Contents', '', '- [Writing a page](#writing-a-page)', '- [Review](#review)',
  '- [Publishing](#publishing)', '', '## Writing a page', '',
  'Each page covers one task. Start with the goal of the task in one sentence, then list the steps in their order.', '',
  'Name the commands as they are typed, in a code block, and name the result that the reader sees after each step.', '',
  'Keep a page below two screens. A longer task is split into pages that link to each other.', '',
  'A page names the version of the tools that its steps were tested with, so a reader with another version knows why a step differs.', '',
  'Screenshots show the state after a step. Each screenshot has a caption that names the step.', '',
  'A page starts from a fresh checkout:', '', '```sh', 'git clone https://github.com/acme/handbook.git', 'cd handbook', 'handbook init', '```', '',
  'Terms that the glossary defines link to their entry on first use.', '',
  '## Review', '',
  'A second writer reads each change before it is merged. The reviewer follows the steps on a fresh machine and notes every step that fails.', '',
  'The author answers each note in the pull request and changes the page until the steps work.', '',
  'A change of a command is tested on every operating system that the page names.', '',
  'The reviewer approves the pull request once every note is answered.', '',
  'A change that touches several pages names the pages in its description, so the reviewer reads them in one pass.', '',
  '## Publishing', '',
  'The release manager publishes the handbook as described in [Releasing the handbook](releasing.md).']

const CONTRIBUTING_DIFF = ['--- /dev/null', '+++ b/docs/contributing.md', `@@ -0,0 +1,${CONTRIBUTING.length} @@`,
  ...CONTRIBUTING.map((line) => `+${line}`)].join('\n')

const CHANGELOG_DIFF = ['--- /dev/null', '+++ b/CHANGELOG.md', '@@ -0,0 +1,5 @@', '+# Changelog', '+', '+## 2.4.0', '+',
  '+- A release takes **three** days.'].join('\n')

const PUBLISH_DIFF = ['--- a/scripts/publish.ts', '+++ b/scripts/publish.ts', '@@ -8,5 +8,7 @@ export async function publish(version: string): Promise<void> {',
  '   const tag = `v${version}`', '   await run(\'git\', [\'tag\', tag])', '-  await run(\'git\', [\'push\', \'origin\', tag])',
  '-  console.log(\'published\', tag)', '+  await run(\'git\', [\'push\', \'--follow-tags\', \'origin\', tag])',
  '+  const notes = await readNotes(version)', '+  await upload(notes)', '+  console.log(`Published ${tag}`)', ' }'].join('\n')

function changesOf(entry: ViewEntry, pushed = pushesOf(entry) > 0): MockChange[] {
  if (entry === handbookEntry) {
    return [
      { filePath: 'docs/releasing.md', originalPath: null, changeType: 'Modified', diff: releasingDiff(pushed) },
      { filePath: 'docs/setup.md', originalPath: null, changeType: 'Modified', diff: SETUP_DIFF },
      { filePath: 'docs/contributing.md', originalPath: null, changeType: 'Added', diff: CONTRIBUTING_DIFF },
      { filePath: 'CHANGELOG.md', originalPath: null, changeType: 'Added', diff: CHANGELOG_DIFF },
      { filePath: 'scripts/publish.ts', originalPath: null, changeType: 'Modified', diff: PUBLISH_DIFF },
    ]
  }
  if (entry === reviewHistoryEntry) {
    const paths = [LARGE_FILE, ...Array.from({ length: 450 }, (_, index) =>
      `${index < 300 ? 'src/auth/' : 'src/billing/'}file-${String(index).padStart(3, '0')}.ts`)]
    return paths.map((filePath) => ({ filePath, originalPath: null, changeType: 'Modified' as const, diff: largeDiff(filePath, pushed) }))
  }
  return [
    { filePath: 'src/cart.ts', originalPath: null, changeType: 'Modified', diff: cartDiff(pushed) },
    {
      filePath: 'src/discounts.ts', originalPath: null, changeType: 'Added',
      diff: ['--- a/src/discounts.ts', '+++ b/src/discounts.ts', `@@ -0,0 +1,${DISCOUNTS.length} @@`, ...DISCOUNTS.map((line) => `+${line}`)].join('\n'),
    },
    {
      filePath: 'src/legacy-coupons.ts', originalPath: null, changeType: 'Deleted',
      diff: ['--- a/src/legacy-coupons.ts', '+++ b/src/legacy-coupons.ts', '@@ -1,3 +0,0 @@', '-export function legacyCoupon(code: string): number {',
        '-  return code === \'WELCOME\' ? 10 : 0', '-}'].join('\n'),
    },
    {
      filePath: 'src/pricing.ts', originalPath: 'src/prices.ts', changeType: 'Renamed',
      diff: ['--- a/src/prices.ts', '+++ b/src/pricing.ts', '@@ -1,3 +1,3 @@', ' export function price(cents: number): string {',
        '-  return (cents / 100).toFixed(2)', '+  return new Intl.NumberFormat(\'en\', { style: \'currency\', currency: \'EUR\' }).format(cents / 100)', ' }'].join('\n'),
    },
    { filePath: 'assets/discount-badge.png', originalPath: null, changeType: 'Added', diff: null },
  ]
}

// The files that changed since the given head. The newest review covered the original head, and every push changes the
// first file, so since the original head or an earlier push only that file changed, and since the current head nothing.
// An older review compares with every change.
function changesSince(entry: ViewEntry, compareTo: string): MockChange[] {
  const index = headsOf(entry).indexOf(compareTo)
  const changes = changesOf(entry)
  if (index < 0) return changes
  if (index === 0) return []
  return entry === handbookEntry ? [{ ...changes[0]!, diff: RELEASING_PUSH_DIFF }] : changes.slice(0, 1)
}

// The head commits of the pull request, newest first: one per push and the original head.
function headsOf(entry: ViewEntry): string[] {
  const key = keyOfEntry(entry)
  const original = entry === reviewHistoryEntry ? LARGE_HEAD : (originalHeads.has(key) ? originalHeads.get(key) : entry.headSha)
  if (!original) return []
  return Array.from({ length: pushesOf(entry) + 1 }, (_, index) => pushedHead(original, pushesOf(entry) - index).toLowerCase())
}

// compareTo takes the head commit of a completed review or of a revision of the pull request.
function knownComparison(entry: ViewEntry, client: ViewClient, compareTo: string): boolean {
  return reviewedHeadsOf(entry, client).includes(compareTo) || headsOf(entry).includes(compareTo)
}

// The revisions of the pull request, newest first: an Azure DevOps iteration or a commit per push, and the original head.
function revisionsOf(entry: ViewEntry) {
  const heads = headsOf(entry)
  const times = pushTimes.get(keyOfEntry(entry)) ?? []
  const pushedFile = changesOf(entry)[0]?.filePath
  return heads.map((headSha, index) => {
    const count = heads.length - 1 - index
    return {
      headSha,
      iteration: entry === reviewHistoryEntry ? 2 + count : null,
      title: count === 0 ? entry.title : `Update ${pushedFile}`,
      author: entry.author?.displayName ?? null,
      createdAt: count === 0 ? entry.createdAt : times[count - 1] ?? null,
    }
  })
}

// The commits of a pull request and the changes of each commit against its first parent. The last commit before any push
// is the original head; every push adds a commit that changes the first file. GitHub lists the commits oldest first, the
// other providers newest first. Azure DevOps and GitLab list no parents with the commits, so their list has none, and the
// file list of a commit names the first parent. The pull request of the review history has more commits than the list of
// 250 holds, and GitLab on gitlab.com limits the rate of the commit read, so the tab shows its notice.
interface MockCommit {
  sha: string
  parents: string[]
  message: string
  messageTruncated: boolean
  authorName: string
  authoredAt: string | null
  changes: MockChange[]
}

const COMMIT_LIMIT = 250
const README_DIFF = ['--- a/README.md', '+++ b/README.md', '@@ -1,3 +1,3 @@', ' # Shop', '-Run `npm start` to start the shop.',
  '+Run `npm run dev` to start the shop.', ' '].join('\n')
// A multiplicative hash of the index gives every commit its own first characters, so the short hashes differ.
const commitShaOf = (original: string, index: number) => `${((index * 2654435761) >>> 0).toString(16).padStart(8, '0')}${original.slice(8)}`
const throttledCommits = (entry: ViewEntry) => entry.provider === 'gitLab' && hostKey(entry.hostBaseUrl) === 'https://gitlab.com'
const listsParents = (entry: ViewEntry) => entry.provider === 'github' || entry.provider === 'forgejo'

// The commits before the first push, oldest first. The last one carries the original head. Their changes come from the
// changes before any push, so a push leaves the diff of an existing commit unchanged.
function originalCommitsOf(entry: ViewEntry, original: string): Array<Omit<MockCommit, 'sha' | 'parents' | 'authoredAt'> & { extraParent?: string }> {
  const author = entry.author?.displayName ?? 'Alice Example'
  const changes = changesOf(entry, false)
  const change = (path: string) => changes.find((candidate) => candidate.filePath === path)!
  if (entry === handbookEntry) {
    return [
      { message: 'Describe the release process\n\nThe page lists the steps from the freeze to the release notes.', messageTruncated: false, authorName: author,
        changes: [change('docs/releasing.md'), change('docs/contributing.md')] },
      { message: 'Add a changelog', messageTruncated: false, authorName: author, changes: [change('CHANGELOG.md')] },
      { message: 'Fix the setup steps', messageTruncated: false, authorName: author, changes: [change('docs/setup.md')] },
      { message: 'Publish the release notes with the script', messageTruncated: false, authorName: author, changes: [change('scripts/publish.ts')] },
    ]
  }
  if (entry === reviewHistoryEntry) {
    return Array.from({ length: 300 }, (_, index) => {
      const filePath = changes[index % changes.length]!.filePath
      const name = filePath.split('/').pop()
      return index === 299
        ? { message: `Check the token of every request in the authentication middleware before the handler of the route runs and log the refused requests with their trace identifier`,
          messageTruncated: true, authorName: author, changes: [change(LARGE_FILE)] }
        : { message: `Move the checks of ${name} into the middleware`, messageTruncated: false, authorName: index % 3 === 0 ? 'Bob Builder' : author, changes: [change(filePath)] }
    })
  }
  return [
    { message: 'Add discount codes\n\nEach code has a percentage and an optional expiry date.\nCodes are compared without regard to case.', messageTruncated: false,
      authorName: author, changes: [change('src/discounts.ts'), change('assets/discount-badge.png')] },
    { message: 'Apply the discount to the cart total', messageTruncated: false, authorName: author, changes: [{ ...change('src/cart.ts'), diff: cartDiff(false) }] },
    { message: 'Rename prices.ts to pricing.ts and remove the legacy coupons', messageTruncated: false, authorName: 'Bob Builder',
      changes: [change('src/pricing.ts'), change('src/legacy-coupons.ts')] },
    { message: `Merge branch '${entry.targetBranch ?? 'main'}' into ${entry.sourceBranch ?? 'feature'}`, messageTruncated: false, authorName: author,
      changes: [{ filePath: 'README.md', originalPath: null, changeType: 'Modified', diff: README_DIFF }], extraParent: `${original.slice(0, 32)}a1a10001` },
  ]
}

// The change of a push alone, against the head before the push. A push changes the first file of the pull request.
function pushChangeOf(entry: ViewEntry): MockChange {
  if (entry === handbookEntry) return { filePath: 'docs/releasing.md', originalPath: null, changeType: 'Modified', diff: RELEASING_PUSH_DIFF }
  if (entry === reviewHistoryEntry) {
    return {
      filePath: LARGE_FILE, originalPath: null, changeType: 'Modified',
      diff: [`--- a/${LARGE_FILE}`, `+++ b/${LARGE_FILE}`, '@@ -1,2 +1,2 @@', ` export const source = '${LARGE_FILE}'`, '-export const value1 = 1',
        '+export const value1 = 10'].join('\n'),
    }
  }
  return {
    filePath: 'src/cart.ts', originalPath: null, changeType: 'Modified',
    diff: ['--- a/src/cart.ts', '+++ b/src/cart.ts', '@@ -39,3 +39,4 @@ export function total(cart: Cart): number {', '   const discount = applyDiscount(cart, subtotal)',
      '   return subtotal - discount', '+  // The discount is rounded to cents.', ' }'].join('\n'),
  }
}

// A fixed time for a pull request without a creation date, so every read lists the same dates.
const COMMITS_WITHOUT_CREATION = Date.parse('2026-12-01T08:00:00Z')

// The commits of the pull request, oldest first.
function commitHistoryOf(entry: ViewEntry): MockCommit[] {
  const heads = headsOf(entry)
  const original = heads[heads.length - 1]
  if (!original) return []
  const base = `${original.slice(0, 32)}ba5e0000`
  const created = entry.createdAt ? new Date(entry.createdAt).getTime() : COMMITS_WITHOUT_CREATION
  const originals = originalCommitsOf(entry, original)
  const history: MockCommit[] = []
  originals.forEach((commit, index) => {
    const sha = index === originals.length - 1 ? original : commitShaOf(original, index + 1)
    const parent = history[index - 1]?.sha ?? base
    history.push({
      sha,
      parents: commit.extraParent ? [parent, commit.extraParent] : [parent],
      message: commit.message,
      messageTruncated: commit.messageTruncated,
      authorName: commit.authorName,
      authoredAt: new Date(created - (originals.length - 1 - index) * 20 * 60_000).toISOString(),
      changes: commit.changes,
    })
  })
  const times = pushTimes.get(keyOfEntry(entry)) ?? []
  const pushed = pushChangeOf(entry)
  for (let count = 1; count <= pushesOf(entry); count++) {
    history.push({
      sha: pushedHead(original, count).toLowerCase(),
      parents: [history[history.length - 1]!.sha],
      message: `Update ${pushed.filePath}`,
      messageTruncated: false,
      authorName: entry.author?.displayName ?? 'Alice Example',
      authoredAt: times[count - 1] ?? null,
      changes: [pushed],
    })
  }
  return history
}

// The commits in the order of the provider, at most 250 of them.
function listedCommitsOf(entry: ViewEntry) {
  const history = commitHistoryOf(entry)
  const ordered = entry.provider === 'github' ? history : [...history].reverse()
  return { commits: ordered.slice(0, COMMIT_LIMIT), truncated: ordered.length > COMMIT_LIMIT }
}

function commitsOf(entry: ViewEntry, client: ViewClient) {
  if (!hasLiveChanges(entry) || throttledCommits(entry)) {
    return {
      source: 'unavailable', readAt: null, liveFailure: hasLiveChanges(entry) ? 'throttled' : 'notCovered', liveFailureMessage: null,
      revision: null, commits: [], truncated: false, limit: COMMIT_LIMIT,
    }
  }
  const revision = revisionOf(entry)
  const read = changeReadOf(`${copyKey(entry, client)}|commits|${revision.key}`)
  const listed = listedCommitsOf(entry)
  return {
    source: read.source,
    readAt: read.readAt,
    liveFailure: null,
    liveFailureMessage: null,
    revision,
    commits: listed.commits.map((commit) => ({
      sha: commit.sha,
      parents: listsParents(entry) ? commit.parents : [],
      subject: commit.message.split('\n')[0] || null,
      message: commit.message,
      messageTruncated: commit.messageTruncated,
      authorName: commit.authorName,
      authoredAt: commit.authoredAt,
    })),
    truncated: listed.truncated,
    limit: COMMIT_LIMIT,
  }
}

// commit as the API reads it: null when absent or blank, the value in lower case when it is a full commit hash, and
// undefined when it is malformed.
function commitParameterOf(request: Request): string | null | undefined {
  const value = new URL(request.url).searchParams.get('commit')?.trim().toLowerCase()
  if (!value) return null
  return /^([0-9a-f]{40}|[0-9a-f]{64})$/.test(value) ? value : undefined
}

const malformedCommit = () => HttpResponse.json({ error: 'commit must be a full commit hash of 40 or 64 hexadecimal characters.' }, { status: 400 })
const commitWithComparison = () => HttpResponse.json({ error: 'commit and compareTo cannot be combined. A commit is compared with its first parent.' }, { status: 400 })
const unknownCommit = () => HttpResponse.json(
  { error: 'commit is not in the commit list of this pull request. Use a sha of the commits of the pull request.' },
  { status: 400 },
)

// The commit of the commit list with the given hash; the list holds at most 250 commits, so a later commit is refused.
function listedCommitOf(entry: ViewEntry, sha: string): MockCommit | null {
  if (throttledCommits(entry)) return null
  return listedCommitsOf(entry).commits.find((commit) => commit.sha === sha) ?? null
}

function commitFilesOf(entry: ViewEntry, client: ViewClient, commit: MockCommit, lastReviewedHeadSha: string | null) {
  const revision = revisionOf(entry)
  const read = changeReadOf(`${copyKey(entry, client)}|commit-files|${revision.key}|${commit.sha}`)
  return {
    source: read.source,
    readAt: read.readAt,
    liveFailure: null,
    liveFailureMessage: null,
    revision,
    compareTo: null,
    lastReviewedHeadSha,
    files: commit.changes.map((change) => ({
      filePath: change.filePath,
      originalPath: change.originalPath,
      changeType: change.changeType,
      revisionKey: revision.key,
      ...lineCountsOf(entry, change),
    })),
    commit: commit.sha,
    commitParent: commit.parents[0] ?? null,
  }
}

// The reviewed marks of the mock user, per pull request and client. They stay in the local storage of the browser, so a
// reload keeps them; the pushes do not survive a reload, so marks at a pushed head count as outdated after one.
interface StoredMark { headSha: string; markedAt: string }
const MARKS_STORAGE_PREFIX = 'propr.mock.reviewMarks.'
const marksInMemory = new Map<string, Record<string, StoredMark>>()

function readMarks(key: string): Record<string, StoredMark> {
  try {
    const stored = globalThis.localStorage?.getItem(MARKS_STORAGE_PREFIX + key)
    if (stored) return JSON.parse(stored) as Record<string, StoredMark>
  } catch {
    // Without the local storage the marks last until the page is left.
  }
  return marksInMemory.get(key) ?? {}
}

function writeMarks(key: string, marks: Record<string, StoredMark>) {
  marksInMemory.set(key, marks)
  try {
    globalThis.localStorage?.setItem(MARKS_STORAGE_PREFIX + key, JSON.stringify(marks))
  } catch {
    // Without the local storage the marks last until the page is left.
  }
}

// A mark at the current head is valid. A mark at an earlier head is outdated when a push since then changed its file,
// and a mark at a head that the pull request no longer has is outdated as well.
function reviewMarksOf(entry: ViewEntry, client: ViewClient) {
  const stored = readMarks(copyKey(entry, client))
  const heads = headsOf(entry)
  const pushedFile = changesOf(entry)[0]?.filePath
  const marks = Object.entries(stored)
    .sort(([left], [right]) => left.localeCompare(right))
    .map(([filePath, mark]) => {
      const index = heads.indexOf(mark.headSha)
      const valid = index === 0 || (index > 0 && filePath !== pushedFile)
      return { filePath, headSha: mark.headSha, markedAt: mark.markedAt, status: valid ? 'valid' : 'outdated' }
    })
  const earlier = Object.values(stored)
    .filter((mark) => mark.headSha !== heads[0])
    .sort((left, right) => right.markedAt.localeCompare(left.markedAt))
  return {
    revision: revisionOf(entry),
    lastMarkedHeadSha: earlier[0]?.headSha ?? null,
    liveFailure: null,
    liveFailureMessage: null,
    marks,
  }
}

// The line counts come from the diff: the lines after the first hunk header that start with a plus or a minus sign.
function countsOf(diff: string) {
  const lines = diff.split('\n')
  const hunks = lines.slice(lines.findIndex((line) => line.startsWith('@@')))
  return { additions: hunks.filter((line) => line.startsWith('+')).length, deletions: hunks.filter((line) => line.startsWith('-')).length }
}

// Azure DevOps lists no line counts, so a file of Azure DevOps has none in the file list. Its diff has them.
function lineCountsOf(entry: ViewEntry, change: MockChange) {
  if (entry.provider === 'azureDevOps') return { additions: null, deletions: null }
  return change.diff === null ? { additions: 0, deletions: 0 } : countsOf(change.diff)
}

// A file list and a diff belong to one revision, so the first read of a revision is live and every later read comes
// from the copy.
function changeReadOf(key: string) {
  const last = changeReads.get(key)
  if (last !== undefined) return { source: 'copy' as const, readAt: new Date(last).toISOString() }
  const now = Date.now()
  changeReads.set(key, now)
  return { source: 'live' as const, readAt: new Date(now).toISOString() }
}

// compareTo as the API reads it: null when absent or blank, the value in lower case when it is a full commit hash, and
// undefined when it is malformed.
function comparisonOf(request: Request): string | null | undefined {
  const value = new URL(request.url).searchParams.get('compareTo')?.trim().toLowerCase()
  if (!value) return null
  return /^([0-9a-f]{40}|[0-9a-f]{64})$/.test(value) ? value : undefined
}

const malformedComparison = () => HttpResponse.json({ error: 'compareTo must be a full commit hash of 40 or 64 hexadecimal characters.' }, { status: 400 })

const unknownComparison = () => HttpResponse.json(
  { error: 'compareTo is not the head commit of a completed ProPR review of this pull request in this client. Use lastReviewedHeadSha of the file list.' },
  { status: 400 },
)

function filesOf(entry: ViewEntry, client: ViewClient, compareTo: string | null, lastReviewedHeadSha: string | null) {
  if (!hasLiveChanges(entry)) {
    return { source: 'unavailable', readAt: null, liveFailure: 'notCovered', liveFailureMessage: null, revision: null, compareTo, lastReviewedHeadSha, files: [] }
  }
  const revision = revisionOf(entry)
  const read = changeReadOf(`${copyKey(entry, client)}|files|${revision.key}|${compareTo ?? ''}`)
  const changes = compareTo === null ? changesOf(entry) : changesSince(entry, compareTo)
  return {
    source: read.source,
    readAt: read.readAt,
    liveFailure: null,
    liveFailureMessage: null,
    revision,
    compareTo,
    lastReviewedHeadSha,
    files: changes.map((change) => ({
      filePath: change.filePath,
      originalPath: change.originalPath,
      changeType: change.changeType,
      revisionKey: revision.key,
      ...lineCountsOf(entry, change),
    })),
  }
}

function fileDiffOf(entry: ViewEntry, client: ViewClient, change: MockChange, compareTo: string | null, commit: string | null = null) {
  const revision = revisionOf(entry)
  const read = changeReadOf(`${copyKey(entry, client)}|${commit ? `commit-diff|${commit}` : 'diff'}|${revision.key}|${compareTo ?? ''}|${change.filePath}`)
  const counts = change.diff === null ? null : countsOf(change.diff)
  return {
    filePath: change.filePath,
    originalPath: change.originalPath,
    changeType: change.changeType,
    unifiedDiff: change.diff,
    isBinary: change.diff === null,
    availability: change.diff === null ? 'Binary' : 'Available',
    availabilityMessage: change.diff === null ? BINARY_MESSAGE : null,
    additions: counts?.additions ?? null,
    deletions: counts?.deletions ?? null,
    revisionKey: revision.key,
    compareTo,
    source: read.source,
    readAt: read.readAt,
    liveFailure: null,
    commit,
  }
}

// Gives the pull request a new head commit. A pull request of the pull request list keeps its new head in the overview,
// the state and the list as well, so a polling view learns about the push and a merge from the list can use the head.
function push(entry: ViewEntry) {
  const key = keyOfEntry(entry)
  if (!originalHeads.has(key)) originalHeads.set(key, entry.headSha)
  const count = pushesOf(entry) + 1
  pushes.set(key, count)
  pushTimes.set(key, [...(pushTimes.get(key) ?? []), new Date().toISOString()])
  if (entry.source === 'index') {
    entry.headSha = pushedHead(originalHeads.get(key) ?? '0'.repeat(40), count)
    setMockListHead(key, entry.headSha)
  }
  return revisionOf(entry)
}

// The head commit after the given number of pushes: the first 32 characters of the original head and the number.
function pushedHead(original: string, count: number) {
  return count === 0 ? original : `${original.slice(0, 32)}${count.toString(16).padStart(8, '0')}`
}

function findClient(request: Request, clientId: unknown) {
  const entry = findEntry(new URL(request.url))
  const client = entry?.clients.find((candidate) => candidate.clientId === clientId)
  return entry && client ? { entry, client } : null
}

// The pull request of a comment or a review in the client of the path.
function commentTargetOf(request: Request, clientId: string): CommentTarget | null {
  const found = findClient(request, clientId)
  if (!found) return null
  return {
    key: copyKey(found.entry, found.client),
    provider: found.entry.provider,
    hostBaseUrl: found.entry.hostBaseUrl,
    clientName: found.client.clientName,
    owner: found.client.providerProjectKey,
    // The large pull request of the review workspace has live changes, so its lines take comments as well.
    live: hasLiveChanges(found.entry),
    threads: () => threadsOf(found.entry, found.client),
    revision: () => revisionOf(found.entry),
    diffOf: (path: string) => (hasLiveChanges(found.entry) ? changesOf(found.entry).find((change) => change.filePath === path)?.diff ?? null : null),
  }
}

// The pull request of a vote or an action in the client of the path, with the state that an action stored.
function voteTargetOf(request: Request, clientId: string): VoteTarget | null {
  const found = findClient(request, clientId)
  if (!found) return null
  const { entry, client } = found
  return {
    provider: entry.provider,
    hostBaseUrl: entry.hostBaseUrl,
    repositoryId: entry.repositoryId,
    number: entry.number,
    clientName: client.clientName,
    owner: client.providerProjectKey,
    // A pull request of the review history is not covered by the client, so its readiness cannot be read.
    live: entry.source === 'index',
    state: currentStateOf(entry).state,
    title: currentStateOf(entry).title,
    authorLogin: entry.author?.login ?? null,
    sourceBranch: entry.sourceBranch,
    reviewers: entry.reviewers as Parameters<typeof withStoredVotes>[1],
    revision: () => revisionOf(entry),
    push: () => push(entry),
  }
}

const DEFAULT_MODEL = 'gpt-5.4-mini'

const breakdown = (inputTokens: number, outputTokens: number, model: string = DEFAULT_MODEL) => [
  { connectionCategory: 'default', modelId: model, totalInputTokens: Math.round(inputTokens * 0.7), totalOutputTokens: Math.round(outputTokens * 0.6) },
  { connectionCategory: 'lowEffort', modelId: 'gpt-5.4-nano', totalInputTokens: inputTokens - Math.round(inputTokens * 0.7), totalOutputTokens: outputTokens - Math.round(outputTokens * 0.6) },
]

// The breakdown of one job, as its row in the Reviews tab and its job page show it.
function jobBreakdownOf(job: ViewJob) {
  return job.totalInputTokens > 0 ? breakdown(job.totalInputTokens, job.totalOutputTokens, job.aiModel) : []
}

// The breakdowns of the jobs summed by connection category and model, as the server merges them, so the usage of a job
// stays under the model of that job.
function aggregateBreakdown(jobs: ViewJob[]) {
  const merged = new Map<string, ReturnType<typeof breakdown>[number]>()
  for (const entry of jobs.flatMap(jobBreakdownOf)) {
    const key = `${entry.connectionCategory}|${entry.modelId}`
    const existing = merged.get(key)
    merged.set(key, existing
      ? {
          ...existing,
          totalInputTokens: existing.totalInputTokens + entry.totalInputTokens,
          totalOutputTokens: existing.totalOutputTokens + entry.totalOutputTokens,
        }
      : { ...entry })
  }
  return [...merged.values()]
}

// The jobs of the pull request with the review actions of the mock UI. A stopped review shows its stopped status, and a
// started review or a stopped review that the mock data does not list is added without usage.
function jobsWithActions(entry: ViewEntry): ViewJob[] {
  const jobs = [...entry.jobs]
  for (const client of entry.clients) {
    const actions = mockReviewActionsOf(client.clientId, client.repositoryId, entry.number)
    for (const review of [...actions.stopped, ...actions.started]) {
      const index = jobs.findIndex((job) => job.jobId === review.jobId)
      if (index >= 0) {
        jobs[index] = { ...jobs[index]!, status: review.status, completedAt: review.completedAt ?? jobs[index]!.completedAt }
        continue
      }
      jobs.push({
        jobId: review.jobId,
        clientId: review.clientId,
        status: review.status,
        submittedAt: review.submittedAt,
        completedAt: review.completedAt,
        findingCount: null,
        totalInputTokens: 0,
        totalOutputTokens: 0,
        totalEstimatedCostUsd: null,
      })
    }
  }
  return jobs
}

// The thread pass of the cart pull requests, which the Reviews tab lists with a link to its job page.
function threadPassesOf(entry: ViewEntry) {
  return entry.listKey && entry.number === 42
    ? [{
        clientId: '1',
        threadPassId: 'thread-pass-cart-1',
        status: 'completed',
        createdAt: minutesAgo(60 * 2),
        completedAt: minutesAgo(60 * 2 - 1),
        threadCount: 2,
        totalInputTokens: 3_400,
        totalOutputTokens: 420,
        totalEstimatedCostUsd: 0.0081,
        costIsApproximate: false,
        errorMessage: null,
        budgetBlockScope: null,
        budgetBlockCapKind: null,
        budgetBlockThresholdUsd: null,
        budgetBlockSpentUsd: null,
      }]
    : []
}

interface ListedJob {
  job: ViewJob
  entry: ViewEntry
  /** A thread pass has a job page and a protocol, but no review result. */
  threadPass: boolean
}

// A thread pass as the job page reads it: a job with the status, the times, the tokens and the cost of the pass.
function passJob(pass: ReturnType<typeof threadPassesOf>[number]): ViewJob {
  return {
    jobId: pass.threadPassId,
    clientId: pass.clientId,
    status: pass.status,
    submittedAt: pass.createdAt,
    completedAt: pass.completedAt,
    findingCount: null,
    totalInputTokens: pass.totalInputTokens,
    totalOutputTokens: pass.totalOutputTokens,
    totalEstimatedCostUsd: pass.totalEstimatedCostUsd,
  }
}

// A job or a thread pass that the Reviews tab lists, by its id, with the status of its row and its pull request. This
// covers the jobs of the pull request list, the jobs of the review history, such as job-122 and job-123, and the thread
// pass thread-pass-cart-1. The reviews that the mock UI started have their own job handlers.
function viewJob(jobId: string): ListedJob | null {
  if (jobId.startsWith('job-hub-started-')) return null
  for (const entry of entries.values()) {
    const job = jobsWithActions(entry).find((candidate) => candidate.jobId === jobId)
    if (job) return { job, entry, threadPass: false }
    const pass = threadPassesOf(entry).find((candidate) => candidate.threadPassId === jobId)
    if (pass) return { job: passJob(pass), entry, threadPass: true }
  }
  return null
}

// The file that the protocol and the findings of a job name: a file of the authentication middleware for the pull
// request of the review history, and the cart total for the pull requests of the list.
function reviewedFileOf(entry: ViewEntry): string {
  return entry.source === 'reviewJob' ? 'src/middleware/auth.ts' : 'src/cart/total.ts'
}

const TERMINAL = new Set(['completed', 'failed', 'stopped', 'superseded', 'cancelled', 'admissionRefused'])
const minutesAfter = (iso: string, minutes: number) => new Date(new Date(iso).getTime() + minutes * 60_000).toISOString()

// When a listed job finished. The row in the Reviews tab, the job page and the protocol of the job all read this time.
// A finished job without a recorded time finished five minutes after its submission, and a queued or running job has
// not finished.
function completedAtOf(job: ViewJob): string | null {
  return TERMINAL.has(job.status) ? (job.completedAt ?? minutesAfter(job.submittedAt, 5)) : null
}

// The job detail of a listed job, with the status, the tokens and the cost of its row in the Reviews tab.
function jobDetailOf(job: ViewJob) {
  return {
    id: job.jobId,
    clientId: job.clientId,
    status: job.status,
    submittedAt: job.submittedAt,
    processingStartedAt: job.status === 'pending' ? null : job.submittedAt,
    completedAt: completedAtOf(job),
    totalInputTokens: job.totalInputTokens,
    totalOutputTokens: job.totalOutputTokens,
    totalEstimatedCostUsd: job.totalEstimatedCostUsd,
    costIsApproximate: false,
    errorMessage: job.status === 'failed' ? 'The provider did not answer while the files were read.' : null,
    aiModel: job.totalInputTokens > 0 ? (job.aiModel ?? DEFAULT_MODEL) : null,
    reviewTemperature: null,
    tokenBreakdown: jobBreakdownOf(job),
    breakdownConsistent: true,
    filesReviewed: job.status === 'completed' ? 3 : 0,
    filesInScope: 3,
  }
}

// One review pass over a file, with the tokens of the job. A job without usage has run no pass.
function jobProtocolOf(job: ViewJob, entry: ViewEntry) {
  if (job.totalInputTokens === 0) return []
  const outcome = job.status === 'completed' ? 'Completed' : job.status === 'failed' ? 'Failed' : TERMINAL.has(job.status) ? 'Cancelled' : null
  return [{
    id: `${job.jobId}-pass-1`,
    jobId: job.jobId,
    attemptNumber: 1,
    label: reviewedFileOf(entry),
    fileResultId: null,
    startedAt: job.submittedAt,
    completedAt: completedAtOf(job),
    outcome,
    totalInputTokens: job.totalInputTokens,
    totalOutputTokens: job.totalOutputTokens,
    iterationCount: 1,
    toolCallCount: 0,
    finalConfidence: job.status === 'completed' ? 80 : null,
    events: [],
  }]
}

// The result of a completed job, with as many findings as its row in the Reviews tab counts.
function jobResultOf(job: ViewJob, entry: ViewEntry) {
  const findings = job.findingCount ?? 0
  return {
    jobId: job.jobId,
    status: 'completed',
    result: {
      summary: `The review of "${entry.title}" found ${findings} issue${findings === 1 ? '' : 's'}.`,
      comments: Array.from({ length: findings }, (_, index) => ({
        filePath: reviewedFileOf(entry),
        lineNumber: 10 + index * 7,
        severity: index === 0 ? 'warning' : 'suggestion',
        message: `Finding ${index + 1} of the review of "${entry.title}".`,
      })),
    },
  }
}

function reviewsOf(entry: ViewEntry, clientId: string | null, page: number, pageSize: number) {
  const clients = [...entry.clients].sort(byName)
  const jobs = jobsWithActions(entry).sort((left, right) => right.submittedAt.localeCompare(left.submittedAt))
  const totalInputTokens = jobs.reduce((total, job) => total + job.totalInputTokens, 0)
  const totalOutputTokens = jobs.reduce((total, job) => total + job.totalOutputTokens, 0)
  const memoryClient = clientId && clients.some((client) => client.clientId === clientId) ? clientId : clients[0]!.clientId
  const passes = threadPassesOf(entry)

  return {
    clients: clients.map(({ clientId: id, clientName }) => ({ clientId: id, clientName })),
    totalJobs: jobs.length,
    totalInputTokens,
    totalOutputTokens,
    aggregatedTokenBreakdown: aggregateBreakdown(jobs),
    breakdownConsistent: true,
    totalEstimatedCostUsd: Number(jobs.reduce((total, job) => total + (job.totalEstimatedCostUsd ?? 0), 0).toFixed(4)),
    costIsApproximate: false,
    page,
    pageSize,
    jobs: jobs.slice((page - 1) * pageSize, page * pageSize).map((job) => ({
      clientId: job.clientId,
      jobId: job.jobId,
      status: job.status,
      submittedAt: job.submittedAt,
      completedAt: completedAtOf(job),
      findingCount: job.findingCount,
      totalInputTokens: job.totalInputTokens,
      totalOutputTokens: job.totalOutputTokens,
      tokenBreakdown: jobBreakdownOf(job),
      totalEstimatedCostUsd: job.totalEstimatedCostUsd,
      costIsApproximate: false,
      // The job page shows the protocol that the protocol handler of the job returns.
      hasProtocol: jobProtocolOf(job, entry).length > 0,
    })),
    threadPasses: passes.map((pass) => ({ ...pass, hasProtocol: jobProtocolOf(passJob(pass), entry).length > 0 })),
    totalThreadPasses: passes.length,
    threadPassTotalEstimatedCostUsd: passes.length > 0 ? 0.0081 : null,
    threadPassCostIsApproximate: false,
    memories: {
      clientId: memoryClient,
      originatedMemoryCount: 0,
      originatedMemories: [],
      contributedMemoryCount: 0,
      contributedMemories: [],
      // The server reads the contributing records from the newest 20 jobs of the client.
      contributionsLimitedToNewestJobs: jobs.filter((job) => job.clientId === memoryClient).length > 20 ? 20 : null,
    },
  }
}

const notFound = () => HttpResponse.json({ error: 'not_found' }, { status: 404 })

export function pullRequestViewHandlers(base: string) {
  return [
    // The jobs and the thread pass that the Reviews tab lists open with the status, the tokens and the findings of their
    // row. For any other job id the handlers return nothing, and MSW answers with the next matching handler.
    http.get(`${base}/jobs/:id`, async ({ params }) => {
      const listed = viewJob(String(params.id))
      if (!listed) return undefined
      await delay(150)
      return HttpResponse.json(jobDetailOf(listed.job))
    }),

    http.get(`${base}/jobs/:id/protocol`, async ({ params }) => {
      const listed = viewJob(String(params.id))
      if (!listed) return undefined
      await delay(150)
      return HttpResponse.json(jobProtocolOf(listed.job, listed.entry))
    }),

    http.get(`${base}/jobs/:id/result`, async ({ params }) => {
      const listed = viewJob(String(params.id))
      if (!listed) return undefined
      await delay(150)
      return listed.job.status === 'completed' && !listed.threadPass
        ? HttpResponse.json(jobResultOf(listed.job, listed.entry))
        : new HttpResponse(null, { status: 404 })
    }),

    http.get(`${base}/pull-requests/view/clients`, async ({ request }) => {
      await delay(150)
      const entry = findEntry(new URL(request.url))
      const clients = entry ? [...entry.clients].sort(byName) : []
      return HttpResponse.json({
        clients: clients.map((client) => ({
          ...client,
          role: null,
          indexed: entry?.source === 'index',
          liveReadable: true,
          contentReadable: true,
        })),
        defaultClientId: clients[0]?.clientId ?? null,
      })
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/resolve`, async ({ request, params }) => {
      await delay(120)
      const url = new URL(request.url)
      const repository = url.searchParams.get('repository')
      const number = Number(url.searchParams.get('number'))
      if (!repository || !Number.isInteger(number) || number <= 0) {
        return HttpResponse.json({ error: 'repository and number are required.' }, { status: 400 })
      }
      const entry = resolveLegacy(params.clientId as string, url.searchParams.get('scope'), url.searchParams.get('project'), repository, number)
      return entry ? HttpResponse.json(identityOf(entry)) : notFound()
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view`, async ({ request, params }) => {
      await delay(200)
      const entry = findEntry(new URL(request.url))
      const client = entry?.clients.find((candidate) => candidate.clientId === params.clientId)
      return entry && client ? HttpResponse.json(overviewOf(entry, client)) : notFound()
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/threads`, async ({ request, params }) => {
      await delay(250)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      const read = readOf(found.entry, found.client, 'threads')
      if (read.source !== 'retained') {
        return HttpResponse.json({ source: read.source, readAt: read.readAt, liveFailure: read.liveFailure, threads: threadsOf(found.entry, found.client) })
      }
      // A pull request that appears only in the review history is not covered. The conversation comes from the retained
      // threads, and without retained threads it is unavailable.
      const retained = retainedThreadsOf(found.entry, found.client)
      return HttpResponse.json(retained
        ? { source: 'retained', readAt: retained.readAt, liveFailure: read.liveFailure, threads: retained.threads }
        : { source: 'unavailable', readAt: null, liveFailure: read.liveFailure, threads: [] })
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/commits`, async ({ request, params }) => {
      await delay(200)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      return HttpResponse.json(commitsOf(found.entry, found.client))
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/files`, async ({ request, params }) => {
      await delay(250)
      const compareTo = comparisonOf(request)
      if (compareTo === undefined) return malformedComparison()
      const commit = commitParameterOf(request)
      if (commit === undefined) return malformedCommit()
      if (commit !== null && compareTo !== null) return commitWithComparison()
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      const reviewed = reviewedHeadsOf(found.entry, found.client)
      if (commit !== null) {
        if (!hasLiveChanges(found.entry) || throttledCommits(found.entry)) {
          return HttpResponse.json({
            source: 'unavailable', readAt: null, liveFailure: hasLiveChanges(found.entry) ? 'throttled' : 'notCovered', liveFailureMessage: null,
            revision: null, compareTo: null, lastReviewedHeadSha: reviewed[0] ?? null, files: [], commit, commitParent: null,
          })
        }
        const listed = listedCommitOf(found.entry, commit)
        return listed ? HttpResponse.json(commitFilesOf(found.entry, found.client, listed, reviewed[0] ?? null)) : unknownCommit()
      }
      if (compareTo !== null && !knownComparison(found.entry, found.client, compareTo)) return unknownComparison()
      return HttpResponse.json(filesOf(found.entry, found.client, compareTo, reviewed[0] ?? null))
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/file-diff`, async ({ request, params }) => {
      await delay(150)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      const url = new URL(request.url)
      const revision = url.searchParams.get('revision')
      const path = url.searchParams.get('path')
      if (!revision || !path) return HttpResponse.json({ error: 'revision and path are required.' }, { status: 400 })
      const compareTo = comparisonOf(request)
      if (compareTo === undefined) return malformedComparison()
      const commit = commitParameterOf(request)
      if (commit === undefined) return malformedCommit()
      if (commit !== null && compareTo !== null) return commitWithComparison()
      if (compareTo !== null && !knownComparison(found.entry, found.client, compareTo)) return unknownComparison()
      if (!hasLiveChanges(found.entry)) {
        return HttpResponse.json({
          filePath: path, originalPath: null, changeType: null, unifiedDiff: null, isBinary: false, availability: 'ProviderUnavailable',
          availabilityMessage: null, additions: null, deletions: null, revisionKey: null, compareTo, source: 'unavailable', readAt: null, liveFailure: 'notCovered',
        })
      }
      const current = revisionOf(found.entry)
      if (revision !== current.key) {
        return HttpResponse.json(
          { error: 'The pull request has a new revision. Load its changes again.', code: 'revision_changed', revision: current },
          { status: 409 },
        )
      }
      if (commit !== null) {
        const listed = listedCommitOf(found.entry, commit)
        if (!listed) return unknownCommit()
        const changed = listed.changes.find((candidate) => candidate.filePath === path)
        return changed
          ? HttpResponse.json(fileDiffOf(found.entry, found.client, changed, null, commit))
          : HttpResponse.json({ error: 'The commit does not change this file.' }, { status: 404 })
      }
      const changes = compareTo === null ? changesOf(found.entry) : changesSince(found.entry, compareTo)
      const change = changes.find((candidate) => candidate.filePath === path)
      return change
        ? HttpResponse.json(fileDiffOf(found.entry, found.client, change, compareTo))
        : HttpResponse.json({ error: 'The pull request does not change this file in this revision.' }, { status: 404 })
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/revisions`, async ({ request, params }) => {
      await delay(200)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      if (!hasLiveChanges(found.entry)) {
        return HttpResponse.json({
          source: 'unavailable', readAt: null, liveFailure: 'notCovered', liveFailureMessage: null, revision: null, revisions: [], truncated: false,
        })
      }
      const revision = revisionOf(found.entry)
      const read = changeReadOf(`${copyKey(found.entry, found.client)}|revisions|${revision.key}`)
      return HttpResponse.json({
        source: read.source, readAt: read.readAt, liveFailure: null, liveFailureMessage: null, revision, revisions: revisionsOf(found.entry), truncated: false,
      })
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/review-marks`, async ({ request, params }) => {
      await delay(150)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      return HttpResponse.json(reviewMarksOf(found.entry, found.client))
    }),

    http.put(`${base}/clients/:clientId/pull-requests/view/review-marks`, async ({ request, params }) => {
      await delay(150)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      const body = await request.json() as { headSha?: string | null; files?: { path?: string | null; reviewed?: boolean }[] | null }
      const headSha = body.headSha?.trim().toLowerCase() ?? ''
      const files = body.files ?? []
      if (!/^([0-9a-f]{40}|[0-9a-f]{64})$/.test(headSha)) {
        return HttpResponse.json({ error: 'headSha must be a full commit hash of 40 or 64 hexadecimal characters.' }, { status: 400 })
      }
      if (files.length === 0 || files.length > 3000 || files.some((file) => !file.path)) {
        return HttpResponse.json({ error: 'files must hold between 1 and 3,000 files, each with a path.' }, { status: 400 })
      }
      const key = copyKey(found.entry, found.client)
      const marks = { ...readMarks(key) }
      const markedAt = new Date().toISOString()
      for (const file of files) {
        if (file.reviewed) marks[file.path!] = { headSha, markedAt }
        else delete marks[file.path!]
      }
      writeMarks(key, marks)
      return new HttpResponse(null, { status: 204 })
    }),

    ...pullRequestCommentHandlers(base, commentTargetOf),
    ...pullRequestReviewDraftHandlers(base, commentTargetOf),
    ...pullRequestVoteHandlers(base, voteTargetOf),
    ...pullRequestMergeHandlers(base, voteTargetOf),
    ...pullRequestStateActionHandlers(base, voteTargetOf),

    http.post(`${base}/__mock/pull-requests/view/push`, async ({ request }) => {
      const entry = findEntry(new URL(request.url))
      return entry ? HttpResponse.json({ revision: push(entry) }) : notFound()
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/state`, async ({ request, params }) => {
      await delay(80)
      const found = findClient(request, params.clientId)
      return found ? HttpResponse.json(stateOf(found.entry, found.client)) : notFound()
    }),

    http.post(`${base}/clients/:clientId/pull-requests/view/refresh`, async ({ request, params }) => {
      await delay(300)
      const found = findClient(request, params.clientId)
      if (!found) return notFound()
      const key = copyKey(found.entry, found.client)
      const last = forcedTimes.get(key)
      if (found.entry.source === 'index' && last !== undefined && Date.now() - last < REFRESH_INTERVAL_MS) {
        const seconds = Math.max(1, Math.ceil((REFRESH_INTERVAL_MS - (Date.now() - last)) / 1000))
        return HttpResponse.json(
          { error: 'ProPR refreshed this pull request less than 10 seconds ago. Refresh again after the wait.', code: 'refresh_too_soon', retryAfterSeconds: seconds },
          { status: 429, headers: { 'Retry-After': String(seconds) } },
        )
      }
      forcedTimes.set(key, Date.now())
      return HttpResponse.json(stateOf(found.entry, found.client, true))
    }),

    // The findings of acme/shop #42 in Acme Corp, whose conversation shows the two comments of ProPR. For another
    // scope the handler returns nothing, and MSW answers with the next matching handler.
    http.get(`${base}/code-quality/findings`, async ({ request }) => {
      const url = new URL(request.url)
      const entry = entries.get(entryKey('forgejo', 'https://git.example.com', url.searchParams.get('repositoryId') ?? '', Number(url.searchParams.get('pullRequestId'))))
      const client = entry?.clients.find((candidate) => candidate.clientId === url.searchParams.get('clientId'))
      if (entry?.repositoryPath !== 'acme/shop' || entry.number !== 42 || client?.clientId !== '1') return undefined
      await delay(150)
      return HttpResponse.json(Number(url.searchParams.get('offset') ?? 0) > 0 ? [] : findingsOf(entry, client))
    }),

    http.get(`${base}/pull-requests/view/reviews`, async ({ request }) => {
      await delay(250)
      const url = new URL(request.url)
      const entry = findEntry(url)
      if (!entry) return notFound()
      const page = Math.max(1, Number(url.searchParams.get('page') ?? 1) || 1)
      const pageSize = Math.min(100, Math.max(1, Number(url.searchParams.get('pageSize') ?? 20) || 20))
      return HttpResponse.json(reviewsOf(entry, url.searchParams.get('clientId'), page, pageSize))
    }),
  ]
}
