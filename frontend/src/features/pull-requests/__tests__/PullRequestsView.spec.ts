// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { reactive } from 'vue'
import type { PullRequestFilterSet, PullRequestHubItem, PullRequestHubList } from '@/services/pullRequestHubService'

const listPullRequests = vi.fn()
const refreshPullRequests = vi.fn()
const listPullRequestFilterSets = vi.fn()
const createPullRequestFilterSet = vi.fn()
const updatePullRequestFilterSet = vi.fn()
const deletePullRequestFilterSet = vi.fn()
const readableClients = new Set<string>()

vi.mock('@/services/pullRequestHubService', () => ({
  listPullRequests: (...args: unknown[]) => listPullRequests(...args),
  refreshPullRequests: (...args: unknown[]) => refreshPullRequests(...args),
  listPullRequestFilterSets: (...args: unknown[]) => listPullRequestFilterSets(...args),
  createPullRequestFilterSet: (...args: unknown[]) => createPullRequestFilterSet(...args),
  updatePullRequestFilterSet: (...args: unknown[]) => updatePullRequestFilterSet(...args),
  deletePullRequestFilterSet: (...args: unknown[]) => deletePullRequestFilterSet(...args),
}))

// The filters live in the query of the page. The route is a reactive object whose query the replace of the router sets,
// so the view sees the address change as it does with the router.
const route = reactive<{ name: string, query: Record<string, string> }>({ name: 'pull-requests', query: {} })
const replace = vi.fn((location: { query: Record<string, string> }) => {
  route.query = location.query
  return Promise.resolve()
})

const push = vi.fn(() => Promise.resolve())

vi.mock('vue-router', () => ({
  RouterLink: { props: ['to'], template: '<a class="router-link" :data-to="JSON.stringify(to)"><slot /></a>' },
  useRoute: () => route,
  useRouter: () => ({ replace, push, afterEach: () => () => {}, onError: () => () => {} }),
  onBeforeRouteLeave: () => {},
  onBeforeRouteUpdate: () => {},
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: (clientId: string) => readableClients.has(clientId),
    getCapability: (key: string) => ({ key, isAvailable: true, message: null }),
  }),
}))

import PullRequestsView from '@/features/pull-requests/views/PullRequestsView.vue'
import PullRequestRowActions from '@/features/pull-requests/components/PullRequestRowActions.vue'

const stubs = {
  PageWithSidebar: { template: '<div><slot name="sidebar" /><slot /></div>' },
  AppNavDrawer: { template: '<nav><slot /></nav>' },
  AppTopBar: { template: '<header><slot /></header>' },
}

// Every mounted view is unmounted after its test, also when an assertion failed, so no polling timer outlives it.
const mounted: VueWrapper[] = []

function mountView(): VueWrapper {
  const wrapper = mount(PullRequestsView, { global: { stubs } })
  mounted.push(wrapper)
  return wrapper
}

function unmountView(wrapper: VueWrapper) {
  mounted.splice(mounted.indexOf(wrapper), 1)
  wrapper.unmount()
}

