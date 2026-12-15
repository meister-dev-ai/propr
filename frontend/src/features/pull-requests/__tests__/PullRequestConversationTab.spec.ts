// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mount, type VueWrapper } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import PullRequestConversationTab from '@/features/pull-requests/components/PullRequestConversationTab.vue'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import type {
  PullRequestViewComment,
  PullRequestViewConversation,
  PullRequestViewOverview,
  PullRequestViewThread,
} from '@/services/pullRequestViewService'

const BADGES = '![Severity: Warning](https://img.shields.io/badge/Severity-Warning-64748b?style=flat-square) '
  + '![Risk: Medium](https://img.shields.io/badge/Risk-Medium-ca8a04?style=flat-square)'

function comment(overrides: Partial<PullRequestViewComment> = {}): PullRequestViewComment {
  return {
    commentId: 'c',
    authorIdentity: 'bob',
    authorDisplayName: 'Bob Example',
    isAiAuthored: false,
    isSystem: false,
    publishedAt: '2026-12-04T09:00:00Z',
    editedAt: null,
    body: 'A comment.',
    originatingJobId: null,
    ...overrides,
  }
}

function thread(overrides: Partial<PullRequestViewThread> = {}): PullRequestViewThread {
  return { threadId: 't', kind: 'general', filePath: null, line: null, status: null, updatedAt: null, reviewState: null, comments: [comment()], ...overrides }
}

// A conversation of four threads and two activity entries, written in an order other than the order of time.
const threads: PullRequestViewThread[] = [
  thread({
    threadId: 'file-cart', kind: 'file', filePath: 'src/cart.ts', line: 40, status: 'Active',
    comments: [
      comment({ commentId: 'ai-1', authorIdentity: 'propr', authorDisplayName: 'Meister ProPR', isAiAuthored: true, originatingJobId: 'job-1',
        publishedAt: '2026-12-04T09:10:00Z', body: `${BADGES}\nThe total can be negative.` }),
      comment({ commentId: 'reply-1', authorIdentity: 'alice', authorDisplayName: 'Alice Example', publishedAt: '2026-12-04T09:20:00Z', body: 'Good catch.' }),
    ],
  }),
  thread({ threadId: 'general-1', comments: [comment({ commentId: 'g-1', publishedAt: '2026-12-04T09:00:00Z', body: 'Do the codes stack?' })] }),
  thread({
    threadId: 'file-discounts', kind: 'file', filePath: 'src/lib/discounts.ts', line: 13, status: 'Fixed',
    comments: [comment({ commentId: 'd-1', publishedAt: '2026-12-04T09:30:00Z', body: 'Round the percentage.' })],
  }),
  thread({
    threadId: 'review-1', kind: 'reviewSummary', reviewState: 'APPROVED',
    comments: [comment({ commentId: 'r-1', authorIdentity: 'alice', authorDisplayName: 'Alice Example', publishedAt: '2026-12-04T09:40:00Z', body: 'Ready to merge.' })],
  }),
  thread({
    threadId: 'activity', kind: 'activity',
    comments: [
      comment({ commentId: 'vote', authorIdentity: 'carol', authorDisplayName: 'Carol Example', isSystem: true, publishedAt: '2026-12-04T09:50:00Z', body: 'Carol Example voted -5' }),
      comment({ commentId: 'push', authorIdentity: 'alice', authorDisplayName: 'Alice Example', isSystem: true, publishedAt: '2026-12-04T09:05:00Z', body: 'added 1 commit' }),
    ],
  }),
]

function conversation(overrides: Partial<PullRequestViewConversation> = {}): PullRequestViewConversation {
  return { source: 'live', readAt: '2026-12-04T10:00:00Z', liveFailure: null, threads, ...overrides }
}

const overview = {
  clientId: 'client-a',
  description: 'Adds **discount codes**.',
  linkedItems: [{ key: '3', type: 'Issue', title: 'Support discount codes at checkout', state: 'open', url: 'https://git.example.com/acme/shop/issues/3' }],
  contentSource: 'live',
  contentReadAt: '2026-12-04T10:00:00Z',
  liveFailure: null,
} as unknown as PullRequestViewOverview

