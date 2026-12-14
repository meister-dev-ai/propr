// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock data of the pull request list. The list is filtered the way the API filters it, so the mock UI shows the
// effect of every filter. A pull request lists the latest review job of each client that reaches it, and the list
// shows the newest review of the clients in scope, as the API does.
//
// The role of each client is the role of the persona for whom the action mocks act. For alice it is Client user in
// Umbrella Corp, and in Acme Corp the role that POST {base}/__mock/pull-requests/view/action-role sets. For victor, whom
// the action mocks refuse with action_role, it is Client viewer in every client. The batch actions of the list offer
// the completion with a bypass of branch policies by this role.
//
// POST {base}/__mock/pull-requests/batch-rows?enabled=true adds four open pull requests to the list, which the batch
// actions merge: two more of acme/shop, one of Umbrella Corp alone, and one more of Azure DevOps. The PR view and the
// action mocks know them in any case, and enabled=false removes them from the list again.
//
// A simulated push of the PR view mocks gives a pull request a new head commit, and the list reports that head from the
// next read on, as ProPR writes the head of a refreshed pull request into the list entry.
//
// POST {base}/__mock/pull-requests/overlapping-review?enabled=true adds an older review of acme/shop #42 in Acme Corp
// that still runs after the newer review job-hub-1 has completed. The list, the PR view and the action mocks read the
// mock data when the page loads, so the switch applies from the next page load on, and enabled=false removes the review.

import { delay, http, HttpResponse } from 'msw'
import { mockPersona, readMockState, writeMockState } from '@/mocks/pullRequestCommentMocks'
import { withStoredState } from '@/mocks/pullRequestStateMocks'
import { mockActionRole, mockVoteKey, withStoredVotes } from '@/mocks/pullRequestVoteMocks'

type State = 'open' | 'draft' | 'merged' | 'closed'
type Vote = 'none' | 'approved' | 'approvedWithSuggestions' | 'waitingForAuthor' | 'changesRequested'
type Summary = 'none' | 'approved' | 'waitingForAuthor' | 'changesRequested'

interface MockClientRef {
  clientId: string
  clientName: string
  role: 'clientUser' | 'clientAdministrator' | 'clientViewer' | null
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
}

interface MockPullRequest {
  key: string
  provider: 'azureDevOps' | 'github' | 'gitLab' | 'forgejo'
  hostBaseUrl: string
  owner: string
  repositoryPath: string
  repositoryName: string
  number: number
  title: string
  state: State
  author: { login: string; displayName: string } | null
  createdAt: string
  updatedAt: string
  closedAt: string | null
  sourceBranch: string | null
  targetBranch: string | null
  headSha: string | null
  webUrl: string | null
  buildStatus: 'none' | 'pending' | 'succeeded' | 'failed'
  reviewers: Array<{ person: { login: string; displayName: string }; vote: Vote; isRequired: boolean }>
  votes: Summary
  clients: MockClientRef[]
  reviews: MockReview[]
  areaPaths: string[]
  teams: MockTeam[]
}

interface MockTeam {
  id: string
  name: string
  project: string
}

const hubTeam: MockTeam = { id: 'team-hub', name: 'Hub', project: 'Platform' }
const coreTeam: MockTeam = { id: 'team-core', name: 'Platform Core', project: 'Platform' }
const crawlerTeam: MockTeam = { id: 'team-crawler', name: 'Crawler', project: 'Platform' }

interface MockReview {
  jobId: string
  clientId: string
  status: string
  submittedAt: string
  headSha: string | null
}

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

const acmeForgejo = (repositoryId: string): MockClientRef => ({
  clientId: '1',
  clientName: 'Acme Corp',
  role: null,
  providerScopePath: 'https://git.example.com',
  providerProjectKey: 'acme',
  repositoryId,
})

const umbrellaForgejo = (repositoryId: string): MockClientRef => ({
  ...acmeForgejo(repositoryId),
  clientId: '3',
  clientName: 'Umbrella Corp',
})

const umbrellaOnly = (repositoryId: string): MockClientRef => ({
  ...umbrellaForgejo(repositoryId),
  providerProjectKey: 'umbrella',
})

