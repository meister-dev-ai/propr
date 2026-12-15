// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it } from 'vitest'
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { h } from 'vue'
import FilterPanelMenu from '@/components/FilterPanelMenu.vue'

const mounted: VueWrapper[] = []

function mountMenu(chips = [{ key: 'kind', label: 'Kind: Bug' }]) {
  const wrapper = mount(FilterPanelMenu, {
    props: { chips, testId: 'menu' },
    slots: { default: () => h('label', ['Kind', h('select', { 'data-testid': 'field' }, [h('option', { value: '' }, 'All')])]) },
    attachTo: document.body,
  })
  mounted.push(wrapper)
  return wrapper
}

describe('FilterPanelMenu', () => {
  afterEach(() => {
    for (const wrapper of mounted.splice(0)) wrapper.unmount()
  })

  it('opens the panel with the focus on its first field and closes it on Escape with the focus on the trigger', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="menu"]')
    expect(wrapper.find('[data-testid="menu-panel"]').exists()).toBe(false)

    await trigger.trigger('click')
    await flushPromises()
    expect(trigger.attributes('aria-expanded')).toBe('true')
    expect(document.activeElement).toBe(wrapper.get('[data-testid="field"]').element)

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await flushPromises()
    expect(wrapper.find('[data-testid="menu-panel"]').exists()).toBe(false)
    expect(document.activeElement).toBe(trigger.element)
  })

  it('closes the panel on a click outside it and keeps it open on a click inside it', async () => {
    const wrapper = mountMenu()
    await wrapper.get('[data-testid="menu"]').trigger('click')
    await flushPromises()

    wrapper.get('[data-testid="field"]').element.dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await flushPromises()
    expect(wrapper.find('[data-testid="menu-panel"]').exists()).toBe(true)

    document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await flushPromises()
    expect(wrapper.find('[data-testid="menu-panel"]').exists()).toBe(false)
  })

  it('counts the active filters on the trigger and reports the removal of a chip', async () => {
    const wrapper = mountMenu([{ key: 'kind', label: 'Kind: Bug' }, { key: 'impact', label: 'Impact: High' }])

    expect(wrapper.get('[data-testid="menu-count"]').text()).toBe('2')
    expect(wrapper.get('[data-testid="menu"]').attributes('aria-label')).toBe('Filters, 2 active')
    const chips = wrapper.findAll('[data-testid="menu-chip"]')
    expect(chips.map((chip) => chip.attributes('aria-label'))).toEqual(['Remove the filter Kind: Bug', 'Remove the filter Impact: High'])

    await chips[1]!.trigger('click')
    expect(wrapper.emitted('remove')).toEqual([['impact']])
  })

  it('places the panel at its trigger within the viewport and again after a change of the window size', async () => {
    const wrapper = mountMenu()
    const trigger = wrapper.get('[data-testid="menu"]')
    const rect = (left: number, top: number, width: number, height: number) =>
      ({ left, top, right: left + width, bottom: top + height, width, height, x: left, y: top, toJSON: () => ({}) }) as DOMRect
    trigger.element.getBoundingClientRect = () => rect(100, 40, 100, 30)
    Object.defineProperty(document.documentElement, 'clientWidth', { configurable: true, value: 320 })
    Object.defineProperty(document.documentElement, 'clientHeight', { configurable: true, value: 600 })
    try {
      await trigger.trigger('click')
      await flushPromises()
      const panel = wrapper.get('[data-testid="menu-panel"]')
      expect(panel.attributes('style')).toContain('top: 76px')

      Object.defineProperty(panel.element, 'offsetWidth', { configurable: true, value: 256 })
      window.dispatchEvent(new Event('resize'))
      await flushPromises()
      expect(panel.attributes('style')).toContain('left: 8px')
      expect(panel.attributes('style')).toContain('max-height: 516px')
    } finally {
      delete (document.documentElement as unknown as Record<string, unknown>).clientWidth
      delete (document.documentElement as unknown as Record<string, unknown>).clientHeight
    }
  })

  it('moves the focus to the next chip after the removal of a chip, and to the trigger after the removal of the last chip', async () => {
    const wrapper = mountMenu([{ key: 'kind', label: 'Kind: Bug' }, { key: 'impact', label: 'Impact: High' }])
    const chip = (index: number) => wrapper.findAll<HTMLButtonElement>('[data-testid="menu-chip"]')[index]!

    chip(0).element.focus()
    await chip(0).trigger('click')
    await wrapper.setProps({ chips: [{ key: 'impact', label: 'Impact: High' }] })
    await flushPromises()
    expect(document.activeElement).toBe(chip(0).element)
    expect(chip(0).attributes('data-key')).toBe('impact')

    await chip(0).trigger('click')
    await wrapper.setProps({ chips: [] })
    await flushPromises()
    expect(document.activeElement).toBe(wrapper.get('[data-testid="menu"]').element)
  })

  it('keeps the focus when the parent keeps the chip', async () => {
    const chips = [{ key: 'kind', label: 'Kind: Bug' }]
    const wrapper = mountMenu(chips)
    const chip = wrapper.get<HTMLButtonElement>('[data-testid="menu-chip"]')

    chip.element.focus()
    await chip.trigger('click')
    await wrapper.setProps({ chips: [...chips] })
    await flushPromises()
    expect(document.activeElement).toBe(chip.element)
  })

  it('shows neither a count nor chips without an active filter', () => {
    const wrapper = mountMenu([])

    expect(wrapper.find('[data-testid="menu-count"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="menu-chip"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="menu"]').attributes('aria-label')).toBe('Filters')
  })
})
