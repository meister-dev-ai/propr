// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { defineComponent, h, type Component } from 'vue'
import { createMemoryHistory, createRouter, RouterView, type Router } from 'vue-router'
import type { PullRequestFilterSet, PullRequestHubList } from '@/services/pullRequestHubService'

const listPullRequests = vi.fn()
const listPullRequestFilterSets = vi.fn()
const createPullRequestFilterSet = vi.fn()

vi.mock('@/services/pullRequestHubService', () => ({
  listPullRequests: (...args: unknown[]) => listPullRequests(...args),
  refreshPullRequests: vi.fn(),
  listPullRequestFilterSets: (...args: unknown[]) => listPullRequestFilterSets(...args),
  createPullRequestFilterSet: (...args: unknown[]) => createPullRequestFilterSet(...args),
  updatePullRequestFilterSet: vi.fn(),
  deletePullRequestFilterSet: vi.fn(),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({ hasClientRole: () => true, getCapability: (key: string) => ({ key, isAvailable: true, message: null }) }),
}))

import PullRequestsView from '@/features/pull-requests/views/PullRequestsView.vue'

// The test setup stubs the router components; this file uses the real ones with a real router.
const stubs = {
  PageWithSidebar: { template: '<div><slot name="sidebar" /><slot /></div>' },
  AppNavDrawer: { template: '<nav><slot /></nav>' },
  AppTopBar: { template: '<header><slot /></header>' },
  RouterLink: false,
  RouterView: false,
}

const Empty = defineComponent({ render: () => h('div') })
const App = defineComponent({ render: () => h(RouterView) })

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<T>((onResolve, onReject) => {
    resolve = onResolve
    reject = onReject
  })
  return { promise, resolve, reject }
}

function list(): PullRequestHubList {
  return {
    items: [{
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
      buildStatus: 'succeeded',
      reviewers: [],
      votes: 'none',
      clients: [
        { clientId: 'client-a', clientName: 'Alpha', role: 'clientUser', providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', latestReview: null, automaticReviewsSuppressed: false, hasActiveReview: false, hasRunningReview: false },
      ],
      latestReview: null,
      areaPaths: [],
      teams: [],
    }],
    total: 1,
    clients: [{ clientId: 'client-a', clientName: 'Alpha', repositories: 1, refreshedAt: '2026-12-04T10:00:00Z', refreshing: false, failures: [], failureCount: 0, selectedRepositories: 3 }],
    facets: { owners: ['acme'], repositories: ['acme/shop'], authors: [], areaPaths: [], teams: [] },
  }
}

const viewQuery = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-a', from: 'pull-requests' }

const mounted: VueWrapper[] = []
let router: Router
let viewCode: ReturnType<typeof deferred<Component>>

// The PR view is loaded lazily, as in the application. Its code arrives when the test resolves viewCode, so the
// navigation into the view waits in between.
async function openList(address: string): Promise<VueWrapper> {
  viewCode = deferred<Component>()
  router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/pull-requests', name: 'pull-requests', component: PullRequestsView },
      { path: '/pull-requests/view', name: 'pull-request-view', component: () => viewCode.promise },
      { path: '/jobs/:id/protocol', name: 'job-protocol', component: Empty },
    ],
  })
  await router.push(address)
  const wrapper = mount(App, { global: { plugins: [router], stubs } })
  mounted.push(wrapper)
  await flushPromises()
  return wrapper
}

describe('PullRequestsView navigation', () => {
  beforeEach(() => {
    listPullRequests.mockReset()
    listPullRequests.mockResolvedValue(list())
    listPullRequestFilterSets.mockReset()
    listPullRequestFilterSets.mockResolvedValue([])
    createPullRequestFilterSet.mockReset()
  })

  afterEach(() => {
    for (const wrapper of mounted.splice(0)) wrapper.unmount()
    vi.restoreAllMocks()
  })

  it('opens the PR view when the filter sets arrive while the view loads and drop a set the address names', async () => {
    const sets = deferred<PullRequestFilterSet[]>()
    listPullRequestFilterSets.mockReturnValue(sets.promise)
    const wrapper = await openList('/pull-requests?state=merged&set=set-gone')

    await wrapper.get('[data-testid="pull-request-title"]').trigger('click')
    await flushPromises()
    sets.resolve([])
    await flushPromises()
    viewCode.resolve(Empty)
    await flushPromises()

    expect(router.currentRoute.value.name).toBe('pull-request-view')
    expect(router.currentRoute.value.query).toEqual(viewQuery)
  })

  it('opens the PR view when a saved filter set returns while the view loads', async () => {
    const created = deferred<PullRequestFilterSet>()
    createPullRequestFilterSet.mockReturnValue(created.promise)
    const wrapper = await openList('/pull-requests?state=merged')

    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="pull-requests-filter-set-save-new"]').trigger('click')
    await wrapper.get('[data-testid="pull-requests-filter-set-name"]').setValue('Merged')
    await wrapper.get('form').trigger('submit')
    await wrapper.get('[data-testid="pull-request-title"]').trigger('click')
    await flushPromises()
    created.resolve({
      id: 'set-2',
      name: 'Merged',
      filters: { clientId: null, search: null, states: ['merged'], provider: null, owner: null, repositories: null, authors: null, vote: null, areaPath: null, team: null },
      clientAvailable: true,
      createdAt: '2026-12-01T10:00:00Z',
      updatedAt: '2026-12-01T10:00:00Z',
    })
    await flushPromises()
    viewCode.resolve(Empty)
    await flushPromises()

    expect(router.currentRoute.value.name).toBe('pull-request-view')
    expect(router.currentRoute.value.query).toEqual(viewQuery)
  })

  it('writes the filters into the address again when the code of the PR view does not load', async () => {
    const consoleError = vi.spyOn(console, 'error').mockImplementation(() => {})
    const sets = deferred<PullRequestFilterSet[]>()
    listPullRequestFilterSets.mockReturnValue(sets.promise)
    const wrapper = await openList('/pull-requests?state=merged&set=set-gone')

    await wrapper.get('[data-testid="pull-request-title"]').trigger('click')
    await flushPromises()
    sets.resolve([])
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe('/pull-requests?state=merged&set=set-gone')

    viewCode.reject(new Error('Failed to fetch dynamically imported module'))
    await flushPromises()

    expect(router.currentRoute.value.name).toBe('pull-requests')
    expect(router.currentRoute.value.query).toEqual({ state: 'merged' })
    expect(consoleError).toHaveBeenCalledWith(expect.objectContaining({ message: 'Failed to fetch dynamically imported module' }))
  })
})
