// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock state of the review actions in the pull request list: the reviews that the mock UI starts and stops, and the
// pull requests whose automatic reviews a stop paused. The state lives until the page is loaded again. The job view
// shows a review that the mock UI started with its client and status, and the Reviews tab of the PR view lists it.

import { http, HttpResponse, delay } from 'msw'
import { buildMockPullRequests } from '@/mocks/pullRequestHubMocks'

interface ListedReview {
  jobId: string
  clientId: string
  status: string
  submittedAt: string
  headSha: string | null
  /** When a stop of the mock UI ended the review. */
  completedAt?: string
}

interface ListedClient {
  clientId: string
  clientName: string
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
}

interface ListedItem {
  key: string
  number: number
  clients: ListedClient[]
}

interface MockItem {
  key: string
  number: number
  state: string
  headSha: string | null
  clients: ListedClient[]
  reviews: ListedReview[]
}

interface ClientState {
  latestReview?: ListedReview | null
  suppressed: boolean
}

interface Coordinates {
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
  pullRequestId: number
}

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
const stateKey = (clientId: string, repositoryId: string, number: number) => `${clientId}|${repositoryId.toLowerCase()}|${number}`

let started = 0

// Every review that the mock UI started, by job id. A later start replaces the latest review of the client, so the
// earlier reviews are kept here for the job view and the Reviews tab.
const startedReviews = new Map<string, { key: string; review: ListedReview }>()

// Every review that a stop ended, by job id, with its stopped status. A later start replaces the latest review of the
// client, so a stopped review of the mock data keeps its status here.
const stoppedReviews = new Map<string, { key: string; review: ListedReview }>()

// The fixture is built once, when the module loads. Its submission times are relative to the time of the build, so a
// review that the mock UI starts later stays newer than every review of the fixture.
const FIXTURE_ITEMS: MockItem[] = buildMockPullRequests()

// Umbrella Corp stopped the review of #39, so its automatic reviews of #39 are paused.
const STOPPED_FIXTURE: ListedReview = { jobId: 'job-hub-6', clientId: '3', status: 'stopped', submittedAt: minutesAgo(30), headSha: 'beefcabdc49cb31c3a555e3a2588251086f81b92' }
const states = new Map<string, ClientState>([
  [stateKey('3', '7', 39), { latestReview: STOPPED_FIXTURE, suppressed: true }],
])
stoppedReviews.set(STOPPED_FIXTURE.jobId, { key: stateKey('3', '7', 39), review: STOPPED_FIXTURE })

const UNFINISHED = new Set(['pending', 'processing', 'budgetHeld', 'budgetExceeded', 'admissionHeld'])

// The statuses of a review that changes its status without an action of a user. A review held by a budget waits for an
// administrator.
const RUNNING = new Set(['pending', 'processing', 'admissionHeld'])

const newest = (reviews: ListedReview[]) =>
  reviews.reduce<ListedReview | null>((latest, review) => (!latest || review.submittedAt > latest.submittedAt ? review : latest), null)

// The latest review of a client: the one that the mock UI started or stopped, otherwise the newest review job of the
// client in the mock data.
function clientReview(key: string, number: number, client: ListedClient): ListedReview | null {
  const state = states.get(stateKey(client.clientId, client.repositoryId, number))
  if (state?.latestReview !== undefined) return state.latestReview
  const item = FIXTURE_ITEMS.find((candidate) => candidate.key === key)
  return newest((item?.reviews ?? []).filter((review) => review.clientId === client.clientId))
}

// Every review of a client on a pull request, with the status of its last start or stop: the review jobs of the mock
// data and the reviews that the mock UI started.
function clientReviews(key: string, number: number, client: ListedClient): ListedReview[] {
  const clientKey = stateKey(client.clientId, client.repositoryId, number)
  const item = FIXTURE_ITEMS.find((candidate) => candidate.key === key)
  const fixture = (item?.reviews ?? [])
    .filter((review) => review.clientId === client.clientId)
    .map((review) => stoppedReviews.get(review.jobId)?.review ?? review)
  const started = [...startedReviews.values()].filter((entry) => entry.key === clientKey).map((entry) => entry.review)
  return [...fixture, ...started]
}

