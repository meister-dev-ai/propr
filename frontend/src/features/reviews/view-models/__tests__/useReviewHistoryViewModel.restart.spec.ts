// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises } from '@vue/test-utils'
import type { components } from '@/types'

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: () => true,
  }),
}))

import { useReviewHistoryViewModel } from '@/features/reviews/view-models/useReviewHistoryViewModel'

type JobListItem = components['schemas']['JobListItem']
type PullRequestHistoryResponse = components['schemas']['PullRequestHistoryResponse']

/** Wraps job rows into the single server-grouped pull request they belong to. */
function historyPage(items: JobListItem[], total = 1): PullRequestHistoryResponse {
  const first = items[0]
  return {
    total,
    items: items.length === 0 ? [] : [{
      providerScopePath: first.providerScopePath ?? 'https://dev.azure.com/org',
      providerProjectKey: first.providerProjectKey ?? 'proj',
      repositoryId: first.repositoryId ?? 'repo-1',
      pullRequestId: first.pullRequestId ?? 42,
      clientId: first.clientId ?? 'client-1',
      prTitle: first.prTitle ?? null,
      prRepositoryName: first.prRepositoryName ?? null,
      prSourceBranch: first.prSourceBranch ?? null,
      prTargetBranch: first.prTargetBranch ?? null,
      latestActivityAt: first.submittedAt ?? '2026-05-01T10:00:00Z',
      totalInputTokens: 0,
      totalOutputTokens: 0,
      totalEstimatedCostUsd: null,
      costIsApproximate: false,
      jobs: items,
    }],
  } as PullRequestHistoryResponse
}


function failedItem(overrides: Partial<JobListItem> = {}): JobListItem {
  return {
    id: 'job-1',
    clientId: 'client-1',
    providerScopePath: 'https://dev.azure.com/org',
    providerProjectKey: 'proj',
    repositoryId: 'repo-1',
    pullRequestId: 42,
    iterationId: 7,
    status: 'failed',
    submittedAt: '2026-06-18T00:00:00Z',
    errorMessage: 'boom',
    ...overrides,
  } as JobListItem
}

describe('useReviewHistoryViewModel restart action', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('calls restart for a failed job and reloads', async () => {
    const item = failedItem()
    const restartJob = vi.fn().mockResolvedValue(undefined)
    const listJobs = vi.fn().mockResolvedValue({ items: [item] })

    const vm = useReviewHistoryViewModel({
      autoLoad: false,
      reviewHistoryService: {
        listPullRequestHistory: listJobs,
        restartJob,
      },
    })

    await vm.refresh()
    expect(listJobs).toHaveBeenCalledTimes(1)

    await vm.restartJob(item)
    await flushPromises()

    expect(restartJob).toHaveBeenCalledWith('job-1')
    expect(listJobs).toHaveBeenCalledTimes(2) // reloaded after restart
    expect(vm.restartingJobs.value.has('job-1')).toBe(false)
    expect(vm.restartError.value).toBe('')
  })

  // A soft cap holds a review before it starts and a hard cap stops one part-way. Both are resumed by
  // restarting once budget is freed, which the server accepts and what the button offers.
  it.each(['budgetHeld', 'budgetExceeded'])('restarts a %s job', async (status) => {
    const item = failedItem({ status } as Partial<JobListItem>)
    const restartJob = vi.fn().mockResolvedValue(undefined)

    const vm = useReviewHistoryViewModel({
      autoLoad: false,
      reviewHistoryService: {
        listPullRequestHistory: vi.fn().mockResolvedValue(historyPage([item])),
        restartJob,
      },
    })

    expect(vm.isRestartable(item)).toBe(true)

    await vm.restartJob(item)
    await flushPromises()

    expect(restartJob).toHaveBeenCalledWith('job-1')
    expect(vm.restartError.value).toBe('')
  })

  it('does not restart a non-failed job', async () => {
    const restartJob = vi.fn().mockResolvedValue(undefined)
    const vm = useReviewHistoryViewModel({
      autoLoad: false,
      reviewHistoryService: {
        listPullRequestHistory: vi.fn().mockResolvedValue(historyPage([])),
        restartJob,
      },
    })

    const completed = failedItem({ status: 'completed' })
    expect(vm.isRestartable(completed)).toBe(false)

    await vm.restartJob(completed)

    expect(restartJob).not.toHaveBeenCalled()
  })

  it('surfaces an error message when restart fails', async () => {
    const item = failedItem()
    const restartJob = vi.fn().mockRejectedValue(new Error('Only failed review jobs can be restarted.'))
    const vm = useReviewHistoryViewModel({
      autoLoad: false,
      reviewHistoryService: {
        listPullRequestHistory: vi.fn().mockResolvedValue(historyPage([item])),
        restartJob,
      },
    })

    await vm.restartJob(item)
    await flushPromises()

    expect(vm.restartError.value).toBe('Only failed review jobs can be restarted.')
    expect(vm.restartingJobs.value.has('job-1')).toBe(false)
  })
})
