// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import type { PullRequestClient, PullRequestHubItem } from '@/services/pullRequestHubService'

const startPullRequestReview = vi.fn()
const stopPullRequestReview = vi.fn()
const roles = new Map<string, number>()

vi.mock('@/services/pullRequestHubService', () => ({
  startPullRequestReview: (...args: unknown[]) => startPullRequestReview(...args),
  stopPullRequestReview: (...args: unknown[]) => stopPullRequestReview(...args),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: (clientId: string, minRole: number) => roles.has(clientId) && roles.get(clientId)! >= minRole,
  }),
}))

import PullRequestRowActions from '@/features/pull-requests/components/PullRequestRowActions.vue'

const VIEWER = -1
const USER = 0

function client(clientId: string, clientName: string, overrides: Partial<PullRequestClient> = {}): PullRequestClient {
  return {
    clientId,
    clientName,
    role: null,
    providerScopePath: 'https://git.example.com',
    providerProjectKey: 'acme',
    repositoryId: '7',
    latestReview: null,
    automaticReviewsSuppressed: false,
    hasActiveReview: false,
    hasRunningReview: false,
    ...overrides,
  }
}

function item(clients: PullRequestClient[], overrides: Partial<PullRequestHubItem> = {}): PullRequestHubItem {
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
    author: null,
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-04T10:00:00Z',
    closedAt: null,
    sourceBranch: 'feature/cart',
    targetBranch: 'main',
    headSha: 'a1',
    webUrl: null,
    buildStatus: 'none',
    reviewers: [],
    votes: 'none',
    clients,
    latestReview: null,
    areaPaths: [],
    teams: [],
    ...overrides,
  }
}

function running(clientId: string, status: 'pending' | 'processing' | 'budgetHeld' | 'budgetExceeded' | 'admissionHeld' | 'completed' | 'stopped' = 'processing') {
  return { jobId: `job-${clientId}`, clientId, status, submittedAt: '2026-12-04T10:05:00Z', headSha: 'a1' } as const
}