// Whether reviews of a client on a pull request have not finished, over every review of the client and not only the
// latest one, as the API reports it.
function activityOf(key: string, number: number, client: ListedClient) {
  const reviews = clientReviews(key, number, client)
  return {
    hasActiveReview: reviews.some((review) => UNFINISHED.has(review.status)),
    hasRunningReview: reviews.some((review) => RUNNING.has(review.status)),
  }
}

/**
 * Adds the latest review, the unfinished reviews and the pause of automatic reviews of each client to the items of a
 * mock list.
 */
export function withMockPullRequestActions<L extends { items: ListedItem[] }>(list: L): L {
  return {
    ...list,
    items: list.items.map((item) => {
      const clients = item.clients.map((client) => ({
        ...client,
        latestReview: clientReview(item.key, item.number, client),
        automaticReviewsSuppressed: states.get(stateKey(client.clientId, client.repositoryId, item.number))?.suppressed ?? false,
        ...activityOf(item.key, item.number, client),
      }))
      const latestReview = newest(clients.map((client) => client.latestReview).filter((review): review is ListedReview => review !== null))
      return { ...item, clients, latestReview }
    }),
  }
}

// The review that the mock UI started under this job id, with the status of its last start or stop.
function startedReview(jobId: string): ListedReview | null {
  return startedReviews.get(jobId)?.review ?? null
}

/**
 * The review actions of the mock UI on a pull request in a client: the reviews it started, with their current status,
 * and the reviews a stop ended, whose stopped status replaces the status of the same job in the mock data.
 */
export function mockReviewActionsOf(clientId: string, repositoryId: string, number: number): { started: ListedReview[]; stopped: ListedReview[] } {
  const key = stateKey(clientId, repositoryId, number)
  const of = (reviews: Map<string, { key: string; review: ListedReview }>) =>
    [...reviews.values()].filter((entry) => entry.key === key).map((entry) => entry.review)
  return { started: of(startedReviews), stopped: of(stoppedReviews) }
}

function find(clientId: string, body: Coordinates): { item: MockItem; client: ListedClient } | null {
  for (const item of FIXTURE_ITEMS) {
    if (item.number !== body.pullRequestId) continue
    const client = item.clients.find((candidate) =>
      candidate.clientId === clientId && candidate.repositoryId.toLowerCase() === body.repositoryId.toLowerCase())
    if (client) return { item, client }
  }
  return null
}

const COORDINATES_REQUIRED = 'providerScopePath, providerProjectKey, repositoryId and pullRequestId are required.'

const isFilledString = (value: unknown): value is string => typeof value === 'string' && value.trim().length > 0

// Reads the coordinates of a request body. A body that is not a JSON object, a coordinate that is missing or not a
// string, and a pull request number that is not a positive integer give null, which the handlers answer with 400.
async function readCoordinates(request: Request): Promise<Coordinates | null> {
  const body: unknown = await request.json().catch(() => null)
  if (body === null || typeof body !== 'object' || Array.isArray(body)) return null
  const { providerScopePath, providerProjectKey, repositoryId, pullRequestId } = body as Record<string, unknown>
  if (!isFilledString(providerScopePath) || !isFilledString(providerProjectKey) || !isFilledString(repositoryId)) return null
  if (typeof pullRequestId !== 'number' || !Number.isInteger(pullRequestId) || pullRequestId <= 0) return null
  return { providerScopePath, providerProjectKey, repositoryId, pullRequestId }
}

