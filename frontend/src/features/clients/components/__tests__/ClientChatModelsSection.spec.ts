// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import ClientChatModelsSection from '../ClientChatModelsSection.vue'
import { chatSettings, modelCandidate } from '@/features/chat/__tests__/chatSettingsFixtures'
import { useSession } from '@/composables/useSession'
import { ChatSettingsError, type ChatSettings, type ChatSettingsReplacement } from '@/services/chatSettingsService'

const getChatSettings = vi.fn()
const replaceChatSettings = vi.fn()

vi.mock('@/services/chatSettingsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/chatSettingsService')>()),
  getChatSettings: (...args: unknown[]) => getChatSettings(...args),
  replaceChatSettings: (...args: unknown[]) => replaceChatSettings(...args),
}))

const NOT_IN_LICENSE = "This installation's license does not cover the AI chat. A license that includes it is required."

function row(wrapper: VueWrapper, name: string) {
  const found = wrapper.findAll('[data-testid="chat-model-row"]').find((candidate) => candidate.attributes('data-model-name') === name)
  if (!found) throw new Error(`No row for ${name}`)
  return found
}

function checkbox(wrapper: VueWrapper, name: string) {
  return row(wrapper, name).get<HTMLInputElement>('[data-testid="chat-model-select"]')
}

function defaultRadio(wrapper: VueWrapper, name: string) {
  return row(wrapper, name).get<HTMLInputElement>('[data-testid="chat-model-default"]')
}

// The server answer to a replacement: the stored models of the request, marked as the settings mark them.
function answerTo(settings: ChatSettings, body: ChatSettingsReplacement): ChatSettings {
  return {
    ...settings,
    models: (settings.models ?? []).map((model) => {
      const selection = body.models.find((entry) => entry.configuredModelId === model.configuredModelId)
      return { ...model, selected: !!selection, isDefault: selection?.isDefault === true, reasoningLevel: selection?.reasoningLevel ?? null }
    }),
    scope: { ...body.scope },
  }
}

async function mountSection(settings: ChatSettings = chatSettings()) {
  getChatSettings.mockResolvedValue(settings)
  const wrapper = mount(ClientChatModelsSection, { props: { clientId: 'client-1' } })
  await flushPromises()
  return wrapper
}