const acmeGitLab = (repositoryId: string): MockClientRef => ({
  clientId: '1',
  clientName: 'Acme Corp',
  role: null,
  providerScopePath: 'https://gitlab.com',
  providerProjectKey: 'acme',
  repositoryId,
})

const acmeAdo: MockClientRef = {
  clientId: '1',
  clientName: 'Acme Corp',
  role: null,
  providerScopePath: 'https://dev.azure.com/meister-dev',
  providerProjectKey: 'project-platform',
  repositoryId: 'repo-propr',
}

const person = (login: string, displayName: string) => ({ login, displayName })
const reviewer = (login: string, displayName: string, vote: Vote, isRequired = false) => ({ person: person(login, displayName), vote, isRequired })

function summarize(reviewers: MockPullRequest['reviewers']): Summary {
  if (reviewers.some((r) => r.vote === 'changesRequested')) return 'changesRequested'
  if (reviewers.some((r) => r.vote === 'waitingForAuthor')) return 'waitingForAuthor'
  if (reviewers.some((r) => r.vote === 'approved' || r.vote === 'approvedWithSuggestions')) return 'approved'
  return 'none'
}

// The head commits that simulated pushes gave to pull requests of the list during this page load, by the key of the votes.
const pushedHeads = new Map<string, string>()

/** Records the head commit of a pull request after a simulated push, so the list reports it. */
export function setMockListHead(key: string, headSha: string): void {
  pushedHeads.set(key, headSha)
}

function roleOf(clientId: string): MockClientRef['role'] {
  if (mockPersona() === 'victor') return 'clientViewer'
  return clientId === '1' ? mockActionRole() : 'clientUser'
}

// The reviewers hold the votes that alice cast in the PR view of the mock, and the state and the title follow an action
// in the PR view, as ProPR writes a vote, the state and the title that the provider answered into the list entry.
function pr(
  value: Omit<MockPullRequest, 'votes' | 'key' | 'createdAt' | 'areaPaths' | 'teams'> &
    Partial<Pick<MockPullRequest, 'areaPaths' | 'teams'>> & { createdMinutesAgo?: number },
): MockPullRequest {
  const key = mockVoteKey(value.provider, value.hostBaseUrl, value.clients[0]?.repositoryId ?? '', value.number)
  const reviewers = withStoredVotes(key, value.reviewers)
  return {
    areaPaths: [],
    teams: [],
    ...withStoredState(key, value),
    headSha: pushedHeads.get(key) ?? value.headSha,
    clients: value.clients.map((client) => ({ ...client, role: roleOf(client.clientId) })),
    reviewers,
    key: `${value.provider}|${value.hostBaseUrl}|${value.clients[0]?.repositoryId}|${value.number}`,
    createdAt: minutesAgo(value.createdMinutesAgo ?? 60 * 24 * 3),
    votes: summarize(reviewers),
  }
}

