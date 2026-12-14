// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DOMWrapper, flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { reactive } from 'vue'
import type { ClientRole, PullRequestClient, PullRequestHubItem, PullRequestHubList } from '@/services/pullRequestHubService'

const listPullRequests = vi.fn()
const mergePullRequest = vi.fn()
const changePullRequestState = vi.fn()

vi.mock('@/services/pullRequestHubService', () => ({
  listPullRequests: (...args: unknown[]) => listPullRequests(...args),
  refreshPullRequests: vi.fn(),
  listPullRequestFilterSets: vi.fn().mockResolvedValue([]),
  createPullRequestFilterSet: vi.fn(),
  updatePullRequestFilterSet: vi.fn(),
  deletePullRequestFilterSet: vi.fn(),
}))

vi.mock('@/services/pullRequestActionsService', () => ({
  mergePullRequest: (...args: unknown[]) => mergePullRequest(...args),
  changePullRequestState: (...args: unknown[]) => changePullRequestState(...args),
}))

const route = reactive<{ name: string, query: Record<string, string> }>({ name: 'pull-requests', query: {} })

vi.mock('vue-router', () => ({
  RouterLink: { props: ['to'], template: '<a class="router-link"><slot /></a>' },
  useRoute: () => route,
  useRouter: () => ({ replace: vi.fn(() => Promise.resolve()), afterEach: () => () => {}, onError: () => () => {} }),
  onBeforeRouteLeave: () => {},
  onBeforeRouteUpdate: () => {},
}))

// The user holds the role Client user or Client administrator in Acme and Umbrella, and the role Client viewer in Initech.
// The license covers pull request actions unless a test removes the capability.
const UNLICENSED_MESSAGE = "This installation's license does not cover pull request actions. A license that includes them is required."
const session = { pullRequestActions: true }

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: (clientId: string, level: number) => clientId !== 'initech' || level < 0,
    getCapability: (key: string) => (key === 'pull-request-actions'
      ? { key, isAvailable: session.pullRequestActions, message: session.pullRequestActions ? null : UNLICENSED_MESSAGE }
      : null),
  }),
}))

import PullRequestsView from '@/features/pull-requests/views/PullRequestsView.vue'

const stubs = {
  PageWithSidebar: { template: '<div><slot name="sidebar" /><slot /></div>' },
  AppNavDrawer: { template: '<nav><slot /></nav>' },
  AppTopBar: { template: '<header><slot /></header>' },
}

const mounted: VueWrapper[] = []

function client(clientId: string, role: ClientRole | null, repositoryId = '7'): PullRequestClient {
  const names: Record<string, string> = { acme: 'Acme Corp', umbrella: 'Umbrella Corp', initech: 'Initech' }
  return {
    clientId, clientName: names[clientId]!, role, providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId,
    latestReview: null, automaticReviewsSuppressed: false, hasActiveReview: false, hasRunningReview: false,
  }
}

function item(number: number, overrides: Partial<PullRequestHubItem> = {}): PullRequestHubItem {
  return {
    key: `forgejo|https://git.example.com|7|${number}`, provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme',
    repositoryPath: 'acme/shop', repositoryName: 'shop', number, title: `Pull request ${number}`, state: 'open',
    author: { login: 'bob', displayName: 'Bob' }, createdAt: '2026-12-01T10:00:00Z', updatedAt: '2026-12-04T10:00:00Z', closedAt: null,
    sourceBranch: `feature/${number}`, targetBranch: 'main', headSha: `${number}`.padStart(40, 'c'), webUrl: null, buildStatus: 'none',
    reviewers: [], votes: 'none', clients: [client('acme', 'clientUser')], latestReview: null, areaPaths: [], teams: [],
    ...overrides,
  }
}

function list(items: PullRequestHubItem[]): PullRequestHubList {
  return {
    items,
    total: items.length,
    clients: [{ clientId: 'acme', clientName: 'Acme Corp', repositories: 1, refreshedAt: '2026-12-04T10:00:00Z', refreshing: false, failures: [], failureCount: 0, selectedRepositories: 3 }],
    facets: { owners: [], repositories: [], authors: [], areaPaths: [], teams: [] },
  }
}

