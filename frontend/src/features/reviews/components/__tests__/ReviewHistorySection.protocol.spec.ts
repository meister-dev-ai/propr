// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { computed, ref } from 'vue'
import type { components } from '@/types'
import type { PrGroup } from '@/features/reviews/view-models/useReviewHistoryViewModel'

type JobListItem = components['schemas']['JobListItem']

const groups = ref<PrGroup[]>([])

vi.mock('vue-router', () => ({
  RouterLink: { props: ['to'], template: '<a class="router-link" :data-to="JSON.stringify(to)"><slot /></a>' },
}))

vi.mock('@/features/reviews/view-models/useReviewHistoryViewModel', () => ({
  useReviewHistoryViewModel: () => ({
    loading: ref(false),
    error: ref(''),
    groups,
    expandedGroups: ref(new Set<string>()),
    currentPage: ref(1),
    totalGroups: ref(1),
    isSummaryModalOpen: ref(false),
    selectedSummary: ref(''),
    summaryLoading: ref(false),
    itemsVisibleDefault: 10,
    totalPages: computed(() => 1),
    paginatedGroups: computed(() => groups.value),
    openSummaryModal: vi.fn(),
    toggleGroupExpanded: vi.fn(),
    nextPage: vi.fn(),
    previousPage: vi.fn(),
    refresh: vi.fn(),
    visibleItems: (group: { items: JobListItem[] }) => group.items,
    canInspectClient: () => true,
    canStartReviews: () => false,
    canManageClient: () => false,
    isRestartable: () => false,
    restartingJobs: ref(new Set<string>()),
    restartError: ref(''),
    restartJob: vi.fn(),
    stoppingJobs: ref(new Set<string>()),
    stopError: ref(''),
    stopJob: vi.fn(),
    blockingPrs: ref(new Set<string>()),
    blockError: ref(''),
    isPrBlocked: () => false,
    toggleBlockPr: vi.fn(),
  }),
}))

import ReviewHistorySection from '@/features/reviews/components/ReviewHistorySection.vue'

function job(id: string, status: JobListItem['status'], hasProtocol: boolean): JobListItem {
  return {
    id,
    clientId: 'client-1',
    providerScopePath: 'https://dev.azure.com/org',
    providerProjectKey: 'proj',
    repositoryId: 'repo-1',
    pullRequestId: 42,
    iterationId: 1,
    status,
    submittedAt: '2026-07-15T10:00:00Z',
    completedAt: status === 'pending' || status === 'budgetHeld' || status === 'admissionHeld' ? null : '2026-07-15T11:00:00Z',
    hasResultSummary: false,
    errorMessage: status === 'failed' ? 'The token of the connection expired.' : null,
    hasProtocol,
  }
}

function render(items: JobListItem[]) {
  groups.value = [
    {
      key: 'group-1',
      pullRequestId: 42,
      providerScopePath: 'https://dev.azure.com/org',
      providerProjectKey: 'proj',
      repositoryId: 'repo-1',
      prTitle: 'A pull request',
      prRepositoryName: 'repo',
      prSourceBranch: 'feature',
      prTargetBranch: 'main',
      prUrl: null,
      latestActivityAt: '2026-07-15T10:00:00Z',
      totalInTokens: 0,
      totalOutTokens: 0,
      totalEstimatedCostUsd: null,
      costIsApproximate: false,
      clientId: 'client-1',
      contentWithheld: false,
      items,
    },
  ]

  return mount(ReviewHistorySection, {
    global: {
      stubs: {
        ModalDialog: { template: '<div />' },
        OverflowMenu: { template: '<div />' },
        ProgressOrb: { template: '<div />' },
      },
    },
  })
}

describe('ReviewHistorySection protocol links', () => {
  // A review that failed before its first file recorded no protocol, so its row reports that no protocol exists and
  // links its job page as Details. That page shows the status, the reason for a refusal and the restart action of a
  // failed or refused review. A queued or held review without protocol rows keeps the protocol link, because the job
  // page shows the rows as soon as the review records them.
  it('links a finished review without a protocol as Details, and a queued or held review to its protocol', () => {
    const wrapper = render([
      job('job-failed', 'failed', false),
      job('job-refused', 'admissionRefused', false),
      job('job-queued', 'pending', false),
      job('job-budget-held', 'budgetHeld', false),
      job('job-admission-held', 'admissionHeld', false),
      job('job-done', 'completed', true),
    ])

    const jobPages = wrapper.findAll('.router-link')
      .map((link) => ({ label: link.text(), to: JSON.parse(link.attributes('data-to')!) as { name?: string; params?: { id: string } } }))
      .filter((link) => link.to.name === 'job-protocol')
    expect(jobPages.map((link) => [link.label, link.to.params?.id])).toEqual([
      ['Details ↗', 'job-failed'],
      ['Details ↗', 'job-refused'],
      ['Protocol ↗', 'job-queued'],
      ['Protocol ↗', 'job-budget-held'],
      ['Protocol ↗', 'job-admission-held'],
      ['Protocol ↗', 'job-done'],
    ])
    const missing = wrapper.findAll('[data-testid="review-history-no-protocol"]')
    expect(missing.map((label) => label.text())).toEqual(['No protocol', 'No protocol'])
    expect(missing[0]!.attributes('title')).toBe('ProPR recorded no protocol for this review, because the review ended before it reached its first file.')
  })
})