// The handlers come before the general mock handlers. For a job id that the mock UI did not start, the job handlers
// return nothing, and MSW answers with the next matching handler.
export function pullRequestActionHandlers(base: string) {
  return [
    http.get(`${base}/jobs/:id`, async ({ params }) => {
      const review = startedReview(String(params.id))
      if (!review) return undefined
      await delay(150)
      return HttpResponse.json({
        id: review.jobId,
        clientId: review.clientId,
        status: review.status,
        submittedAt: review.submittedAt,
        processingStartedAt: null,
        completedAt: review.completedAt ?? null,
        totalInputTokens: 0,
        totalOutputTokens: 0,
        errorMessage: null,
        aiModel: null,
        reviewTemperature: null,
        tokenBreakdown: [],
        breakdownConsistent: true,
        filesReviewed: 0,
        filesInScope: null,
      })
    }),

    // A started review has run no pass yet and has no result.
    http.get(`${base}/jobs/:id/protocol`, async ({ params }) => {
      if (!startedReview(String(params.id))) return undefined
      await delay(150)
      return HttpResponse.json([])
    }),

    http.get(`${base}/jobs/:id/result`, async ({ params }) => {
      if (!startedReview(String(params.id))) return undefined
      await delay(150)
      return new HttpResponse(null, { status: 404 })
    }),

    http.post(`${base}/clients/:clientId/reviewing/jobs/by-coordinates/stop`, async ({ params, request }) => {
      await delay(200)
      const body = await readCoordinates(request)
      if (!body) {
        return HttpResponse.json({ error: COORDINATES_REQUIRED }, { status: 400 })
      }
      const clientId = String(params.clientId)
      const found = find(clientId, body)
      const key = stateKey(clientId, body.repositoryId, body.pullRequestId)
      // The stop ends every unfinished review of the pull request in the client, also an older one when the latest
      // review has finished.
      const review = found ? clientReview(found.item.key, found.item.number, found.client) : null
      const running = found ? clientReviews(found.item.key, found.item.number, found.client).filter((candidate) => UNFINISHED.has(candidate.status)) : []
      const stoppedAt = new Date().toISOString()
      const stopped = running.map((candidate) => ({ ...candidate, status: 'stopped', completedAt: stoppedAt }))
      states.set(key, {
        latestReview: stopped.find((candidate) => candidate.jobId === review?.jobId) ?? states.get(key)?.latestReview,
        suppressed: true,
      })
      for (const entry of stopped) {
        stoppedReviews.set(entry.jobId, { key, review: entry })
        if (startedReviews.has(entry.jobId)) startedReviews.set(entry.jobId, { key, review: entry })
      }
      return HttpResponse.json({ stoppedJobIds: running.map((candidate) => candidate.jobId), headSha: review?.headSha ?? found?.item.headSha ?? null })
    }),

    http.post(`${base}/clients/:clientId/reviewing/jobs/by-coordinates`, async ({ params, request }) => {
      await delay(300)
      const body = await readCoordinates(request)
      if (!body) {
        return HttpResponse.json({ error: COORDINATES_REQUIRED }, { status: 400 })
      }
      const clientId = String(params.clientId)
      const found = find(clientId, body)
      if (!found) {
        return HttpResponse.json(
          { outcome: 'notAuthorized', jobId: null, reason: 'No crawl configuration, webhook configuration or enabled scope of this client covers the supplied coordinates.' },
          { status: 403 })
      }
      const { item, client } = found
      if (item.state !== 'open' && item.state !== 'draft') {
        return HttpResponse.json(
          { outcome: 'notSubmittable', jobId: null, reason: `Pull request #${item.number} is ${item.state} and cannot be reviewed.` },
          { status: 409 })
      }
      const current = clientReview(item.key, item.number, client)
      if (current && UNFINISHED.has(current.status) && current.headSha === item.headSha) {
        return HttpResponse.json(
          { outcome: 'duplicateActiveJob', jobId: current.jobId, reason: 'A review of this exact revision is already running.' },
          { status: 409 })
      }
      started += 1
      const review: ListedReview = {
        jobId: `job-hub-started-${started}`,
        clientId,
        status: 'pending',
        submittedAt: new Date().toISOString(),
        headSha: item.headSha,
      }
      const key = stateKey(clientId, client.repositoryId, item.number)
      states.set(key, { latestReview: review, suppressed: false })
      startedReviews.set(review.jobId, { key, review })
      return HttpResponse.json({ outcome: 'submitted', jobId: review.jobId, reason: null }, { status: 202 })
    }),
  ]
}
