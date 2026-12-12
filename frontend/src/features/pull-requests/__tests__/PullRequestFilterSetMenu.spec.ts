// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import PullRequestFilterSetMenu from '@/features/pull-requests/components/PullRequestFilterSetMenu.vue'
import type { PullRequestFilterSet } from '@/services/pullRequestHubService'

function filterSet(id: string, name: string): PullRequestFilterSet {
  return {
    id,
    name,
    filters: { clientId: null, search: null, states: null, provider: null, owner: null, repositories: null, authors: null, vote: null, areaPath: null, team: null },
    clientAvailable: true,
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-01T10:00:00Z',
  }
}

function mountMenu() {
  const sets = [filterSet('set-1', 'Payments'), filterSet('set-2', 'Web')]
  return mount(PullRequestFilterSetMenu, {
    attachTo: document.body,
    props: {
      sets,
      selected: sets[1]!,
      changed: false,
      busy: false,
      error: null,
      create: () => Promise.resolve(true),
      rename: () => Promise.resolve(true),
      overwrite: () => Promise.resolve(true),
      remove: () => Promise.resolve(true),
    },
  })
}

describe('PullRequestFilterSetMenu', () => {
  enableAutoUnmount(afterEach)

  it('lists the sets as buttons in a plain list and marks the applied set as the current one', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="pull-requests-filter-sets"]')
    expect(trigger.attributes('aria-expanded')).toBe('false')

    await trigger.trigger('click')

    const panel = wrapper.get('[data-testid="pull-requests-filter-set-menu"]')
    expect(trigger.attributes('aria-expanded')).toBe('true')
    expect(trigger.attributes('aria-controls')).toBe(panel.attributes('id'))
    expect(wrapper.find('[role="menu"]').exists()).toBe(false)
    const items = panel.findAll('li > button[data-testid="pull-requests-filter-set"]')
    expect(items.map((item) => item.text())).toEqual(['Payments', 'Web'])
    expect(items.map((item) => item.attributes('aria-current'))).toEqual([undefined, 'true'])
  })

  it('closes on Escape and returns the focus to the button that opened it', async () => {
    const wrapper = mountMenu()
    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')
    const item = wrapper.get<HTMLButtonElement>('[data-testid="pull-requests-filter-set"]')
    item.element.focus()

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await wrapper.vm.$nextTick()

    expect(wrapper.find('[data-testid="pull-requests-filter-set-menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(wrapper.get('[data-testid="pull-requests-filter-sets"]').element)
  })

  it('returns the focus to the button when an action in the panel closes it', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="pull-requests-filter-sets"]')

    await trigger.trigger('click')
    const item = wrapper.get<HTMLButtonElement>('[data-testid="pull-requests-filter-set"]')
    item.element.focus()
    await item.trigger('click')
    expect(wrapper.emitted('apply')).toHaveLength(1)
    expect(wrapper.find('[data-testid="pull-requests-filter-set-menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(trigger.element)

    await trigger.trigger('click')
    await wrapper.get('[data-testid="pull-requests-filter-set-save-new"]').trigger('click')
    const name = wrapper.get<HTMLInputElement>('[data-testid="pull-requests-filter-set-name"]')
    await name.setValue('Payments open')
    name.element.focus()
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.find('[data-testid="pull-requests-filter-set-menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(trigger.element)
  })

  it('closes on a click outside the panel without moving the focus', async () => {
    const outside = document.createElement('input')
    document.body.appendChild(outside)
    const wrapper = mountMenu()
    await wrapper.get('[data-testid="pull-requests-filter-sets"]').trigger('click')

    outside.focus()
    outside.click()
    await wrapper.vm.$nextTick()

    expect(wrapper.find('[data-testid="pull-requests-filter-set-menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(outside)
    outside.remove()
  })
})