export function buildMockPullRequests(): MockPullRequest[] {
  return [
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme', repositoryPath: 'acme/shop', repositoryName: 'shop',
      number: 42, title: 'Validate the cart total before the checkout starts', state: 'open', author: person('alice', 'Alice Example'),
      updatedAt: minutesAgo(4), closedAt: null, sourceBranch: 'feature/cart-validation', targetBranch: 'main', headSha: 'a1b2c3de5b61f6ae984412a919e66e3249cca770',
      webUrl: 'https://git.example.com/acme/shop/pulls/42', buildStatus: 'failed',
      reviewers: [reviewer('bob', 'Bob Builder', 'changesRequested'), reviewer('carol', 'Carol Review', 'approved')],
      clients: [acmeForgejo('7'), umbrellaForgejo('7')],
      reviews: [
        { jobId: 'job-hub-1', clientId: '1', status: 'completed', submittedAt: minutesAgo(3), headSha: 'a1b2c3de5b61f6ae984412a919e66e3249cca770' },
        { jobId: 'job-hub-7', clientId: '3', status: 'completed', submittedAt: minutesAgo(60 * 5), headSha: 'a1b2c3de5b61f6ae984412a919e66e3249cca770' },
        ...overlappingReviews(),
      ],
    }),
    pr({
      provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com', owner: 'Platform', repositoryPath: 'Platform/propr', repositoryName: 'propr',
      number: 1187, title: 'Show the pull requests of all clients in one list', state: 'open', author: person('andreas', 'Andreas Example'),
      updatedAt: minutesAgo(18), closedAt: null, sourceBranch: 'feat/pull-request-hub', targetBranch: 'main', headSha: '9f8e7d6a826cb48c6c49457f89c86a7b9e6219fb',
      webUrl: 'https://dev.azure.com/meister-dev/Platform/_git/propr/pullrequest/1187', buildStatus: 'pending',
      reviewers: [reviewer('propr', 'ProPR Reviewer', 'approvedWithSuggestions', true), reviewer('dana', 'Dana Ops', 'none', true)],
      clients: [acmeAdo],
      reviews: [{ jobId: 'job-hub-2', clientId: '1', status: 'processing', submittedAt: minutesAgo(2), headSha: '9f8e7d6a826cb48c6c49457f89c86a7b9e6219fb' }],
      areaPaths: ['Platform\\Hub', 'Platform\\Hub\\Filters'],
      teams: [hubTeam, coreTeam],
    }),
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme', repositoryPath: 'acme/billing', repositoryName: 'billing',
      number: 15, title: 'WIP: Move invoice numbering into the ledger service', state: 'draft', author: person('bob', 'Bob Builder'),
      updatedAt: minutesAgo(95), closedAt: null, sourceBranch: 'wip/invoice-numbers', targetBranch: 'main', headSha: 'c0ffee13a74f2a3a0cccaa0b4e25f613f8169027',
      webUrl: 'https://git.example.com/acme/billing/pulls/15', buildStatus: 'none', reviewers: [],
      clients: [acmeForgejo('8')], reviews: [],
    }),
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme', repositoryPath: 'acme/shop', repositoryName: 'shop',
      number: 39, title: 'Wait for the author: retry payment webhooks with backoff', state: 'open', author: person('carol', 'Carol Review'),
      updatedAt: minutesAgo(60 * 26), closedAt: null, sourceBranch: 'fix/webhook-retry', targetBranch: 'main', headSha: 'beefcabdc49cb31c3a555e3a2588251086f81b92',
      webUrl: 'https://git.example.com/acme/shop/pulls/39', buildStatus: 'succeeded',
      reviewers: [reviewer('alice', 'Alice Example', 'waitingForAuthor')],
      clients: [acmeForgejo('7'), umbrellaForgejo('7')],
      reviews: [
        { jobId: 'job-hub-5', clientId: '1', status: 'completed', submittedAt: minutesAgo(60 * 30), headSha: 'beefcabdc49cb31c3a555e3a2588251086f81b92' },
        { jobId: 'job-hub-3', clientId: '3', status: 'failed', submittedAt: minutesAgo(60 * 25), headSha: 'beefcabdc49cb31c3a555e3a2588251086f81b92' },
      ],
    }),
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme', repositoryPath: 'acme/shop', repositoryName: 'shop',
      number: 37, title: 'Add the order history page', state: 'merged', author: person('alice', 'Alice Example'),
      updatedAt: minutesAgo(60 * 24 * 4), closedAt: minutesAgo(60 * 24 * 4), sourceBranch: 'feature/order-history', targetBranch: 'main', headSha: 'deadbee1e40100f1010752939fded25ffbb324bb',
      webUrl: 'https://git.example.com/acme/shop/pulls/37', buildStatus: 'succeeded',
      reviewers: [reviewer('bob', 'Bob Builder', 'approved')],
      clients: [acmeForgejo('7'), umbrellaForgejo('7')],
      reviews: [{ jobId: 'job-hub-4', clientId: '1', status: 'completed', submittedAt: minutesAgo(60 * 24 * 5), headSha: 'deadbee1e40100f1010752939fded25ffbb324bb' }],
    }),
    pr({
      provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com', owner: 'Platform', repositoryPath: 'Platform/propr', repositoryName: 'propr',
      number: 1150, title: 'Replace the legacy crawler queue', state: 'closed', author: person('dana', 'Dana Ops'),
      updatedAt: minutesAgo(60 * 24 * 9), closedAt: minutesAgo(60 * 24 * 9), sourceBranch: 'refactor/crawler-queue', targetBranch: 'main', headSha: '1234abc101dde8c89a037b6f30d2aa2d5861ff2b',
      webUrl: 'https://dev.azure.com/meister-dev/Platform/_git/propr/pullrequest/1150', buildStatus: 'failed',
      reviewers: [reviewer('andreas', 'Andreas Example', 'changesRequested', true)],
      clients: [acmeAdo], reviews: [],
      areaPaths: ['Platform\\Crawler'],
      teams: [crawlerTeam, coreTeam],
    }),
    ...batchMockPullRequests(),
  ]
}