function item(overrides: Partial<PullRequestHubItem> = {}): PullRequestHubItem {
  return {
    key: 'forgejo|https://git.example.com|7|42',
    provider: 'forgejo',
    hostBaseUrl: 'https://git.example.com',
    owner: 'acme',
    repositoryPath: 'acme/shop',
    repositoryName: 'shop',
    number: 42,
    title: 'Validate the cart total',
    state: 'open',
    author: { login: 'alice', displayName: 'Alice Example' },
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-04T10:00:00Z',
    closedAt: null,
    sourceBranch: 'feature/cart',
    targetBranch: 'main',
    headSha: 'a1',
    webUrl: 'https://git.example.com/acme/shop/pulls/42',
    buildStatus: 'failed',
    reviewers: [{ person: { login: 'bob', displayName: 'Bob' }, vote: 'changesRequested', isRequired: false }],
    votes: 'changesRequested',
    clients: [
      { clientId: 'client-a', clientName: 'Alpha', role: 'clientViewer', providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', latestReview: null, automaticReviewsSuppressed: false, hasActiveReview: false, hasRunningReview: false },
      { clientId: 'client-b', clientName: 'Beta', role: 'clientUser', providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', latestReview: null, automaticReviewsSuppressed: false, hasActiveReview: false, hasRunningReview: false },
    ],
    latestReview: { jobId: 'job-1', clientId: 'client-b', status: 'completed', submittedAt: '2026-12-04T10:05:00Z', headSha: 'a1' },
    areaPaths: [],
    teams: [],
    ...overrides,
  }
}

function list(overrides: Partial<PullRequestHubList> = {}): PullRequestHubList {
  return {
    items: [item()],
    total: 1,
    clients: [
      { clientId: 'client-a', clientName: 'Alpha', repositories: 2, refreshedAt: '2026-12-04T10:00:00Z', refreshing: false, failures: [], failureCount: 0, selectedRepositories: 3 },
      { clientId: 'client-b', clientName: 'Beta', repositories: 1, refreshedAt: '2026-12-04T10:00:00Z', refreshing: false, failures: ['acme/infra: access denied'], failureCount: 1, selectedRepositories: 3 },
    ],
    facets: { owners: ['acme'], repositories: ['acme/shop'], authors: [{ login: 'alice', displayName: 'Alice Example' }], areaPaths: [], teams: [] },
    ...overrides,
  }
}

function filterSet(overrides: Partial<PullRequestFilterSet> = {}): PullRequestFilterSet {
  return {
    id: 'set-1',
    name: 'Payments',
    filters: {
      clientId: null, search: null, states: null, provider: 'azureDevOps', owner: null, repositories: null, authors: null, vote: null,
      areaPath: 'Shop\\Payments', team: null,
    },
    clientAvailable: true,
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-01T10:00:00Z',
    ...overrides,
  }
}

describe('PullRequestsView', () => {
  beforeEach(() => {
    listPullRequests.mockReset()
    refreshPullRequests.mockReset()
    listPullRequestFilterSets.mockReset()
    listPullRequestFilterSets.mockResolvedValue([])
    createPullRequestFilterSet.mockReset()
    updatePullRequestFilterSet.mockReset()
    deletePullRequestFilterSet.mockReset()
    readableClients.clear()
    readableClients.add('client-b')
    route.name = 'pull-requests'
    route.query = {}
    replace.mockClear()
    push.mockClear()
  })

  afterEach(() => {
    for (const wrapper of mounted.splice(0)) wrapper.unmount()
    vi.useRealTimers()
  })

  it('lists open and draft pull requests by default with their build, votes, clients and latest review', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    expect(listPullRequests).toHaveBeenCalledWith(expect.objectContaining({ states: ['open', 'draft'] }))
    const row = wrapper.get('[data-testid="pull-request-row"]')
    expect(row.get('[data-testid="pull-request-title"]').attributes('title')).toBe('Validate the cart total')
    expect(row.get('[data-testid="pull-request-provider-link"]').attributes('href')).toBe('https://git.example.com/acme/shop/pulls/42')
    expect(row.get('[data-testid="pull-request-build"]').attributes('aria-label')).toBe('Build failed')
    expect(row.get('[data-testid="pull-request-votes"]').text()).toBe('Changes requested')
    expect(row.get('[data-testid="pull-request-clients"]').text()).toBe('2 clients')
    expect(row.get('[data-testid="pull-request-review"]').text()).toBe('Reviewed')
    const clientLinks = wrapper.findAll('[data-testid="pull-requests-client"]').map((link) => link.text())
    expect(clientLinks).toEqual([expect.stringContaining('Alpha'), expect.stringContaining('Beta')])
    expect(clientLinks[0]).not.toContain('failure')
    expect(clientLinks[1]).toMatch(/1 repository\s+· 1 failure/)
    expect(wrapper.get('[data-testid="pull-requests-failure"]').text()).toContain('acme/infra: access denied')
  })

  it('tells that no repository is selected and links to the connection settings when no client has a selection', async () => {
    readableClients.add('client-a')
    listPullRequests.mockResolvedValue(list({
      items: [],
      total: 0,
      clients: [
        { clientId: 'client-a', clientName: 'Alpha', repositories: 0, refreshedAt: '2026-12-04T10:00:00Z', refreshing: false, failures: [], failureCount: 0, selectedRepositories: 0 },
      ],
    }))
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="pull-requests-empty"]').exists()).toBe(false)
    const message = wrapper.get('[data-testid="pull-requests-no-selection"]')
    expect(message.text()).toContain('settings of the client\'s SCM provider connection')
    expect(message.get('[data-testid="pull-requests-selection-link"]').attributes('data-to')).toBe(JSON.stringify('/clients/client-a/providers'))
  })

  it('keeps the usual empty message when repositories are selected but the filters or the time window leave the list empty', async () => {
    listPullRequests.mockResolvedValue(list({ items: [], total: 0 }))
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="pull-requests-no-selection"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pull-requests-empty"]').text()).toContain('have no pull requests in these states')

    route.query = { search: 'nothing-matches' }
    await flushPromises()

    expect(wrapper.find('[data-testid="pull-requests-no-selection"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pull-requests-empty"]').text()).toContain('No pull request matches the filters.')
  })

  it('counts every failure of a client in the sidebar, also beyond the five that the list carries', async () => {
    const failures = ['a', 'b', 'c', 'd', 'e'].map((name) => `acme/${name}: access denied`)
    listPullRequests.mockResolvedValue(list({
      clients: [{ clientId: 'client-a', clientName: 'Alpha', repositories: 9, refreshedAt: '2026-12-04T10:00:00Z', refreshing: false, failures, failureCount: 7, selectedRepositories: 3 }],
    }))
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.get('[data-testid="pull-requests-client"]').text()).toMatch(/9 repositories\s+· 7 failures/)
  })

  it('opens the pull request view in the first client the user can read it in', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    const to = JSON.parse(wrapper.get('[data-testid="pull-request-title"]').attributes('data-to')!)
    expect(to).toEqual({
      name: 'pull-request-view',
      query: { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-b', from: 'pull-requests' },
    })
  })

  it('restores the filters from the query of the page', async () => {
    route.query = { clientId: 'client-a', state: 'merged,closed', provider: 'forgejo', owner: 'acme', search: 'cart', vote: 'approved' }
    listPullRequests.mockResolvedValue(list())
    mountView()
    await flushPromises()

    expect(listPullRequests).toHaveBeenCalledWith(expect.objectContaining({
      clientId: 'client-a',
      states: ['merged', 'closed'],
      providers: ['forgejo'],
      owner: 'acme',
      search: 'cart',
      votes: ['approved'],
    }))
    expect(replace).not.toHaveBeenCalled()
  })

  it('writes the chosen filters into the query of the page, leaving the defaults out', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-state-merged"]').trigger('click')
    await flushPromises()
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { state: 'open,draft,merged' } })

    await wrapper.findAll('[data-testid="pull-requests-client"]')[1]!.trigger('click')
    await flushPromises()
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { clientId: 'client-b', state: 'open,draft,merged' } })

    await wrapper.get('[data-testid="pull-requests-state-merged"]').trigger('click')
    await flushPromises()
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { clientId: 'client-b' } })
  })

  // A link to the list with other filters, such as the Pull Requests link of the header, keeps the view mounted. The
  // filters follow the address and the list is read again, without another write to the address.
  it('applies filters that a navigation puts into the address', async () => {
    route.query = { state: 'merged' }
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()
    listPullRequests.mockClear()

    route.query = { clientId: 'client-b' }
    await flushPromises()

    expect(listPullRequests).toHaveBeenCalledTimes(1)
    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ clientId: 'client-b', states: ['open', 'draft'] }))
    expect(wrapper.get('[data-testid="pull-requests-state-merged"]').attributes('aria-pressed')).toBe('false')
    expect(replace).not.toHaveBeenCalled()

    route.name = 'pull-request-view'
    route.query = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }
    await flushPromises()
    expect(listPullRequests).toHaveBeenCalledTimes(1)
  })

  it('reads the list again with the chosen states and client', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-state-merged"]').trigger('click')
    await flushPromises()
    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ states: ['open', 'draft', 'merged'] }))

    await wrapper.findAll('[data-testid="pull-requests-client"]')[1]!.trigger('click')
    await flushPromises()
    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ clientId: 'client-b' }))
  })

  it('reads the list again while a refresh runs, and stops when it has completed', async () => {
    vi.useFakeTimers()
    const refreshing = list({ clients: list().clients.map((status) => ({ ...status, refreshing: true })) })
    listPullRequests.mockResolvedValueOnce(refreshing).mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()
    expect(wrapper.get('[data-testid="pull-requests-refresh-state"]').text()).toBe('Reading pull requests…')

    await vi.advanceTimersByTimeAsync(3000)
    await flushPromises()
    expect(listPullRequests).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(10000)
    expect(listPullRequests).toHaveBeenCalledTimes(2)
  })

  it.each(['pending', 'processing', 'admissionHeld'] as const)('reads the list every 10 seconds while a row shows a %s review, and stops when it has finished', async (status) => {
    vi.useFakeTimers()
    const reviewing = (reviewStatus: 'pending' | 'processing' | 'admissionHeld' | 'completed') => list({
      items: [item({
        clients: item().clients.map((client) => client.clientId === 'client-b'
          ? { ...client, latestReview: { jobId: 'job-1', clientId: 'client-b', status: reviewStatus, submittedAt: '2026-12-04T10:05:00Z', headSha: 'a1' } }
          : client),
      })],
    })
    listPullRequests.mockResolvedValueOnce(reviewing(status)).mockResolvedValueOnce(reviewing(status)).mockResolvedValue(reviewing('completed'))
    mountView()
    await flushPromises()
    expect(listPullRequests).toHaveBeenCalledTimes(1)

    await vi.advanceTimersByTimeAsync(9000)
    expect(listPullRequests).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(1000)
    expect(listPullRequests).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(10000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
    await vi.advanceTimersByTimeAsync(30000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
  })

  // The latest review of Beta completed while an older review still runs. The list reads the pull requests again every
  // 10 seconds until the server reports no running review of Beta. The older review then waits for budget, so Beta
  // still has an active review, which changes its status only after an administrator acts.
  it('reads the list every 10 seconds while an older review runs after the latest review has completed', async () => {
    vi.useFakeTimers()
    const reviewing = (hasActiveReview: boolean, hasRunningReview: boolean) => list({
      items: [item({
        clients: item().clients.map((client) => client.clientId === 'client-b'
          ? {
              ...client,
              latestReview: { jobId: 'job-2', clientId: 'client-b', status: 'completed', submittedAt: '2026-12-04T10:05:00Z', headSha: 'a1' },
              hasActiveReview,
              hasRunningReview,
            }
          : client),
      })],
    })
    listPullRequests.mockResolvedValueOnce(reviewing(true, true)).mockResolvedValueOnce(reviewing(true, true)).mockResolvedValue(reviewing(true, false))
    mountView()
    await flushPromises()

    await vi.advanceTimersByTimeAsync(10000)
    expect(listPullRequests).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(10000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
    await vi.advanceTimersByTimeAsync(30000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
  })

  // The message of a start or a stop stands in a line of its own below the row, so the row keeps its height.
  it('shows the message of a row action in a line below the row until the next action removes it', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()
    expect(wrapper.find('[data-testid="pull-request-message-row"]').exists()).toBe(false)

    wrapper.getComponent(PullRequestRowActions).vm.$emit('message', { text: 'This client may not review the pull request.', isError: true, clientId: 'client-b' })
    await flushPromises()

    const row = wrapper.get('[data-testid="pull-request-row"]')
    const messageRow = row.element.nextElementSibling as HTMLTableRowElement
    expect(messageRow.dataset.testid).toBe('pull-request-message-row')
    expect(messageRow.cells[0]!.colSpan).toBe((row.element as HTMLTableRowElement).cells.length)
    expect(row.get('[data-testid="pull-request-row-actions"]').find('[data-testid="pull-request-action-message"]').exists()).toBe(false)
    const message = wrapper.get('[data-testid="pull-request-action-message"]')
    expect(message.text()).toBe('This client may not review the pull request.')
    expect(message.classes()).toContain('pr-message-error')

    wrapper.getComponent(PullRequestRowActions).vm.$emit('message', null)
    await flushPromises()
    expect(wrapper.find('[data-testid="pull-request-message-row"]').exists()).toBe(false)
  })

  it('reads the list every 60 seconds while the review of a row waits for the budget', async () => {
    vi.useFakeTimers()
    listPullRequests.mockResolvedValue(list({
      items: [item({
        clients: item().clients.map((client) => client.clientId === 'client-b'
          ? { ...client, latestReview: { jobId: 'job-1', clientId: 'client-b', status: 'budgetHeld', submittedAt: '2026-12-04T10:05:00Z', headSha: 'a1' } }
          : client),
      })],
    }))
    mountView()
    await flushPromises()

    await vi.advanceTimersByTimeAsync(59000)
    expect(listPullRequests).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(1000)
    expect(listPullRequests).toHaveBeenCalledTimes(2)
  })

  // A review that another user starts appears at the next read, which comes 60 seconds after the last one.
  it('reads the list every 60 seconds while every review has finished, with one pending read at a time', async () => {
    vi.useFakeTimers()
    listPullRequests.mockResolvedValue(list())
    mountView()
    await flushPromises()

    await vi.advanceTimersByTimeAsync(59000)
    expect(listPullRequests).toHaveBeenCalledTimes(1)
    expect(vi.getTimerCount()).toBe(2)
    await vi.advanceTimersByTimeAsync(1000)
    expect(listPullRequests).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(60000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
    // The clock of the relative times and the one pending read.
    expect(vi.getTimerCount()).toBe(2)
  })

  it('reads nothing while the page is hidden and reads the list when it becomes visible again', async () => {
    vi.useFakeTimers()
    let visibility: DocumentVisibilityState = 'visible'
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => visibility })
    try {
      listPullRequests.mockResolvedValue(list())
      mountView()
      await flushPromises()

      visibility = 'hidden'
      document.dispatchEvent(new Event('visibilitychange'))
      await vi.advanceTimersByTimeAsync(5 * 60_000)
      expect(listPullRequests).toHaveBeenCalledTimes(1)

      visibility = 'visible'
      document.dispatchEvent(new Event('visibilitychange'))
      await flushPromises()
      expect(listPullRequests).toHaveBeenCalledTimes(2)
      await vi.advanceTimersByTimeAsync(60000)
      expect(listPullRequests).toHaveBeenCalledTimes(3)
    } finally {
      // Removes the own property, so the document reports its visibility from the prototype again.
      delete (document as { visibilityState?: DocumentVisibilityState }).visibilityState
    }
  })

  // The 10-second reads of a running review replace the idle read and do not run next to it.
  it('replaces the idle read by the reads of a review that started meanwhile', async () => {
    vi.useFakeTimers()
    const running = list({
      items: [item({
        clients: item().clients.map((client) => client.clientId === 'client-b'
          ? { ...client, latestReview: { jobId: 'job-2', clientId: 'client-b', status: 'processing', submittedAt: '2026-12-04T10:06:00Z', headSha: 'a1' } }
          : client),
      })],
    })
    listPullRequests.mockResolvedValueOnce(list()).mockResolvedValue(running)
    mountView()
    await flushPromises()

    await vi.advanceTimersByTimeAsync(60000)
    expect(listPullRequests).toHaveBeenCalledTimes(2)
    await vi.advanceTimersByTimeAsync(10000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
    expect(vi.getTimerCount()).toBe(2)
  })

  it('keeps the last selected state selected, so the list is never read without a state', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-state-open"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="pull-requests-state-draft"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="pull-requests-state-draft"]').attributes('aria-pressed')).toBe('true')
    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ states: ['draft'] }))
    expect(listPullRequests).not.toHaveBeenCalledWith(expect.objectContaining({ states: [] }))
  })

  it('reads the list every 15 seconds after the first 40 reads while a refresh still runs', async () => {
    vi.useFakeTimers()
    listPullRequests.mockResolvedValue(list({ clients: list().clients.map((status) => ({ ...status, refreshing: true })) }))
    mountView()
    await flushPromises()

    for (let read = 0; read < 40; read += 1) {
      await vi.advanceTimersByTimeAsync(3000)
    }
    expect(listPullRequests).toHaveBeenCalledTimes(41)

    await vi.advanceTimersByTimeAsync(3000)
    expect(listPullRequests).toHaveBeenCalledTimes(41)
    await vi.advanceTimersByTimeAsync(12000)
    expect(listPullRequests).toHaveBeenCalledTimes(42)
    await vi.advanceTimersByTimeAsync(15000)
    expect(listPullRequests).toHaveBeenCalledTimes(43)
  })

  it('reads nothing more when a refresh request completes after the view was left', async () => {
    vi.useFakeTimers()
    listPullRequests.mockResolvedValue(list({ clients: list().clients.map((status) => ({ ...status, refreshing: true })) }))
    let completeRefresh: (results: unknown) => void = () => {}
    refreshPullRequests.mockReturnValue(new Promise((resolve) => { completeRefresh = resolve }))
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-refresh"]').trigger('click')
    unmountView(wrapper)
    completeRefresh([{ clientId: 'client-a', forced: true, retryAt: null }])
    await flushPromises()

    expect(listPullRequests).toHaveBeenCalledTimes(1)
    expect(vi.getTimerCount()).toBe(0)
  })

  it('names the clients that were refreshed a moment ago when the other clients were refreshed', async () => {
    listPullRequests.mockResolvedValue(list())
    refreshPullRequests.mockResolvedValue([
      { clientId: 'client-a', forced: true, retryAt: null },
      { clientId: 'client-b', forced: false, retryAt: new Date(Date.now() + 20_000).toISOString() },
    ])
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-refresh"]').trigger('click')
    await flushPromises()

    const notice = wrapper.get('[data-testid="pull-requests-notice"]').text()
    expect(notice).toMatch(/^Beta was refreshed a moment ago and was not refreshed now\. Refresh Beta again in (19|20) seconds\.$/)
    expect(notice).not.toContain('Alpha')
  })

  it('names when a refresh is possible again when every client was refreshed a moment ago', async () => {
    listPullRequests.mockResolvedValue(list())
    refreshPullRequests.mockResolvedValue([
      { clientId: 'client-a', forced: false, retryAt: new Date(Date.now() + 20_000).toISOString() },
      { clientId: 'client-b', forced: false, retryAt: new Date(Date.now() + 25_000).toISOString() },
    ])
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-refresh"]').trigger('click')
    await flushPromises()

    expect(refreshPullRequests).toHaveBeenCalledWith(null)
    expect(wrapper.get('[data-testid="pull-requests-notice"]').text()).toMatch(/Refresh again in 2[45] seconds/)
  })

  it('lists several authors, and keeps one selected and listed when the choices no longer contain it', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-author"]').trigger('click')
    const option = (login: string) => wrapper.get(`[data-testid="pull-requests-author-option"][data-value="${login}"]`)
    await option('alice').trigger('change')
    await flushPromises()
    listPullRequests.mockResolvedValue(list({ items: [], total: 0, facets: { owners: [], repositories: [], authors: [{ login: 'bob', displayName: 'Bob' }], areaPaths: [], teams: [] } }))
    await wrapper.get('[data-testid="pull-requests-more-filters"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-provider"]').setValue('github')
    await flushPromises()

    expect(wrapper.findAll('[data-testid="pull-requests-author-option"]').map((box) => [box.attributes('data-value'), (box.element as HTMLInputElement).checked]))
      .toEqual([['bob', false], ['alice', true]])
    await option('bob').trigger('change')
    await flushPromises()

    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ authors: ['alice', 'bob'], providers: ['github'] }))
    expect(wrapper.get('[data-testid="pull-requests-author"]').text()).toBe('2 selected')

    await wrapper.get('[data-testid="pull-requests-author-clear"]').trigger('click')
    await flushPromises()
    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ authors: [] }))
    expect(wrapper.get('[data-testid="pull-requests-author"]').text()).toBe('All')
  })

  it('reads the list again after a failed read while a refresh runs, and shows the list when the refresh has completed', async () => {
    vi.useFakeTimers()
    listPullRequests
      .mockResolvedValueOnce(list({ clients: list().clients.map((status) => ({ ...status, refreshing: true })) }))
      .mockRejectedValueOnce(new Error('The server is not reachable.'))
      .mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    await vi.advanceTimersByTimeAsync(3000)
    expect(wrapper.get('[data-testid="pull-requests-error"]').text()).toContain('The server is not reachable.')

    await vi.advanceTimersByTimeAsync(15000)
    expect(listPullRequests).toHaveBeenCalledTimes(3)
    expect(wrapper.find('[data-testid="pull-requests-error"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pull-requests-table"]').exists()).toBe(true)
  })

  it('ages the time of the last refresh while the page stays open', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-04T10:00:00Z'))
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()
    expect(wrapper.get('[data-testid="pull-requests-refresh-state"]').text()).toBe('Updated just now')

    await vi.advanceTimersByTimeAsync(5 * 60_000)

    expect(wrapper.get('[data-testid="pull-requests-refresh-state"]').text()).toBe('Updated 5 min ago')
  })

  it('explains an empty list while the first refresh runs', async () => {
    listPullRequests.mockResolvedValue(list({ items: [], total: 0, clients: list().clients.map((status) => ({ ...status, refreshing: true, refreshedAt: null })) }))
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.get('[data-testid="pull-requests-empty"]').text()).toContain('The list fills in a moment.')
  })

  it('offers the area path and team filters only when the list has Azure DevOps choices, and reads the list with them', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()
    await wrapper.get('[data-testid="pull-requests-more-filters"]').trigger('click')
    expect(wrapper.find('[data-testid="pull-requests-area-path"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pull-requests-team"]').exists()).toBe(false)

    listPullRequests.mockResolvedValue(list({
      facets: {
        ...list().facets,
        areaPaths: ['Shop', 'Shop\\Payments'],
        teams: [{ id: 't1', name: 'Payments', project: 'Shop' }, { id: 't2', name: 'Payments', project: 'Intranet' }],
      },
    }))
    await wrapper.get('[data-testid="pull-requests-provider"]').setValue('azureDevOps')
    await flushPromises()

    const team = wrapper.get('[data-testid="pull-requests-team"]')
    expect(team.findAll('option').map((option) => option.text())).toEqual(['All', 'Payments (Shop)', 'Payments (Intranet)'])
    await wrapper.get('[data-testid="pull-requests-area-path"]').setValue('Shop')
    await team.setValue('t1')
    await flushPromises()

    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ areaPath: 'Shop', team: 't1', providers: ['azureDevOps'] }))
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { provider: 'azureDevOps', areaPath: 'Shop', team: 't1' } })
  })

  it('applies a filter set, marks it as changed when a filter differs, and saves the changes to it', async () => {
    listPullRequests.mockResolvedValue(list())
    listPullRequestFilterSets.mockResolvedValue([filterSet()])
    updatePullRequestFilterSet.mockImplementation((id: string, name: string, filters: PullRequestFilterSet['filters']) =>
      Promise.resolve(filterSet({ id, name, filters })))
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="pull-requests-filter-set"]').trigger('click')
    await flushPromises()

    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { provider: 'azureDevOps', areaPath: 'Shop\\Payments', set: 'set-1' } })
    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ providers: ['azureDevOps'], areaPath: 'Shop\\Payments' }))
    expect(wrapper.get('[data-testid="pull-requests-filter-sets"]').text()).toContain('Payments')
    expect(wrapper.find('[data-testid="pull-requests-filter-set-changed"]').exists()).toBe(false)

    await wrapper.get('[data-testid="pull-requests-more-filters"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-votes"]').setValue('approved')
    await flushPromises()
    expect(wrapper.get('[data-testid="pull-requests-filter-set-changed"]').text()).toBe('(changed)')
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { provider: 'azureDevOps', vote: 'approved', areaPath: 'Shop\\Payments', set: 'set-1' } })

    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-filter-set-overwrite"]').trigger('click')
    await flushPromises()

    expect(updatePullRequestFilterSet).toHaveBeenCalledWith('set-1', 'Payments', expect.objectContaining({
      provider: 'azureDevOps', vote: 'approved', areaPath: 'Shop\\Payments', states: null, clientId: null,
    }))
    expect(wrapper.find('[data-testid="pull-requests-filter-set-changed"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pull-requests-filter-set-menu"]').exists()).toBe(false)
  })

  it('saves the filters as a new set and keeps the menu open with the reason when the name is taken', async () => {
    route.query = { state: 'merged', author: 'alice' }
    listPullRequests.mockResolvedValue(list())
    createPullRequestFilterSet
      .mockRejectedValueOnce(new Error('You already have a filter set with this name.'))
      .mockImplementation((name: string, filters: PullRequestFilterSet['filters']) => Promise.resolve(filterSet({ id: 'set-2', name, filters })))
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="pull-requests-filter-set-save-new"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-filter-set-name"]').setValue('Merged by Alice')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[data-testid="pull-requests-filter-set-error"]').text()).toBe('You already have a filter set with this name.')

    await wrapper.get('form').trigger('submit')
    await flushPromises()

    expect(createPullRequestFilterSet).toHaveBeenLastCalledWith('Merged by Alice', expect.objectContaining({ states: ['merged'], authors: ['alice'] }))
    expect(wrapper.find('[data-testid="pull-requests-filter-set-menu"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pull-requests-filter-sets"]').text()).toContain('Merged by Alice')
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { state: 'merged', author: ['alice'], set: 'set-2' } })
  })

  it('explains a set whose client the user can no longer list, and deletes the set after a confirmation', async () => {
    route.query = { clientId: 'client-gone', set: 'set-1' }
    listPullRequests.mockResolvedValue(list({ items: [], total: 0, clients: [] }))
    listPullRequestFilterSets.mockResolvedValue([filterSet({ clientAvailable: false, filters: { ...filterSet().filters, clientId: 'client-gone' } })])
    deletePullRequestFilterSet.mockResolvedValue(undefined)
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.get('[data-testid="pull-requests-filter-set-notice"]').text()).toContain('names a client whose pull requests you can no longer list')

    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-filter-set-delete"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-filter-set-delete-confirm"]').trigger('click')
    await flushPromises()

    expect(deletePullRequestFilterSet).toHaveBeenCalledWith('set-1')
    expect(wrapper.find('[data-testid="pull-requests-filter-set-notice"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pull-requests-filter-sets"]').text()).toContain('Filter sets')
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { clientId: 'client-gone' } })
  })

  it('does not mark a set as changed when the search differs from it only by surrounding spaces', async () => {
    route.query = { search: '  cart ', set: 'set-1' }
    listPullRequests.mockResolvedValue(list())
    listPullRequestFilterSets.mockResolvedValue([filterSet({ filters: { ...filterSet().filters, provider: null, areaPath: null, search: 'cart' } })])
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.get('[data-testid="pull-requests-filter-sets"]').text()).toContain('Payments')
    expect(wrapper.find('[data-testid="pull-requests-filter-set-changed"]').exists()).toBe(false)
  })

  it('counts the active filters of the More filters menu and removes one through its chip', async () => {
    route.query = { provider: 'forgejo', owner: 'acme', vote: 'approved' }
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.get('[data-testid="pull-requests-more-filters-count"]').text()).toBe('3')
    const chips = wrapper.findAll('[data-testid="pull-requests-more-filters-chip"]')
    expect(chips.map((chip) => chip.text())).toEqual(['Provider: Forgejo', 'Organization: acme', 'Votes: Approved'])

    await chips[1]!.trigger('click')
    await flushPromises()

    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ owner: '', providers: ['forgejo'], votes: ['approved'] }))
    expect(replace).toHaveBeenLastCalledWith({ name: 'pull-requests', query: { provider: 'forgejo', vote: 'approved' } })
    expect(wrapper.get('[data-testid="pull-requests-more-filters-count"]').text()).toBe('2')

    for (const key of ['provider', 'vote']) {
      await wrapper.get(`[data-testid="pull-requests-more-filters-chip"][data-key="${key}"]`).trigger('click')
    }
    await flushPromises()
    expect(wrapper.find('[data-testid="pull-requests-more-filters-count"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pull-requests-more-filters-chip"]').exists()).toBe(false)
  })

  it('names the area path and team in their chips and clears them through the chips', async () => {
    route.query = { areaPath: 'Shop', team: 't1' }
    listPullRequests.mockResolvedValue(list({
      facets: { ...list().facets, areaPaths: ['Shop'], teams: [{ id: 't1', name: 'Payments', project: 'Shop' }] },
    }))
    const wrapper = mountView()
    await flushPromises()

    const chips = wrapper.findAll('[data-testid="pull-requests-more-filters-chip"]')
    expect(chips.map((chip) => chip.text())).toEqual(['Area path: Shop', 'Team: Payments'])
    await chips[0]!.trigger('click')
    await chips[1]!.trigger('click')
    await flushPromises()

    expect(listPullRequests).toHaveBeenLastCalledWith(expect.objectContaining({ areaPath: '', team: '' }))
  })

  it('explains in the More filters menu when the list offers no area path or team', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    await wrapper.get('[data-testid="pull-requests-more-filters"]').trigger('click')

    expect(wrapper.get('[data-testid="pull-requests-more-filters-panel"]').text()).toContain('appear when the list contains Azure DevOps pull requests')
  })

  it('opens the PR view on a click on the row, and leaves a click on a control of the row to that control', async () => {
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    const row = wrapper.get('[data-testid="pull-request-row"]')
    await row.get('.pr-updated').trigger('click')
    expect(push).toHaveBeenCalledWith({
      name: 'pull-request-view',
      query: { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-b', from: 'pull-requests' },
    })

    push.mockClear()
    await row.get('[data-testid="pull-request-provider-link"]').trigger('click')
    await row.get('[data-testid="pull-request-select"]').trigger('click')
    await row.get('.pr-actions').trigger('click')
    expect(push).not.toHaveBeenCalled()
  })

  it('does not open a view on a click on a row whose clients the user cannot read, and links the title to the provider', async () => {
    readableClients.clear()
    listPullRequests.mockResolvedValue(list())
    const wrapper = mountView()
    await flushPromises()

    const row = wrapper.get('[data-testid="pull-request-row"]')
    await row.get('.pr-updated').trigger('click')

    expect(push).not.toHaveBeenCalled()
    expect(row.get('[data-testid="pull-request-title"]').attributes('href')).toBe('https://git.example.com/acme/shop/pulls/42')
    expect(row.get('[data-testid="pull-request-review"]').attributes('title')).toMatch(/^ProPR review: Reviewed, submitted /)
  })

  it('names the branches and the client of a row in the tooltip of its second line', async () => {
    listPullRequests.mockResolvedValue(list({ items: [item({ clients: [item().clients[1]!] })] }))
    const wrapper = mountView()
    await flushPromises()

    const meta = wrapper.get('[data-testid="pull-request-row"] .pr-meta')
    expect(meta.attributes('title')).toBe('acme/shop · feature/cart → main · Beta')
    expect(meta.text()).toContain('Beta')
  })
})
