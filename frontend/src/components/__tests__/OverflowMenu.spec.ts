// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { enableAutoUnmount, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import { defineComponent, ref } from 'vue'
import OverflowMenu from '@/components/OverflowMenu.vue'

enableAutoUnmount(afterEach)

// A menu with one item that counts its choices, as the PR view uses it.
function mountMenu() {
  const chosen = ref(0)
  const wrapper = mount(defineComponent({
    components: { OverflowMenu },
    setup: () => ({ chosen }),
    template: `
      <OverflowMenu title="More actions">
        <template #default="{ close }">
          <button type="button" class="overflow-menu-item" @click="close(); chosen += 1">Close pull request</button>
        </template>
      </OverflowMenu>`,
  }), { attachTo: document.body })
  return { wrapper, chosen }
}

describe('OverflowMenu', () => {
  it('closes after the choice of an item and moves the focus to its trigger', async () => {
    const { wrapper, chosen } = mountMenu()
    await wrapper.get('.overflow-menu-trigger').trigger('click')
    const item = wrapper.get('.overflow-menu-item')
    ;(item.element as HTMLElement).focus()

    await item.trigger('click')

    expect(chosen.value).toBe(1)
    expect(wrapper.find('[role="menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(wrapper.get('.overflow-menu-trigger').element)
  })

  it('closes on Escape and moves the focus from the menu to its trigger', async () => {
    const { wrapper } = mountMenu()
    await wrapper.get('.overflow-menu-trigger').trigger('click')
    ;(wrapper.get('.overflow-menu-item').element as HTMLElement).focus()

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await wrapper.vm.$nextTick()

    expect(wrapper.find('[role="menu"]').exists()).toBe(false)
    expect(document.activeElement).toBe(wrapper.get('.overflow-menu-trigger').element)
  })
})