const BATCH_ROWS_KEY = 'propr.mock.batchRows'
const OVERLAPPING_REVIEW_KEY = 'propr.mock.overlappingReview'

// The older review of acme/shop #42 in Acme Corp that still runs, when the switch adds it. It reviews an earlier head
// commit of the pull request.
function overlappingReviews(): MockReview[] {
  return readMockState(OVERLAPPING_REVIEW_KEY) === 'true'
    ? [{ jobId: 'job-hub-overlap', clientId: '1', status: 'processing', submittedAt: minutesAgo(9), headSha: '0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e' }]
    : []
}

// The pull requests that the batch actions of the list merge in the mock UI. Every one can be merged. The GitLab merge
// request also shows the title that GitLab answers to a change of the draft state in its list entry.
function batchMockPullRequests(): MockPullRequest[] {
  return [
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme', repositoryPath: 'acme/shop', repositoryName: 'shop',
      number: 44, title: 'Show the shipping costs in the cart', state: 'open', author: person('bob', 'Bob Builder'),
      updatedAt: minutesAgo(12), closedAt: null, sourceBranch: 'feature/shipping-costs', targetBranch: 'main', headSha: 'e4f5a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3',
      webUrl: 'https://git.example.com/acme/shop/pulls/44', buildStatus: 'succeeded',
      reviewers: [reviewer('carol', 'Carol Review', 'approved')],
      clients: [acmeForgejo('7')], reviews: [],
    }),
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme', repositoryPath: 'acme/shop', repositoryName: 'shop',
      number: 45, title: 'Round the discount to cents', state: 'open', author: person('carol', 'Carol Review'),
      updatedAt: minutesAgo(30), closedAt: null, sourceBranch: 'fix/discount-rounding', targetBranch: 'main', headSha: 'f5a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4',
      webUrl: 'https://git.example.com/acme/shop/pulls/45', buildStatus: 'succeeded',
      reviewers: [reviewer('bob', 'Bob Builder', 'approved')],
      clients: [acmeForgejo('7'), umbrellaForgejo('7')], reviews: [],
    }),
    pr({
      provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'umbrella', repositoryPath: 'umbrella/portal', repositoryName: 'portal',
      number: 3, title: 'Link the status page in the footer', state: 'open', author: person('bob', 'Bob Builder'),
      updatedAt: minutesAgo(50), closedAt: null, sourceBranch: 'feature/status-link', targetBranch: 'main', headSha: 'a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5',
      webUrl: 'https://git.example.com/umbrella/portal/pulls/3', buildStatus: 'succeeded', reviewers: [],
      clients: [umbrellaOnly('11')], reviews: [],
    }),
    pr({
      provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com', owner: 'Platform', repositoryPath: 'Platform/propr', repositoryName: 'propr',
      number: 1196, title: 'Group the pull requests by repository', state: 'open', author: person('dana', 'Dana Ops'),
      updatedAt: minutesAgo(70), closedAt: null, sourceBranch: 'feat/group-by-repository', targetBranch: 'main', headSha: 'b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6',
      webUrl: 'https://dev.azure.com/meister-dev/Platform/_git/propr/pullrequest/1196', buildStatus: 'succeeded',
      reviewers: [reviewer('dana', 'Dana Ops', 'none', true)],
      clients: [acmeAdo], reviews: [],
      areaPaths: ['Platform\\Hub'],
      teams: [hubTeam],
    }),
    pr({
      provider: 'gitLab', hostBaseUrl: 'https://gitlab.com', owner: 'acme', repositoryPath: 'acme/web', repositoryName: 'web',
      number: 6, title: 'Compress the product images', state: 'open', author: person('bob', 'Bob Builder'),
      updatedAt: minutesAgo(80), closedAt: null, sourceBranch: 'feature/image-compression', targetBranch: 'main', headSha: 'c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7',
      webUrl: 'https://gitlab.com/acme/web/-/merge_requests/6', buildStatus: 'succeeded', reviewers: [],
      clients: [acmeGitLab('402')], reviews: [],
    }),
  ]
}