async function mountView(items: PullRequestHubItem[]): Promise<VueWrapper> {
  listPullRequests.mockResolvedValue(list(items))
  const wrapper = mount(PullRequestsView, { global: { stubs }, attachTo: document.body })
  mounted.push(wrapper)
  await flushPromises()
  return wrapper
}

function dialog(): DOMWrapper<Element> {
  const element = document.body.querySelector('[data-testid="pr-batch-dialog"]')
  if (!element) throw new Error('The batch dialog is not open.')
  return new DOMWrapper(element)
}

function rowOf(wrapper: VueWrapper, number: number) {
  return wrapper.findAll('[data-testid="pull-request-row"]').find((row) => row.text().includes(`#${number}`))!
}

describe('PullRequestsView batch actions', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    route.query = {}
    session.pullRequestActions = true
  })

  afterEach(() => {
    mounted.splice(0).forEach((wrapper) => wrapper.unmount())
  })

  it('shows a checkbox on open rows and drafts that a client of the user can change, and the toolbar for a selection', async () => {
    const wrapper = await mountView([
      item(1),
      item(2, { state: 'draft' }),
      item(3, { state: 'merged' }),
      item(4, { clients: [client('initech', 'clientViewer')] }),
    ])
    expect(rowOf(wrapper, 1).get('[data-testid="pull-request-select"]').attributes('aria-label')).toBe('Select pull request #1 in acme/shop')
    expect(rowOf(wrapper, 2).find('[data-testid="pull-request-select"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="pull-requests-select-all"]').attributes('aria-label'))
      .toBe('Select all visible open pull requests and drafts that you can change')
    expect(rowOf(wrapper, 3).find('[data-testid="pull-request-select"]').exists()).toBe(false)
    expect(rowOf(wrapper, 4).find('[data-testid="pull-request-select"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pr-batch-toolbar"]').exists()).toBe(false)

    await wrapper.get('[data-testid="pull-requests-select-all"]').setValue(true)
    expect(wrapper.get('[data-testid="pr-batch-count"]').text()).toBe('2 selected')
    expect(wrapper.get('[data-testid="pr-batch-merge"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="pr-batch-message"]').text()).toBe('Merge is not possible while a draft is selected. Clear the drafts from the selection.')
    expect(wrapper.find('[data-testid="pr-batch-bypass"]').exists()).toBe(false)

    await rowOf(wrapper, 2).get('[data-testid="pull-request-select"]').setValue(false)
    expect(wrapper.get('[data-testid="pr-batch-merge"]').attributes('disabled')).toBeUndefined()
    // Escape cancels the confirmation and keeps the selection.
    await wrapper.get('[data-testid="pr-batch-merge"]').trigger('click')
    await dialog().trigger('keydown', { key: 'Escape' })
    expect(document.body.querySelector('[data-testid="pr-batch-dialog"]')).toBeNull()
    expect(wrapper.get('[data-testid="pr-batch-count"]').text()).toBe('1 selected')
    await wrapper.get('[data-testid="pr-batch-clear"]').trigger('click')
    expect(wrapper.find('[data-testid="pr-batch-toolbar"]').exists()).toBe(false)
  })

  it('leaves out the checkboxes and the batch actions without the license', async () => {
    session.pullRequestActions = false
    const wrapper = await mountView([item(1), item(2, { state: 'draft' }), item(3, { state: 'merged' })])

    expect(wrapper.find('[data-testid="pull-requests-select-all"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pull-request-select"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pr-batch-toolbar"]').exists()).toBe(false)
    expect(rowOf(wrapper, 1).findAll('td')).toHaveLength(7)
    expect(wrapper.findAll('thead th')).toHaveLength(7)
    expect(wrapper.text()).not.toContain(UNLICENSED_MESSAGE)
  })

  it('lists every row with its client in the confirmation and shows the summary with the reason of each unchanged row', async () => {
    const shared = item(2, { clients: [client('umbrella', 'clientUser', '11')] })
    const wrapper = await mountView([item(1), shared, item(3)])
    mergePullRequest
      .mockResolvedValueOnce({ applied: true, outcome: 'merged', access: null, note: null })
      .mockResolvedValueOnce({
        applied: false, code: 'revision_changed', message: 'New commits arrived after you loaded the pull request.', retryAfterSeconds: null,
        providerStatus: null, revision: null, state: null, blockers: null,
      })
      .mockResolvedValueOnce({ applied: true, outcome: 'merged', access: null, note: null })
    await wrapper.get('[data-testid="pull-requests-select-all"]').setValue(true)
    await wrapper.get('[data-testid="pr-batch-merge"]').trigger('click')

    await flushPromises()
    const confirmation = dialog()
    // As in the confirm dialog, the focus starts on Cancel, because a merge cannot be undone.
    expect(document.activeElement).toBe(confirmation.get('[data-testid="pr-batch-cancel"]').element)
    expect(confirmation.get('[data-testid="pr-batch-title"]').text()).toBe('Merge 3 pull requests')
    expect(confirmation.get('[data-testid="pr-batch-intro"]').text()).toContain('default merge strategy and branch deletion of its repository')
    const rows = confirmation.findAll('[data-testid="pr-batch-row"]')
    expect(rows.map((row) => row.get('[data-testid="pr-batch-row-title"]').text())).toEqual(['Pull request 1', 'Pull request 2', 'Pull request 3'])
    expect(rows[1]!.get('[data-testid="pr-batch-row-client"]').text()).toBe('Umbrella Corp')
    expect(rows[1]!.get('[data-testid="pr-batch-row-head"]').text()).toBe('Head ccccccc')

    await confirmation.get('[data-testid="pr-batch-run"]').trigger('submit')
    await flushPromises()
    expect(dialog().get('[data-testid="pr-batch-summary"]').text()).toBe('2 merged · 1 not changed')
    const unchanged = dialog().findAll('[data-testid="pr-batch-row"]')[1]!
    expect(unchanged.get('[data-testid="pr-batch-row-status"]').text()).toBe('Not changed')
    expect(unchanged.get('[data-testid="pr-batch-row-message"]').text()).toBe('revision_changed New commits arrived after you loaded the pull request.')
    // The list is read again after the batch.
    expect(listPullRequests).toHaveBeenCalledTimes(2)

    await dialog().get('[data-testid="pr-batch-done"]').trigger('click')
    expect(document.body.querySelector('[data-testid="pr-batch-dialog"]')).toBeNull()
    expect(wrapper.get('[data-testid="pr-batch-count"]').text()).toBe('1 selected')
  })

  it('asks for one reason before it completes Azure DevOps pull requests with a bypass', async () => {
    const ado = (number: number) => item(number, {
      key: `azureDevOps|https://dev.azure.com|repo-propr|${number}`, provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com',
      clients: [client('acme', 'clientAdministrator', 'repo-propr')],
    })
    const wrapper = await mountView([ado(1187), ado(1196)])
    mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note: null })
    await wrapper.get('[data-testid="pull-requests-select-all"]').setValue(true)
    expect(wrapper.get('[data-testid="pr-batch-merge"]').text()).toBe('Complete')
    await wrapper.get('[data-testid="pr-batch-bypass"]').trigger('click')

    await flushPromises()
    expect(dialog().get('[data-testid="pr-batch-title"]').text()).toBe('Complete 2 pull requests with a bypass of branch policies')
    // The bypass needs a reason before it can start, so the focus starts in the field of the reason.
    expect(document.activeElement).toBe(dialog().get('[data-testid="pr-batch-bypass-reason"]').element)
    expect(dialog().get('[data-testid="pr-batch-intro"]').text()).toContain('default merge strategy and branch deletion of its repository')
    expect(dialog().get('[data-testid="pr-batch-run"]').attributes('disabled')).toBeDefined()
    await dialog().get('[data-testid="pr-batch-bypass-reason"]').setValue('Hotfix for the release.')
    await dialog().get('[data-testid="pr-batch-run"]').trigger('submit')
    await flushPromises()

    expect(mergePullRequest).toHaveBeenCalledTimes(2)
    expect(mergePullRequest.mock.calls[1]![2]).toEqual({ headSha: `${1196}`.padStart(40, 'c'), bypassPolicies: true, bypassReason: 'Hotfix for the release.' })
    expect(dialog().get('[data-testid="pr-batch-summary"]').text()).toBe('2 completed')
  })

  it('moves the focus to the checkbox of the table header when a batch changed every selected pull request', async () => {
    const wrapper = await mountView([item(1), item(2), item(3)])
    mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note: null })
    await rowOf(wrapper, 1).get('[data-testid="pull-request-select"]').setValue(true)
    await rowOf(wrapper, 2).get('[data-testid="pull-request-select"]').setValue(true)
    const open = wrapper.get('[data-testid="pr-batch-merge"]')
    ;(open.element as HTMLElement).focus()
    await open.trigger('click')
    listPullRequests.mockResolvedValue(list([item(3)]))
    await dialog().get('[data-testid="pr-batch-run"]').trigger('submit')
    await flushPromises()
    expect(dialog().get('[data-testid="pr-batch-summary"]').text()).toBe('2 merged')
    expect(wrapper.find('[data-testid="pr-batch-toolbar"]').exists()).toBe(false)

    await dialog().get('[data-testid="pr-batch-done"]').trigger('click')
    await flushPromises()
    expect(document.activeElement).toBe(wrapper.get('[data-testid="pull-requests-select-all"]').element)
  })

  it('moves the focus to the title of the view when the list has no selectable row after the batch', async () => {
    const wrapper = await mountView([item(1)])
    changePullRequestState.mockResolvedValue({ applied: true, outcome: 'closed', access: null, note: null })
    await wrapper.get('[data-testid="pull-requests-select-all"]').setValue(true)
    await wrapper.get('[data-testid="pr-batch-close"]').trigger('click')
    listPullRequests.mockResolvedValue(list([]))
    await dialog().get('[data-testid="pr-batch-run"]').trigger('submit')
    await flushPromises()

    await dialog().get('[data-testid="pr-batch-done"]').trigger('click')
    await flushPromises()
    expect(document.activeElement).toBe(wrapper.get('h2.view-title').element)
  })

  it('moves the focus to the title of the view when the summary closes before the list read after the batch returns', async () => {
    const wrapper = await mountView([item(1)])
    changePullRequestState.mockResolvedValue({ applied: true, outcome: 'closed', access: null, note: null })
    await wrapper.get('[data-testid="pull-requests-select-all"]').setValue(true)
    await wrapper.get('[data-testid="pr-batch-close"]').trigger('click')
    let answer!: (value: PullRequestHubList) => void
    listPullRequests.mockReturnValue(new Promise<PullRequestHubList>((resolve) => { answer = resolve }))
    await dialog().get('[data-testid="pr-batch-run"]').trigger('submit')
    await flushPromises()

    // The checkbox of the table header still belongs to the earlier list.
    expect(wrapper.find('[data-testid="pull-requests-select-all"]').exists()).toBe(true)
    await dialog().get('[data-testid="pr-batch-done"]').trigger('click')
    await flushPromises()
    const title = wrapper.get('h2.view-title').element
    expect(document.activeElement).toBe(title)

    answer(list([]))
    await flushPromises()
    expect(wrapper.find('[data-testid="pull-requests-select-all"]').exists()).toBe(false)
    expect(document.activeElement).toBe(title)
  })

  it('stops at a throttled refusal and shows the wait before the batch can start again', async () => {
    const wrapper = await mountView([item(1), item(2), item(3)])
    mergePullRequest
      .mockResolvedValueOnce({ applied: true, outcome: 'merged', access: null, note: null })
      .mockResolvedValueOnce({
        applied: false, code: 'throttled', message: 'Forgejo limits the requests of your token.', retryAfterSeconds: 30,
        providerStatus: 429, revision: null, state: null, blockers: null,
      })
    await wrapper.get('[data-testid="pull-requests-select-all"]').setValue(true)
    await wrapper.get('[data-testid="pr-batch-merge"]').trigger('click')
    await dialog().get('[data-testid="pr-batch-run"]').trigger('submit')
    await flushPromises()

    expect(mergePullRequest).toHaveBeenCalledTimes(2)
    expect(dialog().get('[data-testid="pr-batch-summary"]').text()).toBe('1 merged · 1 not changed · 1 not started')
    expect(dialog().findAll('[data-testid="pr-batch-row-status"]').map((status) => status.text())).toEqual(['Merged', 'Not changed', 'Not started'])
    expect(dialog().get('[data-testid="pr-batch-wait"]').text()).toMatch(/^The provider limits the changes through your token and refused #2, so ProPR stopped the batch\. Wait 30 seconds, until .+, and then start the batch again/)
  })
})
