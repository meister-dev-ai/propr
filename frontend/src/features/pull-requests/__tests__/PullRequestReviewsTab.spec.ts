// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { PullRequestViewReviews, PullRequestViewThreadPass } from '@/services/pullRequestViewService'

const listReviews = vi.fn()
const restartJob = vi.fn()
const roles = new Map<string, number>()

vi.mock('@/services/pullRequestViewService', () => ({
  listPullRequestViewReviews: (...args: unknown[]) => listReviews(...args),
}))

vi.mock('@/services/jobsService', () => ({
  restartJob: (...args: unknown[]) => restartJob(...args),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: (clientId: string, minRole: number) => (roles.get(clientId) ?? -99) >= minRole,
  }),
}))

import PullRequestReviewsTab from '@/features/pull-requests/components/PullRequestReviewsTab.vue'

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }

function reviews(overrides: Partial<PullRequestViewReviews> = {}): PullRequestViewReviews {
  return {
    clients: [{ clientId: 'client-a', clientName: 'Acme Corp' }],
    totalJobs: 1,
    totalInputTokens: 1200,
    totalOutputTokens: 300,
    aggregatedTokenBreakdown: [],
    breakdownConsistent: true,
    totalEstimatedCostUsd: 0.5,
    costIsApproximate: false,
    page: 1,
    pageSize: 20,
    jobs: [{
      clientId: 'client-a',
      jobId: 'job-a',
      status: 'completed',
      submittedAt: '2026-12-04T10:00:00Z',
      completedAt: '2026-12-04T10:05:00Z',
      findingCount: 2,
      totalInputTokens: 1200,
      totalOutputTokens: 300,
      tokenBreakdown: [],
      totalEstimatedCostUsd: 0.5,
      costIsApproximate: false,
      hasProtocol: true,
    }],
    threadPasses: [],
    totalThreadPasses: 0,
    threadPassTotalEstimatedCostUsd: null,
    threadPassCostIsApproximate: false,
    memories: {
      clientId: 'client-a',
      originatedMemoryCount: 0,
      originatedMemories: [],
      contributedMemoryCount: 0,
      contributedMemories: [],
      contributionsLimitedToNewestJobs: null,
    },
    ...overrides,
  }
}

function pass(overrides: Partial<PullRequestViewThreadPass> = {}): PullRequestViewThreadPass {
  return {
    clientId: 'client-a',
    threadPassId: 'pass-1',
    status: 'completed',
    createdAt: '2026-12-04T10:00:00Z',
    completedAt: '2026-12-04T10:01:00Z',
    threadCount: 3,
    totalInputTokens: 2400,
    totalOutputTokens: 300,
    totalEstimatedCostUsd: 0.75,
    costIsApproximate: false,
    errorMessage: null,
    budgetBlockCapKind: null,
    budgetBlockThresholdUsd: null,
    budgetBlockSpentUsd: null,
    hasProtocol: true,
    ...overrides,
  }
}

async function mountTab(clientId = 'client-a', clientName = 'Acme Corp') {
  const wrapper = mount(PullRequestReviewsTab, {
    props: { identity, clientId, clientName },
    global: {
      stubs: {
        RouterLink: { props: ['to'], template: '<a class="router-link" :data-to="JSON.stringify(to)"><slot /></a>' },
        TokenBreakdownTable: { template: '<div />' },
      },
    },
  })
  await flushPromises()
  return wrapper
}