const batchKeys = () => new Set(batchMockPullRequests().map((item) => item.key))

/** The handlers that add the pull requests of the batch actions and the overlapping review to the mock data or remove them. */
export function pullRequestBatchRowHandlers(base: string) {
  return [
    http.post(`${base}/__mock/pull-requests/batch-rows`, ({ request }) => {
      const enabled = new URL(request.url).searchParams.get('enabled') === 'true'
      writeMockState(BATCH_ROWS_KEY, enabled ? 'true' : null)
      return HttpResponse.json({ enabled })
    }),
    http.post(`${base}/__mock/pull-requests/overlapping-review`, ({ request }) => {
      const enabled = new URL(request.url).searchParams.get('enabled') === 'true'
      writeMockState(OVERLAPPING_REVIEW_KEY, enabled ? 'true' : null)
      return HttpResponse.json({ enabled })
    }),
  ]
}

const FORCE_INTERVAL_MS = 30_000
const REFRESH_DURATION_MS = 4_000
const MOCK_CLIENT_IDS = ['1', '3']

// The API accepts a forced refresh once every 30 seconds per client, and reports a client as refreshing only while
// its own refresh runs.
const forcedAt = new Map<string, number>()
const refreshingUntil = new Map<string, number>()

export function forceMockPullRequestRefresh(clientId: string | null): Array<{ clientId: string; forced: boolean; retryAt: string | null }> {
  const now = Date.now()
  const clientIds = clientId ? [clientId] : MOCK_CLIENT_IDS
  return clientIds.map((id) => {
    const last = forcedAt.get(id)
    if (last !== undefined && now - last < FORCE_INTERVAL_MS) {
      return { clientId: id, forced: false, retryAt: new Date(last + FORCE_INTERVAL_MS).toISOString() }
    }
    forcedAt.set(id, now)
    refreshingUntil.set(id, now + REFRESH_DURATION_MS)
    return { clientId: id, forced: true, retryAt: null }
  })
}

// Builds the item from the data of the clients in scope only: the clients that reach the pull request and the
// newest review job among them.
function scoped(item: MockPullRequest, clientId: string | null) {
  const clients = clientId ? item.clients.filter((client) => client.clientId === clientId) : item.clients
  const inScope = new Set(clients.map((client) => client.clientId))
  const { reviews, ...rest } = item
  const latestReview = reviews
    .filter((review) => inScope.has(review.clientId))
    .reduce<MockReview | null>((latest, review) => (!latest || review.submittedAt > latest.submittedAt ? review : latest), null)
  return { ...rest, clients, latestReview }
}

