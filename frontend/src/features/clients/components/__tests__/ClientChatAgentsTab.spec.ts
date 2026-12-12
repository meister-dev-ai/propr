// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ClientChatAgentsTab from '../ClientChatAgentsTab.vue'
import { useSession } from '@/composables/useSession'
import { chatSettings } from '@/features/chat/__tests__/chatSettingsFixtures'
import { ChatSettingsError } from '@/services/chatSettingsService'

const { getChatSettings, listAiDefinitions } = vi.hoisted(() => ({ getChatSettings: vi.fn(), listAiDefinitions: vi.fn() }))

vi.mock('@/services/chatSettingsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/chatSettingsService')>()),
  getChatSettings,
}))
vi.mock('@/services/aiDefinitionsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/aiDefinitionsService')>()),
  listAiDefinitions,
}))

describe('ClientChatAgentsTab', () => {
  beforeEach(() => {
    vi.resetAllMocks()
    useSession().setLicensingState('commercial', [])
    listAiDefinitions.mockResolvedValue([])
    getChatSettings.mockResolvedValue(chatSettings())
  })

  it('reads nothing before the tab is open and offers the repositories of the client in the editor', async () => {
    const wrapper = mount(ClientChatAgentsTab, { props: { clientId: 'client-1', active: false } })
    await flushPromises()
    expect(listAiDefinitions).not.toHaveBeenCalled()
    expect(getChatSettings).not.toHaveBeenCalled()

    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(listAiDefinitions).toHaveBeenCalledWith({ kind: 'client', id: 'client-1' })
    await wrapper.get('[data-testid="ai-definition-add-instruction"]').trigger('click')
    expect(wrapper.findAll('[data-testid="ai-definition-repository"]').map((entry) => entry.attributes('data-repository')))
      .toEqual(['acme/shop', 'acme/billing', 'acme/tools'])
  })

  it('says that the choices are from the last read when a later read of the settings fails', async () => {
    const wrapper = mount(ClientChatAgentsTab, { props: { clientId: 'client-1', active: true } })
    await flushPromises()
    getChatSettings.mockRejectedValue(new ChatSettingsError('Not now', 500, null, null))
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(wrapper.find('[data-testid="client-chat-agents-settings-outdated"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="client-chat-agents-settings-error"]').exists()).toBe(false)
  })

  it('keeps the definitions editable while the tenant forbids chat or the settings are unavailable', async () => {
    getChatSettings.mockResolvedValue(chatSettings({ chatAllowed: false, models: [], scope: null }))
    const forbidden = mount(ClientChatAgentsTab, { props: { clientId: 'client-1', active: true } })
    await flushPromises()
    expect(forbidden.find('[data-testid="client-chat-agents-disabled"]').exists()).toBe(true)
    expect(forbidden.get('[data-testid="ai-definition-add-skill"]').attributes('disabled')).toBeUndefined()

    getChatSettings.mockRejectedValue(new ChatSettingsError('Not now', 500, null, null))
    const failed = mount(ClientChatAgentsTab, { props: { clientId: 'client-1', active: true } })
    await flushPromises()
    expect(failed.find('[data-testid="client-chat-agents-settings-error"]').exists()).toBe(true)
    expect(failed.get('[data-testid="ai-definition-add-skill"]').attributes('disabled')).toBeUndefined()
  })
})