function finding(overrides: Partial<CodeInsightFinding> = {}): CodeInsightFinding {
  return {
    id: 'f1', clientId: 'client-a', repositoryId: '7', pullRequestId: 42, jobId: 'job-1',
    filePath: 'src/cart.ts', lineNumber: 40, severity: 'Warning', message: 'The total can be negative.',
    coreTags: ['correctness'], disposition: 'Pending', rejectionReason: null,
    providerThreadId: 'file-cart', observedAt: '2026-12-04T09:10:00Z', ...overrides,
  } as CodeInsightFinding
}

function mountTab(props: Record<string, unknown> = {}): VueWrapper {
  return mount(PullRequestConversationTab, {
    props: { overview, conversation: conversation(), clientId: 'client-a', ...props },
    global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
  })
}

function streamThreads(wrapper: VueWrapper): string[] {
  return wrapper.findAll('[data-testid="conversation-stream"] [data-testid="retained-thread"]')
    .map((element) => element.get('.retained-comment-body').text())
}

describe('PullRequestConversationTab', () => {
  it('shows the threads in the order of their first comment, with the activity in a collapsed group', () => {
    const wrapper = mountTab()

    expect(streamThreads(wrapper)).toEqual(['Do the codes stack?', 'The total can be negative.', 'Round the percentage.', 'Ready to merge.'])
    const group = wrapper.get('[data-testid="conversation-activity-group"]')
    expect(group.element.tagName).toBe('DETAILS')
    expect((group.element as HTMLDetailsElement).open).toBe(false)
    expect(group.get('summary').text()).toBe('Activity (2)')
    expect(group.findAll('[data-testid="conversation-activity-entry"]').map((entry) => entry.get('.conversation-activity-text').text()))
      .toEqual(['Alice Example added 1 commit', 'Carol Example is waiting for the author'])
  })

  it('shows the description and the linked items above the threads', () => {
    const wrapper = mountTab()

    const card = wrapper.get('[data-testid="conversation-description"]')
    expect(card.get('[data-testid="conversation-description-body"]').html()).toContain('<strong>discount codes</strong>')
    const item = card.get('[data-testid="conversation-linked-item"]')
    expect(item.text()).toContain('#3')
    expect(item.text()).toContain('Support discount codes at checkout')
    expect(item.get('a').attributes('href')).toBe('https://git.example.com/acme/shop/issues/3')
  })

  it('keeps the description out when a filter narrows the conversation or ProPR did not read the pull request', async () => {
    const wrapper = mountTab()
    await wrapper.get('[data-testid="conversation-selection"]').setValue('open')
    expect(wrapper.find('[data-testid="conversation-description"]').exists()).toBe(false)

    const retained = mountTab({ overview: { ...overview, contentSource: 'retained' } })
    expect(retained.find('[data-testid="conversation-description"]').exists()).toBe(false)
  })

  it('selects open threads, resolved threads and the activity', async () => {
    const wrapper = mountTab()
    const selection = wrapper.get('[data-testid="conversation-selection"]')

    await selection.setValue('open')
    expect(streamThreads(wrapper)).toEqual(['The total can be negative.'])
    expect(wrapper.find('[data-testid="conversation-activity-group"]').exists()).toBe(false)

    await selection.setValue('resolved')
    expect(streamThreads(wrapper)).toEqual(['Round the percentage.'])

    await selection.setValue('activity')
    expect(streamThreads(wrapper)).toEqual([])
    expect(wrapper.findAll('[data-testid="conversation-activity"] [data-testid="conversation-activity-entry"]')).toHaveLength(2)
  })

  it('filters by ProPR, by people and by one person', async () => {
    const wrapper = mountTab()
    await wrapper.get('[data-testid="conversation-more-filters"]').trigger('click')
    const author = wrapper.get('[data-testid="conversation-author"]')
    expect(author.findAll('option').map((option) => option.text())).toEqual(['Any author', 'ProPR', 'People', 'Alice Example', 'Bob Example', 'Carol Example'])

    await author.setValue('propr')
    expect(streamThreads(wrapper)).toEqual(['The total can be negative.'])

    await author.setValue('person:alice')
    expect(streamThreads(wrapper)).toEqual(['The total can be negative.', 'Ready to merge.'])
    // An author filter shows the matching activity expanded below the threads.
    expect(wrapper.findAll('[data-testid="conversation-activity"] [data-testid="conversation-activity-entry"]').map((entry) => entry.text()))
      .toEqual([expect.stringContaining('Alice Example added 1 commit')])

    await author.setValue('people')
    expect(streamThreads(wrapper)).toHaveLength(4)
  })

  it('searches the paths, the authors and the texts', async () => {
    const wrapper = mountTab()
    const search = wrapper.get('[data-testid="conversation-search"]')

    await search.setValue('lib/discounts')
    expect(streamThreads(wrapper)).toEqual(['Round the percentage.'])

    await search.setValue('ALICE')
    expect(streamThreads(wrapper)).toEqual(['The total can be negative.', 'Ready to merge.'])

    await search.setValue('stack')
    expect(streamThreads(wrapper)).toEqual(['Do the codes stack?'])

    await search.setValue('nothing matches this')
    expect(streamThreads(wrapper)).toEqual([])
    expect(wrapper.get('[data-testid="retained-thread-empty"]').text()).toBe('No conversation entries match these filters.')
  })

  it('narrows the stream to the general discussion, a folder or a file of the side list', async () => {
    const wrapper = mountTab()
    const side = wrapper.get('[data-testid="conversation-side"]')
    expect(side.get('[data-testid="conversation-place-general"]').text()).toContain('2')

    await side.get('[data-testid="conversation-place-general"]').trigger('click')
    expect(streamThreads(wrapper)).toEqual(['Do the codes stack?', 'Ready to merge.'])

    await side.get('[data-file-path="src/lib/discounts.ts"]').trigger('click')
    expect(streamThreads(wrapper)).toEqual(['Round the percentage.'])
    expect(wrapper.find('[data-testid="conversation-activity-group"]').exists()).toBe(false)

    await side.get('[data-testid="conversation-place-all"]').trigger('click')
    expect(streamThreads(wrapper)).toHaveLength(4)
  })

  it('offers to clear a path search that matches no file and clears it with the other filters', async () => {
    const wrapper = mountTab()
    expect(wrapper.find('[data-testid="conversation-clear-filters"]').exists()).toBe(false)

    await wrapper.get('[data-testid="conversation-path-search"]').setValue('missing')
    expect(wrapper.find('[data-testid="conversation-side"] [data-file-path]').exists()).toBe(false)
    await wrapper.get('[data-testid="conversation-clear-filters"]').trigger('click')

    expect((wrapper.get('[data-testid="conversation-path-search"]').element as HTMLInputElement).value).toBe('')
    expect(wrapper.findAll('[data-testid="conversation-side"] [data-file-path]').map((row) => row.attributes('data-file-path')))
      .toEqual(['src/lib/discounts.ts', 'src/cart.ts'])
    expect(wrapper.find('[data-testid="conversation-clear-filters"]').exists()).toBe(false)
  })

  it('filters the paths of the file tree', async () => {
    const wrapper = mountTab()
    expect(wrapper.findAll('[data-testid="conversation-side"] [data-file-path]').map((row) => row.attributes('data-file-path')))
      .toEqual(['src/lib/discounts.ts', 'src/cart.ts'])

    await wrapper.get('[data-testid="conversation-path-search"]').setValue('cart')
    expect(wrapper.findAll('[data-testid="conversation-side"] [data-file-path]').map((row) => row.attributes('data-file-path'))).toEqual(['src/cart.ts'])
    expect(streamThreads(wrapper)).toHaveLength(4)
  })

  it('shows the badge line of a ProPR comment as chips when no finding record matches the comment', () => {
    const wrapper = mountTab()

    const ai = wrapper.get('[data-testid="retained-comment-ai"]')
    expect(ai.findAll('[data-testid="propr-badge"]').map((badge) => badge.text())).toEqual(['Severity: Warning', 'Risk: Medium'])
    expect(ai.find('[data-testid="retained-finding-badges"]').exists()).toBe(false)
    expect(ai.find('.retained-comment-body img').exists()).toBe(false)
  })

  it('shows the badges of the matched finding record in place of the badge line when the record has a risk assessment', () => {
    const riskAssessment = { impact: 'moderate', likelihood: 'possible', severity: 'medium', confidence: 'high' } as CodeInsightFinding['riskAssessment']
    const wrapper = mountTab({ findings: [finding({ riskAssessment })] })

    const ai = wrapper.get('[data-testid="retained-comment-ai"]')
    expect(ai.get('[data-testid="retained-finding-badges"]').text()).toContain('Classification: Warning')
    expect(ai.find('[data-testid="propr-badges"]').exists()).toBe(false)
    expect(ai.find('.retained-comment-body img').exists()).toBe(false)
  })

  it('keeps the risk of the badge line when the matched finding record has no risk assessment', () => {
    const wrapper = mountTab({ findings: [finding({ riskAssessment: null })] })

    const ai = wrapper.get('[data-testid="retained-comment-ai"]')
    expect(ai.get('[data-testid="retained-finding-badges"]').text()).toContain('Classification: Warning')
    expect(ai.findAll('[data-testid="propr-badge"]').map((badge) => badge.text())).toEqual(['Risk: Medium'])
  })

  it('emits the location of a file thread', async () => {
    const wrapper = mountTab()

    const locations = wrapper.findAll('[data-testid="thread-location"]')
    expect(locations.map((location) => location.text())).toEqual(['src/cart.ts:40', 'src/lib/discounts.ts:13'])
    await locations[0]!.trigger('click')
    expect(wrapper.emitted('locate')?.[0]?.[0]).toMatchObject({ filePath: 'src/cart.ts', line: 40 })
  })

  it('keeps the search and Show visible and lists the filters of the panel as removable chips with a count', async () => {
    const wrapper = mountTab({ findings: [finding()], showFindingFilters: true })
    expect(wrapper.find('[data-testid="conversation-search"]').isVisible()).toBe(true)
    expect(wrapper.find('[data-testid="conversation-selection"]').isVisible()).toBe(true)
    expect(wrapper.find('[data-testid="conversation-author"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="conversation-more-filters-count"]').exists()).toBe(false)

    await wrapper.get('[data-testid="conversation-more-filters"]').trigger('click')
    await wrapper.get('[data-testid="conversation-author"]').setValue('propr')
    await wrapper.get('[aria-label="Filter finding severity"]').setValue('warning')
    await wrapper.get('[aria-label="Filter finding impact"]').setValue('high')

    expect(wrapper.get('[data-testid="conversation-more-filters-count"]').text()).toBe('3')
    expect(wrapper.get('[data-testid="conversation-more-filters"]').attributes('aria-label')).toBe('Filters, 3 active')
    const chips = () => wrapper.findAll('[data-testid="conversation-more-filters-chip"]')
    expect(chips().map((chip) => chip.text())).toEqual(['Author: ProPR', 'Classification: Warning', 'Impact: High'])

    await chips()[0]!.trigger('click')
    expect(chips().map((chip) => chip.text())).toEqual(['Classification: Warning', 'Impact: High'])
    expect((wrapper.get('[data-testid="conversation-author"]').element as HTMLSelectElement).value).toBe('')

    await wrapper.get('[data-testid="conversation-clear-filters"]').trigger('click')
    expect(chips()).toHaveLength(0)
    expect(wrapper.find('[data-testid="conversation-more-filters-count"]').exists()).toBe(false)
  })

  it('offers the finding filters and the classification counts with Code Insights only', async () => {
    const without = mountTab({ findings: [finding()] })
    expect(without.find('[aria-label="Filter finding severity"]').exists()).toBe(false)
    expect(without.find('[data-testid="conversation-classification-counts"]').exists()).toBe(false)

    const wrapper = mountTab({ findings: [finding()], showFindingFilters: true })
    expect(wrapper.get('[data-testid="conversation-classification-counts"]').text()).toBe('1 warning')
    await wrapper.get('[data-testid="conversation-more-filters"]').trigger('click')

    await wrapper.get('[aria-label="Filter finding severity"]').setValue('warning')
    expect(streamThreads(wrapper)).toEqual(['The total can be negative.'])

    await wrapper.get('[aria-label="Filter finding severity"]').setValue('error')
    expect(streamThreads(wrapper)).toEqual([])

    await wrapper.get('[aria-label="Filter finding severity"]').setValue('')
    await wrapper.get('[aria-label="Filter finding kinds"]').setValue('correctness')
    expect(streamThreads(wrapper)).toEqual(['The total can be negative.'])

    await wrapper.get('[aria-label="Filter finding kinds"]').setValue('')
    await wrapper.get('[aria-label="Filter finding outcomes"]').setValue('dismissed')
    expect(streamThreads(wrapper)).toEqual([])
  })

  it('shows the reason and the last activity when the threads come from the retained data', () => {
    const wrapper = mountTab({ conversation: conversation({ source: 'retained', liveFailure: 'noConnection', readAt: '2026-12-03T08:00:00Z' }) })

    const notice = wrapper.get('[data-testid="conversation-source-notice"]').text()
    expect(notice).toContain('This client has no active source control connection for the host of the pull request.')
    expect(notice).toContain('The threads below come from the data that ProPR retained for this client.')
    expect(notice).toContain('The last activity in them is from')
  })

  it('shows a notice when ProPR could read nothing and retained no threads', () => {
    const wrapper = mountTab({ conversation: conversation({ source: 'unavailable', liveFailure: 'notCovered', readAt: null, threads: [] }) })

    const notice = wrapper.get('[data-testid="conversation-source-notice"]').text()
    expect(notice).toContain('it retained no threads of this pull request for this client')
    expect(notice).toContain('No crawl configuration, webhook configuration or enabled scope of this client covers the repository.')
    expect(wrapper.get('[data-testid="retained-thread-empty"]').text()).toBe('ProPR could not read the conversation and retained no threads of this pull request.')
  })

  it('shows the error in place of the stream when no conversation was loaded', async () => {
    const wrapper = mountTab({ conversation: null, error: 'The conversation of the pull request could not be loaded.' })

    expect(wrapper.get('[data-testid="conversation-error"]').text()).toContain('The conversation of the pull request could not be loaded.')
    await wrapper.get('[data-testid="conversation-retry"]').trigger('click')
    expect(wrapper.emitted('retry')).toHaveLength(1)
  })

  it('keeps the loaded conversation visible and shows the error of a failed reload beside it', async () => {
    const wrapper = mountTab({ error: 'The conversation of the pull request could not be loaded.' })

    expect(wrapper.find('[data-testid="conversation-error"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="conversation-reload-error"]').text())
      .toContain('Reading the conversation again failed. Showing the last loaded conversation.')
    expect(streamThreads(wrapper)).toHaveLength(4)
    await wrapper.get('[data-testid="conversation-retry"]').trigger('click')
    expect(wrapper.emitted('retry')).toHaveLength(1)
  })

  it('shows that a pull request read live without threads has no comments yet', () => {
    const wrapper = mountTab({ conversation: conversation({ threads: [] }) })

    expect(wrapper.get('[data-testid="retained-thread-empty"]').text()).toBe('The pull request has no comments yet.')
  })

  it('shows no notice for a conversation read live or from the temporary copy', () => {
    expect(mountTab().find('[data-testid="conversation-source-notice"]').exists()).toBe(false)
    expect(mountTab({ conversation: conversation({ source: 'copy' }) }).find('[data-testid="conversation-source-notice"]').exists()).toBe(false)
  })

  it('resolves an image without a host against the provider and loads it without a referrer', () => {
    const withImage = [thread({ comments: [comment({ body: '![Screen](/attachments/7f1c)' })] })]
    const wrapper = mountTab({ conversation: conversation({ threads: withImage }), imageBase: { host: 'https://git.example.com' } })

    const image = wrapper.get('[data-testid="conversation-stream"] img')
    expect(image.attributes('src')).toBe('https://git.example.com/attachments/7f1c')
    expect(image.attributes('referrerpolicy')).toBe('no-referrer')
    expect(image.attributes('alt')).toBe('Screen')
  })
})