describe('ClientChatModelsSection', () => {
  beforeEach(() => {
    getChatSettings.mockReset()
    replaceChatSettings.mockReset()
    useSession().setLicensingState('commercial', [])
  })

  it('disables a model without tool calls and shows the reason next to it', async () => {
    const wrapper = await mountSection()

    expect(checkbox(wrapper, 'GPT-4o mini').element.disabled).toBe(true)
    expect(row(wrapper, 'GPT-4o mini').get('[data-testid="chat-model-reason"]').text()).toBe('The model does not support tool calls.')
    expect(checkbox(wrapper, 'GPT-4o').element.disabled).toBe(false)
    expect(row(wrapper, 'GPT-4o').find('[data-testid="chat-model-reason"]').exists()).toBe(false)
  })

  it('selects two models with one default and a reasoning level, and saves them with the stored scope', async () => {
    const settings = chatSettings({
      scope: { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'scope-acme', repositories: [] }], proCursorSourceMode: 'none', proCursorSourceIds: [] },
    })
    replaceChatSettings.mockImplementation(async (_clientId: string, body: ChatSettingsReplacement) => answerTo(settings, body))
    const wrapper = await mountSection(settings)

    await checkbox(wrapper, 'GPT-4o').setValue(true)
    await checkbox(wrapper, 'Claude Opus').setValue(true)
    // The first selected model becomes the default, and choosing another default takes the mark from the first.
    expect(defaultRadio(wrapper, 'GPT-4o').element.checked).toBe(true)
    await defaultRadio(wrapper, 'Claude Opus').setValue(true)
    expect(defaultRadio(wrapper, 'GPT-4o').element.checked).toBe(false)
    await row(wrapper, 'Claude Opus').get('[data-testid="chat-model-level"]').setValue('high')

    await wrapper.get('[data-testid="chat-models-save"]').trigger('click')
    await flushPromises()

    expect(replaceChatSettings).toHaveBeenCalledWith('client-1', {
      models: [
        { configuredModelId: 'model-gpt', isDefault: false, reasoningLevel: null },
        { configuredModelId: 'model-claude', isDefault: true, reasoningLevel: 'high' },
      ],
      scope: { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'scope-acme', repositories: [] }], proCursorSourceMode: 'none', proCursorSourceIds: [] },
    })
    expect(wrapper.get('[data-testid="chat-models-saved"]').text()).toBe('Chat models saved.')
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]').element.disabled).toBe(true)
  })

  it('moves the default to the remaining model when the default model is cleared', async () => {
    const wrapper = await mountSection()

    await checkbox(wrapper, 'GPT-4o').setValue(true)
    await checkbox(wrapper, 'Claude Opus').setValue(true)
    await checkbox(wrapper, 'GPT-4o').setValue(false)

    expect(defaultRadio(wrapper, 'Claude Opus').element.checked).toBe(true)
    expect(defaultRadio(wrapper, 'GPT-4o').element.disabled).toBe(true)
  })

  it('lets a stored model that cannot be selected any more be cleared, and says that it blocks every save', async () => {
    const settings = chatSettings({
      models: [
        modelCandidate({ selected: true, isDefault: true, selectable: false, tenantConnection: true, reason: 'The tenant does not allow chat on this connection.' }),
      ],
    })
    const wrapper = await mountSection(settings)

    expect(checkbox(wrapper, 'GPT-4o').element.checked).toBe(true)
    expect(checkbox(wrapper, 'GPT-4o').element.disabled).toBe(false)
    expect(row(wrapper, 'GPT-4o').get('[data-testid="chat-model-reason"]').text()).toBe('The tenant does not allow chat on this connection.')
    expect(row(wrapper, 'GPT-4o').get('[data-testid="chat-model-blocked"]').text())
      .toBe('ProPR saves neither the chat models nor the chat scope while this model is selected. Clear its checkbox and save the chat models.')

    await checkbox(wrapper, 'GPT-4o').setValue(false)
    expect(checkbox(wrapper, 'GPT-4o').element.disabled).toBe(true)
  })

  it('shows the message of the API when ProPR refuses the replacement', async () => {
    replaceChatSettings.mockRejectedValue(new ChatSettingsError("The model 'GPT-4o' cannot be a chat model. The connection is not verified.", 400, null, null))
    const wrapper = await mountSection()

    await checkbox(wrapper, 'GPT-4o').setValue(true)
    await wrapper.get('[data-testid="chat-models-save"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-models-error"]').text())
      .toBe("The model 'GPT-4o' cannot be a chat model. The connection is not verified.")
    expect(checkbox(wrapper, 'GPT-4o').element.checked).toBe(true)
  })

  it('hides the form after a failed read and shows it after a successful retry', async () => {
    getChatSettings.mockRejectedValueOnce(new Error('The chat settings could not be loaded.')).mockResolvedValueOnce(chatSettings())
    const wrapper = mount(ClientChatModelsSection, { props: { clientId: 'client-1' } })
    await flushPromises()

    expect(wrapper.find('[data-testid="chat-models-table"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="chat-models-save"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="chat-models-load-error"]').text()).toContain('The chat settings could not be loaded.')

    await wrapper.get('[data-testid="chat-models-retry"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="chat-models-table"]').exists()).toBe(true)
  })

  it('shows a failed read above the models of an earlier read, and keeps the save disabled while a read runs', async () => {
    getChatSettings.mockResolvedValueOnce(chatSettings())
    const wrapper = mount(ClientChatModelsSection, { props: { clientId: 'client-1', active: true } })
    await flushPromises()
    await checkbox(wrapper, 'GPT-4o').setValue(true)

    let fail: (error: Error) => void = () => {}
    getChatSettings.mockReturnValueOnce(new Promise((_resolve, reject) => { fail = reject }))
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]').element.disabled).toBe(true)

    fail(new Error('The chat settings could not be loaded.'))
    await flushPromises()
    expect(wrapper.get('[data-testid="chat-models-refresh-error"]').text()).toContain('The chat settings could not be loaded.')
    expect(checkbox(wrapper, 'GPT-4o').element.checked).toBe(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]').element.disabled).toBe(false)

    getChatSettings.mockResolvedValueOnce(chatSettings())
    await wrapper.get('[data-testid="chat-models-reread"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="chat-models-refresh-error"]').exists()).toBe(false)
  })

  it('shows that the tenant forbids chat, without models', async () => {
    const wrapper = await mountSection(chatSettings({ chatAllowed: false, tenantPolicy: 'forbidden', models: [], scope: null, scopeCandidates: [] }))

    expect(wrapper.find('[data-testid="chat-models-disabled"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="chat-models-table"]').exists()).toBe(false)
  })

  it('reads the settings only when the section becomes visible', async () => {
    getChatSettings.mockResolvedValue(chatSettings())
    const wrapper = mount(ClientChatModelsSection, { props: { clientId: 'client-1', active: false } })
    await flushPromises()
    expect(getChatSettings).not.toHaveBeenCalled()

    await wrapper.setProps({ active: true })
    await flushPromises()
    expect(getChatSettings).toHaveBeenCalledTimes(1)
  })

  it('reads the candidates again on each visit and keeps a draft with unsaved changes', async () => {
    const added = modelCandidate({ configuredModelId: 'model-new', name: 'GPT-4.1', remoteModelId: 'gpt-4.1', connectionName: 'Azure OpenAI' })
    const first = chatSettings()
    getChatSettings.mockResolvedValueOnce(first).mockResolvedValueOnce({ ...first, models: [...(first.models ?? []), added] })
    const wrapper = mount(ClientChatModelsSection, { props: { clientId: 'client-1', active: true } })
    await flushPromises()
    await checkbox(wrapper, 'GPT-4o').setValue(true)

    // The administrator adds a model under Connections and comes back.
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()

    expect(getChatSettings).toHaveBeenCalledTimes(2)
    expect(checkbox(wrapper, 'GPT-4.1').element.disabled).toBe(false)
    expect(checkbox(wrapper, 'GPT-4o').element.checked).toBe(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]').element.disabled).toBe(false)
  })

  it('leaves a scope out of the save whose listed repositories all left the index, and says so before the save', async () => {
    const settings = chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [
          { scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '404', displayPath: 'acme/removed' }] },
          { scopeId: 'scope-tools', repositories: [] },
        ],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    })
    replaceChatSettings.mockImplementation(async (_clientId: string, body: ChatSettingsReplacement) => answerTo(settings, body))
    const wrapper = await mountSection(settings)

    expect(wrapper.get('[data-testid="chat-models-scope-note"]').text()).toBe(
      'A save of the chat models also removes entries from the stored chat scope that ProPR no longer accepts. The Chat tab of the client names them.',
    )
    await checkbox(wrapper, 'GPT-4o').setValue(true)
    await wrapper.get('[data-testid="chat-models-save"]').trigger('click')
    await flushPromises()

    expect(replaceChatSettings.mock.calls[0]![1].scope).toEqual({
      scmScopeMode: 'selected',
      scmScopes: [{ scopeId: 'scope-tools', repositories: [] }],
      proCursorSourceMode: 'none',
      proCursorSourceIds: [],
    })
    expect(wrapper.find('[data-testid="chat-models-scope-note"]').exists()).toBe(false)
  })

  it('disables the save of a changed selection when the license stops covering the chat', async () => {
    const wrapper = await mountSection()
    await checkbox(wrapper, 'GPT-4o').setValue(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]').element.disabled).toBe(false)

    useSession().setLicensingState('commercial', [{
      key: 'ai-chat', displayName: 'AI chat', requiresCommercial: true, overrideState: 'default', isAvailable: false, message: NOT_IN_LICENSE, reason: 'notInLicense',
    }])
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(checkbox(wrapper, 'GPT-4o').element.checked).toBe(true)
    expect(checkbox(wrapper, 'GPT-4o').element.disabled).toBe(true)
    expect(checkbox(wrapper, 'GPT-4o').attributes('title')).toBe(NOT_IN_LICENSE)
    expect(defaultRadio(wrapper, 'GPT-4o').element.disabled).toBe(true)
    const save = wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]')
    expect(save.element.disabled).toBe(true)
    expect(save.attributes('title')).toBe(NOT_IN_LICENSE)
    await save.trigger('click')
    expect(replaceChatSettings).not.toHaveBeenCalled()
  })

  it('shows the notice of the license after ProPR refuses a save for the license', async () => {
    replaceChatSettings.mockRejectedValue(new ChatSettingsError(NOT_IN_LICENSE, 409, null, NOT_IN_LICENSE))
    const wrapper = await mountSection()

    await checkbox(wrapper, 'GPT-4o').setValue(true)
    await wrapper.get('[data-testid="chat-models-save"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(wrapper.find('[data-testid="chat-models-error"]').exists()).toBe(false)
    expect(checkbox(wrapper, 'Claude Opus').element.disabled).toBe(true)
    // The selection keeps its change, so the license alone disables the save.
    expect(checkbox(wrapper, 'GPT-4o').element.checked).toBe(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-models-save"]').element.disabled).toBe(true)
  })
})
