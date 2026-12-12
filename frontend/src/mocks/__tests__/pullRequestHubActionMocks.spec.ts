// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { pullRequestActionHandlers } from '@/mocks/pullRequestHubActionMocks'

const BASE = 'http://mock.test/api'
const handlers = pullRequestActionHandlers(BASE)

// Umbrella Corp reaches #39 of the Forgejo repository 7 in the mock data.
const COORDINATES = { providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', pullRequestId: 39 }

function post(path: string, body: string) {
  return getResponse(handlers, new Request(`${BASE}/clients/3/reviewing/jobs/${path}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body,
  }))
}

describe('pull request action mocks', () => {
  it.each(['by-coordinates', 'by-coordinates/stop'])('answers a request to %s with 400 when the body is null, not an object or not JSON', async (path) => {
    for (const body of ['null', '[]', '"text"', '{']) {
      const response = await post(path, body)
      expect(response?.status, body).toBe(400)
    }
  })

  it.each(['by-coordinates', 'by-coordinates/stop'])('answers a request to %s with 400 when a coordinate is not a string or the number is not a positive integer', async (path) => {
    const invalid = [
      { ...COORDINATES, providerScopePath: 7 },
      { ...COORDINATES, providerProjectKey: null },
      { ...COORDINATES, repositoryId: 7 },
      { ...COORDINATES, repositoryId: ' ' },
      { ...COORDINATES, pullRequestId: '39' },
      { ...COORDINATES, pullRequestId: 0 },
      { ...COORDINATES, pullRequestId: 1.5 },
    ]
    for (const body of invalid) {
      const response = await post(path, JSON.stringify(body))
      expect(response?.status, JSON.stringify(body)).toBe(400)
    }
  })

  it('accepts a stop with valid coordinates', async () => {
    const response = await post('by-coordinates/stop', JSON.stringify(COORDINATES))

    expect(response?.status).toBe(200)
  })

  // The review link of the list opens the job view of the started review, with its client and status.
  it('answers the job view of a started review, and leaves other jobs to the general mocks', async () => {
    const started = await post('by-coordinates', JSON.stringify(COORDINATES))
    expect(started?.status).toBe(202)
    const { jobId } = await started!.json() as { jobId: string }

    const job = await getResponse(handlers, new Request(`${BASE}/jobs/${jobId}`))
    expect(await job?.json()).toMatchObject({ id: jobId, clientId: '3', status: 'pending' })
    const protocol = await getResponse(handlers, new Request(`${BASE}/jobs/${jobId}/protocol`))
    expect(await protocol?.json()).toEqual([])

    expect(await getResponse(handlers, new Request(`${BASE}/jobs/job-124`))).toBeUndefined()
  })

  describe('with an older review that runs after the latest review has completed', () => {
    const OVERLAPPING_REVIEW_KEY = 'propr.mock.overlappingReview'
    const ACME = { clientId: '1', clientName: 'Acme Corp', providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7' }
    const SHOP_42 = { key: 'forgejo|https://git.example.com|7|42', number: 42, clients: [ACME] }

    afterEach(() => {
      localStorage.removeItem(OVERLAPPING_REVIEW_KEY)
      vi.resetModules()
    })

    // The switch adds the older review job-hub-overlap of acme/shop #42 in Acme Corp, and the mock data is read when the
    // module loads. The list reports the unfinished review beside the completed latest review, and a stop ends it.
    it('reports the unfinished review beside the latest review and stops it', async () => {
      localStorage.setItem(OVERLAPPING_REVIEW_KEY, 'true')
      vi.resetModules()
      const mocks = await import('@/mocks/pullRequestHubActionMocks')
      const client = () => mocks.withMockPullRequestActions({ items: [SHOP_42] }).items[0]!.clients[0] as unknown as {
        latestReview: { jobId: string; status: string } | null
        hasActiveReview: boolean
        hasRunningReview: boolean
      }

      const before = client()
      const stop = await getResponse(mocks.pullRequestActionHandlers(BASE), new Request(`${BASE}/clients/1/reviewing/jobs/by-coordinates/stop`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', pullRequestId: 42 }),
      }))
      const after = client()

      expect(before).toMatchObject({ latestReview: { jobId: 'job-hub-1', status: 'completed' }, hasActiveReview: true, hasRunningReview: true })
      expect(await stop?.json()).toMatchObject({ stoppedJobIds: ['job-hub-overlap'] })
      expect(after).toMatchObject({ latestReview: { jobId: 'job-hub-1', status: 'completed' }, hasActiveReview: false, hasRunningReview: false })
    })

    // The job page of job-hub-overlap reads the job detail and the protocol through the handlers of the PR view, which
    // come after the action handlers as in the mock UI. After the stop, both report the stopped status with the time of
    // the stop, as the row of the Reviews tab does, and not the five minutes after the submission of a finished job.
    it('reports the stopped review on its job page with the time of the stop', async () => {
      localStorage.setItem(OVERLAPPING_REVIEW_KEY, 'true')
      vi.resetModules()
      const actions = await import('@/mocks/pullRequestHubActionMocks')
      const view = await import('@/mocks/pullRequestViewMocks')
      const all = [...actions.pullRequestActionHandlers(BASE), ...view.pullRequestViewHandlers(BASE)]
      const read = async <T>(path: string, init?: RequestInit) => await (await getResponse(all, new Request(`${BASE}${path}`, init)))!.json() as T

      const stoppedFrom = new Date().toISOString()
      await read('/clients/1/reviewing/jobs/by-coordinates/stop', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', pullRequestId: 42 }),
      })
      const detail = await read<{ status: string; completedAt: string | null }>('/jobs/job-hub-overlap')
      const protocol = await read<{ outcome: string | null; completedAt: string | null }[]>('/jobs/job-hub-overlap/protocol')
      const reviews = await read<{ jobs: { jobId: string; completedAt: string | null }[] }>(
        '/pull-requests/view/reviews?provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=42&page=1&pageSize=20')

      expect(detail.status).toBe('stopped')
      expect(detail.completedAt).toEqual(expect.any(String))
      expect(detail.completedAt! >= stoppedFrom).toBe(true)
      expect(reviews.jobs.find((job) => job.jobId === 'job-hub-overlap')?.completedAt).toBe(detail.completedAt)
      expect(protocol.map((pass) => [pass.outcome, pass.completedAt])).toEqual([['Cancelled', detail.completedAt]])
    })
  })
})
