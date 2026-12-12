// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import { nextTick } from 'vue'
import PullRequestThreadStatusMenu from '@/features/pull-requests/components/PullRequestThreadStatusMenu.vue'

const mounted: VueWrapper[] = []

function mountMenu(): VueWrapper {
  const wrapper = mount(PullRequestThreadStatusMenu, {
    props: { status: 'Active', choices: [{ status: 'active', label: 'Active' }, { status: 'fixed', label: 'Fixed' }] },
    attachTo: document.body,
  })
  mounted.push(wrapper)
  return wrapper
}

describe('PullRequestThreadStatusMenu', () => {
  afterEach(() => {
    mounted.splice(0).forEach((wrapper) => wrapper.unmount())
  })

  it('shows the statuses as a list of buttons with the current status pressed', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="thread-status-menu"]')

    await trigger.trigger('click')

    expect(trigger.attributes('aria-expanded')).toBe('true')
    expect(trigger.attributes('aria-haspopup')).toBeUndefined()
    expect(wrapper.find('[role="menu"]').exists()).toBe(false)
    expect(wrapper.findAll('[data-testid="thread-status-choice"]').map((choice) => choice.attributes('aria-pressed'))).toEqual(['true', 'false'])
  })

  it('closes on Escape and returns the focus to the chip', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="thread-status-menu"]')
    await trigger.trigger('click')
    ;(wrapper.findAll('[data-testid="thread-status-choice"]')[1]!.element as HTMLButtonElement).focus()

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await nextTick()

    expect(wrapper.find('[data-testid="thread-status-choice"]').exists()).toBe(false)
    expect(document.activeElement).toBe(trigger.element)
  })

  it('closes when the list of another thread opens', async () => {
    const first = mountMenu()
    const second = mountMenu()
    await first.get('[data-testid="thread-status-menu"]').trigger('click')

    await second.get('[data-testid="thread-status-menu"]').trigger('click')

    expect(first.find('[data-testid="thread-status-choice"]').exists()).toBe(false)
    expect(second.findAll('[data-testid="thread-status-choice"]')).toHaveLength(2)
  })

  it('emits a new status, closes and returns the focus to the chip', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="thread-status-menu"]')
    await trigger.trigger('click')

    await wrapper.findAll('[data-testid="thread-status-choice"]')[1]!.trigger('click')

    expect(wrapper.emitted('select')).toEqual([['fixed']])
    expect(wrapper.find('[data-testid="thread-status-choice"]').exists()).toBe(false)
    expect(document.activeElement).toBe(trigger.element)
  })
})