describe('PullRequestRowActions', () => {
  // Each mounted component listens on the document; unmounting removes the listeners between the tests.
  enableAutoUnmount(afterEach)

  beforeEach(() => {
    startPullRequestReview.mockReset()
    stopPullRequestReview.mockReset()
    roles.clear()
  })

  it('starts the review at once when one client of the user may start it', async () => {
    roles.set('client-a', VIEWER)
    roles.set('client-b', USER)
    startPullRequestReview.mockResolvedValue({ outcome: 'submitted', jobId: 'job-9' })
    const beta = client('client-b', 'Beta')
    const wrapper = mount(PullRequestRowActions, { props: { item: item([client('client-a', 'Alpha'), beta]) } })

    await wrapper.get('[data-testid="pull-request-start"]').trigger('click')
    await flushPromises()

    expect(wrapper.find('[data-testid="pull-request-start-menu"]').exists()).toBe(false)
    expect(startPullRequestReview).toHaveBeenCalledWith(beta, 42)
    expect(wrapper.emitted('message')).toEqual([[null], [{ text: 'Review queued in Beta.', isError: false, clientId: 'client-b' }]])
    expect(wrapper.emitted('changed')).toHaveLength(1)
  })

  it('opens a choice of clients when several clients of the user may start the review', async () => {
    roles.set('client-a', USER)
    roles.set('client-b', USER)
    startPullRequestReview.mockResolvedValue({ outcome: 'submitted', jobId: 'job-9' })
    const alpha = client('client-a', 'Alpha')
    const wrapper = mount(PullRequestRowActions, { props: { item: item([alpha, client('client-b', 'Beta')]) } })

    await wrapper.get('[data-testid="pull-request-start"]').trigger('click')

    expect(startPullRequestReview).not.toHaveBeenCalled()
    const choices = wrapper.findAll('[data-testid="pull-request-start-client"]')
    expect(choices.map((choice) => choice.text())).toEqual(['Alpha', 'Beta'])

    await choices[0]!.trigger('click')
    await flushPromises()

    expect(startPullRequestReview).toHaveBeenCalledWith(alpha, 42)
    expect(wrapper.find('[data-testid="pull-request-start-menu"]').exists()).toBe(false)
  })

  it('lists the clients as plain buttons and moves the focus to the first one when the choice opens', async () => {
    roles.set('client-a', USER)
    roles.set('client-b', USER)
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha'), client('client-b', 'Beta')]) },
      attachTo: document.body,
    })
    const trigger = wrapper.get('[data-testid="pull-request-start"]')

    await trigger.trigger('click')
    await flushPromises()

    const list = wrapper.get('[data-testid="pull-request-start-menu"]')
    expect(list.element.tagName).toBe('UL')
    expect(wrapper.find('[role="menu"]').exists()).toBe(false)
    expect(wrapper.find('[role="menuitem"]').exists()).toBe(false)
    expect(trigger.attributes('aria-haspopup')).toBeUndefined()
    expect(trigger.attributes('aria-expanded')).toBe('true')
    expect(trigger.attributes('aria-controls')).toBe(list.attributes('id'))
    expect(document.activeElement).toBe(wrapper.findAll('[data-testid="pull-request-start-client"]')[0]!.element)
  })

  it('closes the choice on Escape and returns the focus to the button that opened it', async () => {
    roles.set('client-a', USER)
    roles.set('client-b', USER)
    const wrapper = mount(PullRequestRowActions, {
      props: {
        item: item([
          client('client-a', 'Alpha', { latestReview: running('client-a') }),
          client('client-b', 'Beta', { latestReview: running('client-b') }),
        ]),
      },
      attachTo: document.body,
    })
    const trigger = wrapper.get('[data-testid="pull-request-stop"]')

    await trigger.trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="pull-request-stop-menu"]').exists()).toBe(true)

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await flushPromises()

    expect(wrapper.find('[data-testid="pull-request-stop-menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(trigger.element)
    expect(stopPullRequestReview).not.toHaveBeenCalled()
  })

  it('closes the choice of one row when the trigger of another row is clicked', async () => {
    roles.set('client-a', USER)
    roles.set('client-b', USER)
    const clients = [
      client('client-a', 'Alpha', { latestReview: running('client-a') }),
      client('client-b', 'Beta', { latestReview: running('client-b') }),
    ]
    const first = mount(PullRequestRowActions, { props: { item: item(clients) }, attachTo: document.body })
    const second = mount(PullRequestRowActions, { props: { item: item(clients, { number: 43 }) }, attachTo: document.body })

    await first.get('[data-testid="pull-request-start"]').trigger('click')
    await flushPromises()
    expect(first.find('[data-testid="pull-request-start-menu"]').exists()).toBe(true)

    await second.get('[data-testid="pull-request-stop"]').trigger('click')
    await flushPromises()

    expect(first.find('[data-testid="pull-request-start-menu"]').exists()).toBe(false)
    expect(second.find('[data-testid="pull-request-stop-menu"]').exists()).toBe(true)
  })

  it('offers no start to a viewer or for a merged pull request', () => {
    roles.set('client-a', VIEWER)
    const asViewer = mount(PullRequestRowActions, { props: { item: item([client('client-a', 'Alpha')]) } })
    expect(asViewer.find('[data-testid="pull-request-start"]').exists()).toBe(false)

    roles.set('client-a', USER)
    const merged = mount(PullRequestRowActions, { props: { item: item([client('client-a', 'Alpha')], { state: 'merged' }) } })
    expect(merged.find('[data-testid="pull-request-start"]').exists()).toBe(false)
  })

  it('reports the reason of a refused start as an error and keeps the list as it is', async () => {
    roles.set('client-a', USER)
    startPullRequestReview.mockResolvedValue({ outcome: 'notAuthorized', reason: 'No configuration covers the coordinates.' })
    const wrapper = mount(PullRequestRowActions, { props: { item: item([client('client-a', 'Alpha')]) } })

    await wrapper.get('[data-testid="pull-request-start"]').trigger('click')
    await flushPromises()

    expect(wrapper.emitted('message')!.at(-1)).toEqual([{ text: 'No configuration covers the coordinates.', isError: true, clientId: 'client-a' }])
    expect(wrapper.emitted('changed')).toBeUndefined()
  })

  // The row keeps an error until the next action, which starts by removing it.
  it('removes the message of the previous action when the next action starts', async () => {
    roles.set('client-a', USER)
    startPullRequestReview
      .mockResolvedValueOnce({ outcome: 'notAuthorized', reason: 'No configuration covers the coordinates.' })
      .mockResolvedValueOnce({ outcome: 'submitted', jobId: 'job-9' })
    const wrapper = mount(PullRequestRowActions, { props: { item: item([client('client-a', 'Alpha')]) } })

    await wrapper.get('[data-testid="pull-request-start"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="pull-request-start"]').trigger('click')
    await flushPromises()

    expect(wrapper.emitted('message')).toEqual([
      [null],
      [{ text: 'No configuration covers the coordinates.', isError: true, clientId: 'client-a' }],
      [null],
      [{ text: 'Review queued.', isError: false, clientId: 'client-a' }],
    ])
  })

  it('shows Start and Stop as icon buttons whose accessible name states the action', () => {
    roles.set('client-a', USER)
    roles.set('client-b', USER)
    const single = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a') })]) },
    })
    const start = single.get('[data-testid="pull-request-start"]')
    expect(start.text()).toBe('')
    expect(start.attributes('aria-label')).toBe('Start a review in Alpha')
    expect(start.attributes('title')).toBe('Start a review in Alpha')
    expect(single.get('[data-testid="pull-request-stop"]').text()).toBe('')

    const several = mount(PullRequestRowActions, {
      props: {
        item: item([
          client('client-a', 'Alpha', { latestReview: running('client-a') }),
          client('client-b', 'Beta', { latestReview: running('client-b') }),
        ]),
      },
    })
    expect(several.get('[data-testid="pull-request-start"]').attributes('aria-label')).toBe('Start a review: choose the client that starts it')
    expect(several.get('[data-testid="pull-request-stop"]').attributes('aria-label')).toBe('Stop a review: choose the client whose review stops')
  })

  it.each(['pending', 'processing', 'budgetHeld', 'budgetExceeded', 'admissionHeld'] as const)('offers a stop while the latest review of a client is %s', (status) => {
    roles.set('client-a', USER)
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a', status) })]) },
    })

    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(true)
  })

  it.each(['completed', 'stopped'] as const)('offers no stop when the latest review is %s', (status) => {
    roles.set('client-a', USER)
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a', status) })]) },
    })

    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(false)
  })

  // The newer review of Alpha completed while an older review still runs. The stop of Alpha stops every unfinished
  // review of the pull request, so the row offers it from the reported unfinished review.
  it('offers a stop while an older review runs after the latest review of a client has completed', async () => {
    roles.set('client-a', USER)
    stopPullRequestReview.mockResolvedValue({ stoppedJobIds: ['job-older'], headSha: 'a1' })
    const alpha = client('client-a', 'Alpha', { latestReview: running('client-a', 'completed'), hasActiveReview: true })
    const wrapper = mount(PullRequestRowActions, { props: { item: item([alpha]) } })

    await wrapper.get('[data-testid="pull-request-stop"]').trigger('click')
    await flushPromises()

    expect(stopPullRequestReview).toHaveBeenCalledWith(alpha, 42)
    expect(wrapper.emitted('changed')).toHaveLength(1)
  })

  it('offers no stop in a client where the user is a viewer', () => {
    roles.set('client-a', VIEWER)
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a') })]) },
    })

    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(false)
  })

  it('stops the review and asks for the list again', async () => {
    roles.set('client-a', USER)
    stopPullRequestReview.mockResolvedValue({ stoppedJobIds: ['job-client-a'], headSha: 'a1' })
    const alpha = client('client-a', 'Alpha', { latestReview: running('client-a') })
    const wrapper = mount(PullRequestRowActions, { props: { item: item([alpha]) } })

    await wrapper.get('[data-testid="pull-request-stop"]').trigger('click')
    await flushPromises()

    expect(stopPullRequestReview).toHaveBeenCalledWith(alpha, 42)
    expect(wrapper.emitted('message')!.at(-1)).toEqual([{
      text: 'Review stopped. ProPR starts no automatic review of this pull request until the next push.',
      isError: false,
      clientId: 'client-a',
    }])
    expect(wrapper.emitted('changed')).toHaveLength(1)
  })

  it('states the pause when no review was running at the stop', async () => {
    roles.set('client-a', USER)
    roles.set('client-b', USER)
    stopPullRequestReview.mockResolvedValue({ stoppedJobIds: [], headSha: 'a1' })
    const beta = client('client-b', 'Beta', { latestReview: running('client-b') })
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a') }), beta]) },
    })

    await wrapper.get('[data-testid="pull-request-stop"]').trigger('click')
    await wrapper.findAll('[data-testid="pull-request-stop-client"]')[1]!.trigger('click')
    await flushPromises()

    expect(stopPullRequestReview).toHaveBeenCalledWith(beta, 42)
    expect(wrapper.emitted('message')!.at(-1)).toEqual([{
      text: 'No review was running in Beta. ProPR starts no automatic review of this pull request until the next push.',
      isError: false,
      clientId: 'client-b',
    }])
  })

  it('describes the stop in the tooltip of the button', () => {
    roles.set('client-a', USER)
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a') })]) },
    })

    const stop = wrapper.get('[data-testid="pull-request-stop"]')
    expect(stop.attributes('title')).toBe('Stop the review. ProPR starts no automatic review of this pull request until the next push.')
    expect(stop.attributes('aria-label')).toBe('Stop the review. ProPR starts no automatic review of this pull request until the next push.')
  })

  it('reports an error of the stop as an error', async () => {
    roles.set('client-a', USER)
    stopPullRequestReview.mockRejectedValue(new Error('The review could not be stopped.'))
    const wrapper = mount(PullRequestRowActions, {
      props: { item: item([client('client-a', 'Alpha', { latestReview: running('client-a') })]) },
    })

    await wrapper.get('[data-testid="pull-request-stop"]').trigger('click')
    await flushPromises()

    expect(wrapper.emitted('message')!.at(-1)).toEqual([{ text: 'The review could not be stopped.', isError: true, clientId: 'client-a' }])
    expect(wrapper.emitted('changed')).toBeUndefined()
  })
})