export function listMockPullRequests(url: URL) {
  const query = url.searchParams
  const clientId = query.get('clientId')
  const states = query.getAll('state')
  const providers = query.getAll('provider')
  const votes = query.getAll('vote')
  const owner = query.get('owner')?.toLowerCase()
  const repositories = query.getAll('repository').map((value) => value.trim().toLowerCase()).filter(Boolean)
  const authors = query.getAll('author').map((value) => value.trim().toLowerCase()).filter(Boolean)
  const search = query.get('search')?.trim().toLowerCase()
  const areaPath = query.get('areaPath')?.trim().toLowerCase()
  const team = query.get('team')
  const limit = Number(query.get('limit') ?? 200)

  const hidden = readMockState(BATCH_ROWS_KEY) === 'true' ? new Set<string>() : batchKeys()
  const reachable = buildMockPullRequests()
    .filter((item) => !hidden.has(item.key))
    .filter((item) => !clientId || item.clients.some((client) => client.clientId === clientId))
    .map((item) => scoped(item, clientId))
    .filter((item) => states.length === 0 || states.includes(item.state))
    .filter((item) => providers.length === 0 || providers.includes(item.provider))

  const matching = reachable
    .filter((item) => !owner || item.owner.toLowerCase() === owner)
    .filter((item) => repositories.length === 0 || repositories.includes(item.repositoryPath.toLowerCase()))
    .filter((item) => authors.length === 0 || authors.includes(item.author?.login.toLowerCase() ?? ''))
    .filter((item) => votes.length === 0 || votes.includes(item.votes))
    .filter((item) => !areaPath || item.areaPaths.some((path) => path.toLowerCase() === areaPath || path.toLowerCase().startsWith(`${areaPath}\\`)))
    .filter((item) => !team || item.teams.some((candidate) => candidate.id === team))
    .filter((item) => !search ||
      item.title.toLowerCase().includes(search) ||
      item.repositoryPath.toLowerCase().includes(search) ||
      (item.author?.displayName.toLowerCase().includes(search) ?? false) ||
      (item.sourceBranch?.toLowerCase().includes(search) ?? false) ||
      String(item.number) === search.replace(/^[#!]/, ''))

  const refreshing = (id: string) => Date.now() < (refreshingUntil.get(id) ?? 0)
  const clients = [
    { clientId: '1', clientName: 'Acme Corp', repositories: 3, refreshedAt: minutesAgo(1), refreshing: refreshing('1'), failures: [] as string[], failureCount: 0, selectedRepositories: 3 },
    {
      clientId: '3', clientName: 'Umbrella Corp', repositories: 2, refreshedAt: minutesAgo(1), refreshing: refreshing('3'),
      failures: ['umbrella/infra: The provider refused the request because the connection lacks access to the repository.'],
      failureCount: 1,
      selectedRepositories: 2,
    },
  ].filter((status) => !clientId || status.clientId === clientId)

  const unique = <T,>(values: T[]) => [...new Set(values)]
  return {
    items: matching.slice(0, limit),
    total: matching.length,
    clients,
    facets: {
      owners: unique(reachable.map((item) => item.owner)).sort(),
      repositories: unique(reachable.map((item) => item.repositoryPath)).sort(),
      authors: unique(reachable.map((item) => item.author?.login).filter((login): login is string => Boolean(login)))
        .map((login) => reachable.find((item) => item.author?.login === login)!.author!)
        .sort((left, right) => left.displayName.localeCompare(right.displayName)),
      // Each area path offers the paths above it as well, because the filter of a path matches the paths below it.
      areaPaths: unique(reachable.flatMap((item) => item.areaPaths)
        .flatMap((path) => path.split('\\').map((_, index, levels) => levels.slice(0, index + 1).join('\\')))).sort(),
      teams: unique(reachable.flatMap((item) => item.teams.map((candidate) => candidate.id)))
        .map((id) => reachable.flatMap((item) => item.teams).find((candidate) => candidate.id === id)!)
        .sort((left, right) => left.name.localeCompare(right.name)),
    },
  }
}

interface MockFilterSet {
  id: string
  name: string
  filters: {
    clientId: string | null
    search: string | null
    states: string[] | null
    provider: string | null
    owner: string | null
    repositories: string[] | null
    authors: string[] | null
    vote: string | null
    areaPath: string | null
    team: string | null
  }
  createdAt: string
  updatedAt: string
}

const NO_FILTERS: MockFilterSet['filters'] = {
  clientId: null, search: null, states: null, provider: null, owner: null, repositories: null, authors: null, vote: null, areaPath: null, team: null,
}

// The mock user reaches the clients 1 and 3; a set that names another client reports the client as unavailable.
function seedFilterSets(): MockFilterSet[] {
  return [
    {
      id: 'set-hub', name: 'Hub team', filters: { ...NO_FILTERS, provider: 'azureDevOps', team: 'team-hub' },
      createdAt: minutesAgo(60 * 24 * 2), updatedAt: minutesAgo(60 * 24 * 2),
    },
    {
      id: 'set-umbrella', name: 'Umbrella changes requested', filters: { ...NO_FILTERS, clientId: '3', vote: 'changesRequested' },
      createdAt: minutesAgo(60 * 24), updatedAt: minutesAgo(60 * 24),
    },
    {
      id: 'set-former', name: 'Former client', filters: { ...NO_FILTERS, clientId: '9', states: ['open', 'draft', 'merged'] },
      createdAt: minutesAgo(60 * 24 * 30), updatedAt: minutesAgo(60 * 24 * 30),
    },
  ]
}

let filterSets = seedFilterSets()

/** Restores the filter sets that the mock starts with. */
export function resetMockFilterSets() {
  filterSets = seedFilterSets()
}

function filterSetResponse(set: MockFilterSet) {
  return { ...set, clientAvailable: !set.filters.clientId || MOCK_CLIENT_IDS.includes(set.filters.clientId) }
}

function sortedFilterSets() {
  return [...filterSets].sort((left, right) => left.name.localeCompare(right.name, undefined, { sensitivity: 'base' }))
}

// Checks a set as the API does: a name of 1 to 100 characters, unique per user without case, a client that the user
// reaches, and at most 50 sets.
function checkFilterSet(body: { name?: string; filters?: Partial<MockFilterSet['filters']> }, id: string | null) {
  const name = body.name?.trim() ?? ''
  if (name.length === 0 || name.length > 100) return { status: 400, error: 'A filter set needs a name of 1 to 100 characters.' }
  const filters = { ...NO_FILTERS, ...body.filters }
  if (filters.clientId && !MOCK_CLIENT_IDS.includes(filters.clientId)) {
    return { status: 400, error: 'The filter set names a client whose pull requests you cannot list. Select another client or none.' }
  }
  if (filterSets.some((set) => set.id !== id && set.name.toLowerCase() === name.toLowerCase())) {
    return { status: 409, error: 'You already have a filter set with this name.' }
  }
  if (id === null && filterSets.length >= 50) return { status: 400, error: 'You already hold 50 filter sets. Delete one before you save another.' }
  return { name, filters }
}

export function pullRequestFilterSetHandlers(base: string) {
  return [
    http.get(`${base}/pull-requests/filter-sets`, async () => {
      await delay(120)
      return HttpResponse.json(sortedFilterSets().map(filterSetResponse))
    }),

    http.post(`${base}/pull-requests/filter-sets`, async ({ request }) => {
      await delay(150)
      const checked = checkFilterSet((await request.json()) as Parameters<typeof checkFilterSet>[0], null)
      if ('error' in checked) return HttpResponse.json({ error: checked.error }, { status: checked.status })
      const now = new Date().toISOString()
      const set: MockFilterSet = { id: `set-${Date.now().toString(36)}`, name: checked.name, filters: checked.filters, createdAt: now, updatedAt: now }
      filterSets.push(set)
      return HttpResponse.json(filterSetResponse(set), { status: 201 })
    }),

    http.put(`${base}/pull-requests/filter-sets/:id`, async ({ params, request }) => {
      await delay(150)
      const index = filterSets.findIndex((set) => set.id === params.id)
      if (index < 0) return HttpResponse.json({ error: 'The filter set does not exist.' }, { status: 404 })
      const checked = checkFilterSet((await request.json()) as Parameters<typeof checkFilterSet>[0], String(params.id))
      if ('error' in checked) return HttpResponse.json({ error: checked.error }, { status: checked.status })
      const set = { ...filterSets[index]!, name: checked.name, filters: checked.filters, updatedAt: new Date().toISOString() }
      filterSets[index] = set
      return HttpResponse.json(filterSetResponse(set))
    }),

    http.delete(`${base}/pull-requests/filter-sets/:id`, async ({ params }) => {
      await delay(120)
      const before = filterSets.length
      filterSets = filterSets.filter((set) => set.id !== params.id)
      return filterSets.length === before
        ? HttpResponse.json({ error: 'The filter set does not exist.' }, { status: 404 })
        : new HttpResponse(null, { status: 204 })
    }),
  ]
}