describe('PullRequestReviewsTab', () => {
  beforeEach(() => {
    listReviews.mockReset()
    restartJob.mockReset()
    roles.clear()
    roles.set('client-a', 0)
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('reads the reviews again when the tab is opened again', async () => {
    listReviews.mockResolvedValue(reviews())
    const wrapper = await mountTab()

    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()

    expect(listReviews).toHaveBeenCalledTimes(2)
  })

  // A running review is read again every 10 seconds while the tab is shown. A hidden tab and an unmounted tab read
  // nothing, and a tab without a running review reads nothing by itself.
  it('reads the reviews again while a review runs and the tab is shown', async () => {
    vi.useFakeTimers()
    const running = reviews({ jobs: [{ ...reviews().jobs[0]!, status: 'processing', completedAt: null }] })
    listReviews.mockResolvedValue(running)
    const wrapper = await mountTab()

    await vi.advanceTimersByTimeAsync(10_000)
    expect(listReviews).toHaveBeenCalledTimes(2)

    await wrapper.setProps({ active: false })
    await vi.advanceTimersByTimeAsync(30_000)
    expect(listReviews).toHaveBeenCalledTimes(2)

    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(listReviews).toHaveBeenCalledTimes(3)
    listReviews.mockResolvedValue(reviews())
    await vi.advanceTimersByTimeAsync(10_000)
    expect(listReviews).toHaveBeenCalledTimes(4)
    await vi.advanceTimersByTimeAsync(60_000)
    expect(listReviews).toHaveBeenCalledTimes(4)

    listReviews.mockResolvedValue(running)
    await wrapper.setProps({ refreshKey: 1 })
    await flushPromises()
    wrapper.unmount()
    await vi.advanceTimersByTimeAsync(30_000)
    expect(listReviews).toHaveBeenCalledTimes(5)
  })

  it('reads the reviews again while a thread pass runs', async () => {
    vi.useFakeTimers()
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass({ status: 'pending', completedAt: null })], totalThreadPasses: 1 }))
    await mountTab()

    await vi.advanceTimersByTimeAsync(10_000)

    expect(listReviews).toHaveBeenCalledTimes(2)
  })

  it('reads the reviews of the pull request with the memory records of the selected client', async () => {
    listReviews.mockResolvedValue(reviews())
    const wrapper = await mountTab()

    expect(listReviews).toHaveBeenCalledWith(identity, { clientId: 'client-a', page: 1, pageSize: 20 })
    expect(wrapper.get('[data-testid="pr-reviews-total"]').text()).toBe('1')
    expect(wrapper.findAll('[data-testid="pr-review-job-client"]')).toHaveLength(0)
    expect(wrapper.text()).toContain('2 findings')
  })

  it('shows the client of each job when the jobs of two clients are listed', async () => {
    listReviews.mockResolvedValue(reviews({
      clients: [{ clientId: 'client-a', clientName: 'Acme Corp' }, { clientId: 'client-b', clientName: 'Umbrella Corp' }],
      totalJobs: 2,
      jobs: [
        { ...reviews().jobs[0]!, clientId: 'client-b', jobId: 'job-b', submittedAt: '2026-12-04T11:00:00Z' },
        reviews().jobs[0]!,
      ],
    }))
    const wrapper = await mountTab()

    expect(wrapper.findAll('[data-testid="pr-review-job-client"]').map((cell) => cell.text())).toEqual(['Umbrella Corp', 'Acme Corp'])
    expect(wrapper.text()).toContain('The memory records belong to Acme Corp.')
    const links = wrapper.findAll('[data-testid="pr-review-job"] .router-link').map((link) => JSON.parse(link.attributes('data-to')!))
    expect(links).toEqual([
      { name: 'job-protocol', params: { id: 'job-b' }, query: { clientId: 'client-b' } },
      { name: 'job-protocol', params: { id: 'job-a' }, query: { clientId: 'client-a' } },
    ])
  })

  // Only Umbrella Corp has reviewed the pull request, while Acme Corp is selected. The jobs carry the name of their
  // client, and the memory records name the selected client.
  it('names the client of the jobs when only another client has reviewed the pull request', async () => {
    listReviews.mockResolvedValue(reviews({
      clients: [{ clientId: 'client-b', clientName: 'Umbrella Corp' }],
      jobs: [{ ...reviews().jobs[0]!, clientId: 'client-b', jobId: 'job-b' }],
      threadPasses: [pass({ clientId: 'client-b', threadPassId: 'pass-b' })],
      totalThreadPasses: 1,
    }))
    const wrapper = await mountTab()

    expect(wrapper.findAll('[data-testid="pr-review-job-client"]').map((cell) => cell.text())).toEqual(['Umbrella Corp'])
    expect(wrapper.get('.thread-pass-row .client-cell').text()).toBe('Umbrella Corp')
    expect(wrapper.text()).toContain('The jobs and thread passes of Umbrella Corp are listed. The memory records belong to Acme Corp.')
    expect(wrapper.get('[data-testid="pr-reviews-memory-client"]').text()).toBe('The memory records of Acme Corp.')
  })

  it('pages through the jobs', async () => {
    listReviews.mockResolvedValue(reviews({ totalJobs: 45 }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="pr-reviews-pager"]').text()).toContain('Page 1 of 3')
    await wrapper.findAll('[data-testid="pr-reviews-pager"] button')[1]!.trigger('click')
    await flushPromises()
    expect(listReviews).toHaveBeenLastCalledWith(identity, { clientId: 'client-a', page: 2, pageSize: 20 })
  })

  it('lists what each thread pass handled and spent, and links to its trace', async () => {
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass()], totalThreadPasses: 1, threadPassTotalEstimatedCostUsd: 0.75 }))
    const wrapper = await mountTab()

    const row = wrapper.get('.thread-pass-row')
    expect(row.text()).toContain('3 thread(s)')
    expect(row.text()).toContain('$0.75')
    expect(JSON.parse(row.get('.router-link').attributes('data-to')!)).toEqual({
      name: 'job-protocol',
      params: { id: 'pass-1' },
      query: { clientId: 'client-a' },
    })
    expect(wrapper.find('[data-testid="pr-reviews-older-passes"]').exists()).toBe(false)
  })

  // The job cost and the thread pass cost are separate figures. Each is approximate when part of its spend had no
  // price, and unknown when none of it had one.
  it('shows the cost of the thread passes beside the cost of the jobs', async () => {
    listReviews.mockResolvedValue(reviews({
      threadPasses: [pass()],
      totalThreadPasses: 1,
      threadPassTotalEstimatedCostUsd: 1.25,
      threadPassCostIsApproximate: true,
    }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="pr-reviews-job-cost"]').text()).toBe('$0.50')
    expect(wrapper.get('[data-testid="pr-reviews-thread-pass-cost"]').text()).toBe('≈$1.25')

    listReviews.mockResolvedValue(reviews({ totalEstimatedCostUsd: null, threadPasses: [pass()], totalThreadPasses: 1 }))
    const unknown = await mountTab()
    expect(unknown.get('[data-testid="pr-reviews-job-cost"]').text()).toBe('—')
    expect(unknown.get('[data-testid="pr-reviews-thread-pass-cost"]').text()).toBe('—')

    listReviews.mockResolvedValue(reviews())
    const withoutPasses = await mountTab()
    expect(withoutPasses.find('[data-testid="pr-reviews-thread-pass-cost"]').exists()).toBe(false)
  })

  it('says how many older thread passes it does not list', async () => {
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass(), pass({ threadPassId: 'pass-2' })], totalThreadPasses: 75 }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="pr-reviews-older-passes"]').text()).toBe(
      '73 older thread passes are not listed. The thread pass cost includes them.')
  })

  // A failed page change leaves the jobs on screen with the pager on the shown page, and the retry reads the
  // requested page again.
  it('keeps a retry and the pager when a read fails', async () => {
    listReviews.mockResolvedValueOnce(reviews({ totalJobs: 45 }))
    const wrapper = await mountTab()
    listReviews.mockRejectedValueOnce(new Error('The server is unavailable.'))

    await wrapper.findAll('[data-testid="pr-reviews-pager"] button')[1]!.trigger('click')
    await flushPromises()

    expect(wrapper.text()).toContain('The server is unavailable.')
    expect(wrapper.get('[data-testid="pr-reviews-pager"]').text()).toContain('Page 1 of 3')
    expect(wrapper.findAll('[data-testid="pr-review-job"]')).toHaveLength(1)

    listReviews.mockResolvedValueOnce(reviews({ totalJobs: 45 }))
    await wrapper.get('[data-testid="pr-reviews-retry"]').trigger('click')
    await flushPromises()

    expect(listReviews).toHaveBeenLastCalledWith(identity, { clientId: 'client-a', page: 2, pageSize: 20 })
    expect(wrapper.find('[data-testid="pr-reviews-retry"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pr-reviews-pager"]').text()).toContain('Page 2 of 3')
  })

  // Page 1 lists a running review, and page 2 fails to load. The poll waits, so the error and the retry for page 2 stay
  // until the user retries.
  it('keeps the retry of a failed page while page 1 lists a running review', async () => {
    vi.useFakeTimers()
    const running = reviews({ totalJobs: 45, jobs: [{ ...reviews().jobs[0]!, status: 'processing', completedAt: null }] })
    listReviews.mockResolvedValue(running)
    const wrapper = await mountTab()
    listReviews.mockRejectedValueOnce(new Error('The server is unavailable.'))

    await wrapper.findAll('[data-testid="pr-reviews-pager"] button')[1]!.trigger('click')
    await flushPromises()
    await vi.advanceTimersByTimeAsync(30_000)

    expect(listReviews).toHaveBeenCalledTimes(2)
    expect(wrapper.text()).toContain('The server is unavailable.')

    await wrapper.get('[data-testid="pr-reviews-retry"]').trigger('click')
    await flushPromises()

    expect(listReviews).toHaveBeenLastCalledWith(identity, { clientId: 'client-a', page: 2, pageSize: 20 })
    expect(wrapper.get('[data-testid="pr-reviews-pager"]').text()).toContain('Page 2 of 3')
  })

  it('offers a retry when the first read fails', async () => {
    listReviews.mockRejectedValueOnce(new Error('The server is unavailable.'))
    const wrapper = await mountTab()
    listReviews.mockResolvedValueOnce(reviews())

    await wrapper.get('[data-testid="pr-reviews-retry"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="pr-reviews-total"]').text()).toBe('1')
  })

  // The user may start reviews in Acme Corp and only read Umbrella Corp, so only the pass of Acme Corp offers a restart.
  it('checks the restart permission in the client of each thread pass', async () => {
    roles.set('client-b', -1)
    listReviews.mockResolvedValue(reviews({
      clients: [{ clientId: 'client-a', clientName: 'Acme Corp' }, { clientId: 'client-b', clientName: 'Umbrella Corp' }],
      threadPasses: [pass({ status: 'failed' }), pass({ clientId: 'client-b', threadPassId: 'pass-b', status: 'failed' })],
      totalThreadPasses: 2,
    }))
    const wrapper = await mountTab()

    const rows = wrapper.findAll('.thread-pass-row')
    expect(rows.map((row) => row.findAll('button').some((button) => button.text().startsWith('Restart')))).toEqual([true, false])
  })

  it('offers a restart for a budget-held pass and reads the reviews again once it is queued', async () => {
    listReviews.mockResolvedValue(reviews({
      threadPasses: [pass({ status: 'budgetHeld', completedAt: null, threadCount: 0, budgetBlockCapKind: 'soft', budgetBlockThresholdUsd: 5, budgetBlockSpentUsd: 6 })],
    }))
    restartJob.mockResolvedValue(undefined)
    const wrapper = await mountTab()

    expect(wrapper.text()).toContain('Budget held')
    expect(wrapper.text()).toContain('Stopped at $6.00 of a $5.00 cap. Restart it after freeing budget.')
    await wrapper.findAll('button').find((button) => button.text().startsWith('Restart'))!.trigger('click')
    await flushPromises()

    expect(restartJob).toHaveBeenCalledWith('pass-1')
    expect(listReviews).toHaveBeenCalledTimes(2)
  })

  // A review that ended before its first file and a pass that failed before it evaluated a thread recorded no protocol,
  // so their rows link no job page and say that no protocol exists. A queued or running pass has no link yet.
  // A job that has not finished records its protocol once it reaches its first file, also when it is held for budget
  // or admission, so its row keeps the link.
  // A finished job without a protocol links to its job page as Details. That page shows the status, the reason for a
  // refusal and the restart action of a failed or refused job. A thread pass without a protocol has no page to link to.
  it('links a finished job without a protocol as Details, a pass without one not at all, and an unfinished job to its protocol', async () => {
    const job = reviews().jobs[0]!
    listReviews.mockResolvedValue(reviews({
      jobs: [
        { ...job, jobId: 'job-failed', status: 'failed', hasProtocol: false },
        { ...job, jobId: 'job-stopped', status: 'stopped', hasProtocol: false },
        { ...job, jobId: 'job-running', status: 'processing', completedAt: null, hasProtocol: false },
        { ...job, jobId: 'job-budget-held', status: 'budgetHeld', completedAt: null, hasProtocol: false },
        { ...job, jobId: 'job-budget-exceeded', status: 'budgetExceeded', completedAt: null, hasProtocol: false },
        { ...job, jobId: 'job-admission-held', status: 'admissionHeld', completedAt: null, hasProtocol: false },
        { ...job, jobId: 'job-recorded' },
      ],
      totalJobs: 7,
      threadPasses: [
        pass({ status: 'failed', errorMessage: 'The provider refused the thread list.', hasProtocol: false }),
        pass({ threadPassId: 'pass-running', status: 'processing', completedAt: null, hasProtocol: false }),
        pass({ threadPassId: 'pass-2' }),
      ],
      totalThreadPasses: 3,
    }))
    const wrapper = await mountTab()

    const jobs = wrapper.findAll('[data-testid="pr-review-job"]')
    for (const finished of jobs.slice(0, 2)) {
      expect(finished.findAll('.router-link').map((link) => link.text())).toEqual(['Details ↗'])
      expect(finished.get('[data-testid="pr-review-job-no-protocol"]').text()).toBe('No protocol')
      expect(finished.get('[data-testid="pr-review-job-no-protocol"]').attributes('title'))
        .toBe('ProPR recorded no protocol for this review, because the review ended before it reached its first file.')
    }
    expect(jobs.slice(0, 2).map((row) => JSON.parse(row.get('[data-testid="pr-review-job-details"]').attributes('data-to')!)))
      .toEqual([
        { name: 'job-protocol', params: { id: 'job-failed' }, query: { clientId: job.clientId } },
        { name: 'job-protocol', params: { id: 'job-stopped' }, query: { clientId: job.clientId } },
      ])
    expect(jobs.slice(2).map((row) => JSON.parse(row.get('.router-link').attributes('data-to')!).params.id))
      .toEqual(['job-running', 'job-budget-held', 'job-budget-exceeded', 'job-admission-held', 'job-recorded'])
    expect(jobs.slice(2).map((row) => row.get('.router-link').text())).toEqual(Array(5).fill('Protocol ↗'))
    expect(jobs.slice(2).some((row) => row.find('[data-testid="pr-review-job-no-protocol"]').exists())).toBe(false)
    const passes = wrapper.findAll('.thread-pass-row')
    expect(passes[0]!.find('.router-link').exists()).toBe(false)
    expect(passes[0]!.get('[data-testid="pr-reviews-thread-pass-no-protocol"]').text()).toBe('No protocol')
    expect(passes[1]!.find('.router-link').exists()).toBe(false)
    expect(passes[1]!.get('[data-testid="pr-reviews-thread-pass-no-protocol"]').text()).toBe('No protocol yet')
    expect(passes[1]!.get('[data-testid="pr-reviews-thread-pass-no-protocol"]').attributes('title'))
      .toBe('ProPR records the protocol of this thread pass when the pass evaluates its first thread.')
    expect(passes[2]!.find('[data-testid="pr-reviews-thread-pass-no-protocol"]').exists()).toBe(false)
    expect(JSON.parse(passes[2]!.get('.router-link').attributes('data-to')!).params.id).toBe('pass-2')
  })

  it('shows why a thread pass failed', async () => {
    listReviews.mockResolvedValue(reviews({
      threadPasses: [pass({ status: 'failed', errorMessage: 'The provider refused the thread list.' }), pass({ threadPassId: 'pass-2', errorMessage: null })],
      totalThreadPasses: 2,
    }))
    const wrapper = await mountTab()

    expect(wrapper.findAll('[data-testid="pr-reviews-thread-pass-error"]').map((note) => note.text())).toEqual(['The provider refused the thread list.'])
  })

  // The failure of a restart belongs to the pull request and the client it was started for. Another client clears it,
  // and a restart that fails after the client changed shows nothing.
  it('shows the failure of a restart only for the pull request and the client it was started for', async () => {
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass({ status: 'failed' })], totalThreadPasses: 1 }))
    restartJob.mockRejectedValueOnce(new Error('The restart was refused.'))
    const wrapper = await mountTab()
    const restart = () => wrapper.findAll('button').find((button) => /^Restart/.test(button.text()))!

    await restart().trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('The restart was refused.')

    await wrapper.setProps({ clientId: 'client-b', clientName: 'Umbrella Corp' })
    await flushPromises()
    expect(wrapper.text()).not.toContain('The restart was refused.')

    let refuse: (reason: Error) => void = () => {}
    restartJob.mockImplementationOnce(() => new Promise<void>((_, reject) => { refuse = reject }))
    roles.set('client-b', 0)
    await restart().trigger('click')
    await wrapper.setProps({ clientId: 'client-a', clientName: 'Acme Corp' })
    refuse(new Error('The late restart was refused.'))
    await flushPromises()

    expect(wrapper.text()).not.toContain('The late restart was refused.')
    expect(restart().attributes('disabled')).toBeUndefined()
  })

  it('states that the external memory records come from the newest reviews when the client has more', async () => {
    listReviews.mockResolvedValue(reviews({ memories: { ...reviews().memories!, contributionsLimitedToNewestJobs: 20 } }))
    const wrapper = await mountTab()

    await wrapper.findAll('.tab-btn').find((button) => button.text().startsWith('Contributing External'))!.trigger('click')

    expect(wrapper.get('[data-testid="pr-reviews-contribution-limit"]').text())
      .toBe('The external memory records come from the newest 20 reviews of Acme Corp. Older reviews are not included.')
  })

  // An amount below one cent would read $0.00 with two decimals, so the total, the thread pass row and the budget
  // amounts show it as "< $0.01". Other amounts keep two decimals.
  it('shows a nonzero amount below one cent as less than one cent', async () => {
    listReviews.mockResolvedValue(reviews({
      totalEstimatedCostUsd: 0.001,
      threadPasses: [pass({ totalEstimatedCostUsd: 0.004 }), pass({
        threadPassId: 'pass-2',
        status: 'budgetHeld',
        completedAt: null,
        totalEstimatedCostUsd: 0,
        budgetBlockCapKind: 'soft',
        budgetBlockThresholdUsd: 0.005,
        budgetBlockSpentUsd: 0.006,
      })],
      totalThreadPasses: 2,
    }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="pr-reviews-job-cost"]').text()).toBe('< $0.01')
    const rows = wrapper.findAll('.thread-pass-row')
    expect(rows[0]!.text()).toContain('< $0.01')
    expect(rows[1]!.text()).toContain('$0.00')
    expect(rows[1]!.text()).toContain('Stopped at < $0.01 of a < $0.01 cap. Restart it after freeing budget.')
  })

  // The answer lists the newest 50 originated records, and the count covers all 60, so the tab states that the table
  // shows part of them.
  it('states how many originated memory records the table shows of how many', async () => {
    const records = Array.from({ length: 50 }, (_, index) => ({
      memoryRecordId: `memory-${index}`,
      threadId: index,
      filePath: null,
      source: 'threadResolved',
      resolutionSummaryExcerpt: 'Resolved.',
      storedAt: '2026-12-04T10:00:00Z',
    }))
    listReviews.mockResolvedValue(reviews({
      memories: { ...reviews().memories!, originatedMemoryCount: 60, originatedMemories: records as never },
    }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="pr-reviews-originated-limit"]').text())
      .toBe('The table shows the newest 50 of 60 memory records that originated from this pull request.')
  })

  it('states no limit when the table shows every originated memory record', async () => {
    listReviews.mockResolvedValue(reviews())
    const wrapper = await mountTab()

    expect(wrapper.find('[data-testid="pr-reviews-originated-limit"]').exists()).toBe(false)
  })

  // One restart runs at a time, so every Restart button is disabled until the running restart has finished.
  it('disables every restart while one restart runs', async () => {
    listReviews.mockResolvedValue(reviews({
      threadPasses: [pass({ status: 'failed' }), pass({ threadPassId: 'pass-2', status: 'failed' })],
      totalThreadPasses: 2,
    }))
    let finish: () => void = () => {}
    restartJob.mockImplementation(() => new Promise<void>((resolve) => { finish = resolve }))
    const wrapper = await mountTab()
    const restarts = () => wrapper.findAll('button').filter((button) => /^Restart/.test(button.text()))

    await restarts()[0]!.trigger('click')

    expect(restarts().map((button) => button.attributes('disabled'))).toEqual(['', ''])
    finish()
    await flushPromises()
    expect(restarts().map((button) => button.attributes('disabled'))).toEqual([undefined, undefined])
  })

  it('offers no restart to a client viewer', async () => {
    roles.set('client-a', -1)
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass({ status: 'failed' })] }))
    const wrapper = await mountTab()

    expect(wrapper.findAll('button').some((button) => button.text().startsWith('Restart'))).toBe(false)
  })

  it('says the cap details are unavailable for a pass stopped by a cap nothing named', async () => {
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass({ status: 'budgetExceeded', budgetBlockCapKind: 'soft' })] }))
    const wrapper = await mountTab()

    expect(wrapper.text()).toContain('Budget exceeded')
    expect(wrapper.text()).toContain('the cap details are unavailable')
  })

  it('names a pass that ended having done nothing, and offers no restart for it', async () => {
    listReviews.mockResolvedValue(reviews({ threadPasses: [pass({ status: 'skipped', threadCount: 0 })] }))
    const wrapper = await mountTab()

    expect(wrapper.text()).toContain('Nothing to do')
    expect(wrapper.findAll('button').some((button) => button.text().startsWith('Restart'))).toBe(false)
  })

  it('says so when no thread pass and no job has run', async () => {
    listReviews.mockResolvedValue(reviews({ totalJobs: 0, jobs: [] }))
    const wrapper = await mountTab()

    expect(wrapper.text()).toContain('No thread passes have run for this pull request.')
    expect(wrapper.text()).toContain('No review jobs found for this pull request.')
  })
})
