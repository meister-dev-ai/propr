// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'

enableAutoUnmount(afterEach)

function mountDialog(open: boolean) {
  return mount(ConfirmDialog, {
    props: { open, message: 'Delete the webhook configuration?', confirmLabel: 'Delete' },
    attachTo: document.body,
  })
}

describe('ConfirmDialog', () => {
  it('opens as an alert dialog named by its message, with the focus on Cancel', async () => {
    const wrapper = mountDialog(true)
    await flushPromises()

    const dialog = wrapper.get('dialog')
    expect(dialog.attributes('role')).toBe('alertdialog')
    expect(document.getElementById(dialog.attributes('aria-labelledby') ?? '')?.textContent).toBe('Delete the webhook configuration?')
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel')
  })

  // The other dialogs of the app put Cancel first as a secondary button and the action last, and both take the shape of
  // the button primitives.
  it('shows Cancel as a secondary button before the confirmation', async () => {
    const wrapper = mountDialog(true)
    await flushPromises()

    const buttons = wrapper.findAll('.confirm-dialog-actions button')
    expect(buttons.map((button) => button.text())).toEqual(['Cancel', 'Delete'])
    expect(buttons.map((button) => button.classes())).toEqual([['btn-secondary'], ['btn-danger']])
  })

  it('keeps Tab and Shift+Tab inside the dialog', async () => {
    const wrapper = mountDialog(true)
    await flushPromises()
    const dialog = wrapper.get('dialog')

    await dialog.trigger('keydown', { key: 'Tab', shiftKey: true })
    expect(document.activeElement?.textContent?.trim()).toBe('Delete')
    await dialog.trigger('keydown', { key: 'Tab' })
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel')
  })

  it('sends confirm and cancel from its buttons', async () => {
    const wrapper = mountDialog(true)
    await flushPromises()

    await wrapper.get('.btn-danger').trigger('click')
    await wrapper.get('.confirm-dialog-actions button:not(.btn-danger)').trigger('click')

    expect(wrapper.emitted('confirm')).toHaveLength(1)
    expect(wrapper.emitted('cancel')).toHaveLength(1)
  })

  it('cancels on Escape and returns the focus to the control that opened it', async () => {
    const opener = document.createElement('button')
    opener.textContent = 'Delete'
    document.body.appendChild(opener)
    opener.focus()
    const wrapper = mountDialog(false)
    expect(wrapper.find('dialog').exists()).toBe(false)
    await wrapper.setProps({ open: true })
    await flushPromises()
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel')

    await wrapper.get('dialog').trigger('keydown', { key: 'Escape' })
    expect(wrapper.emitted('cancel')).toHaveLength(1)
    await wrapper.setProps({ open: false })
    await flushPromises()

    expect(wrapper.find('dialog').exists()).toBe(false)
    expect(document.activeElement).toBe(opener)
    opener.remove()
  })
})
