// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { defineComponent, h, provide } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import ClientChatModelsSection from '../ClientChatModelsSection.vue'
import ClientChatTab from '../ClientChatTab.vue'
import { chatSettings } from '@/features/chat/__tests__/chatSettingsFixtures'
import { ClientChatSettingsKey, createClientChatSettings } from '@/features/chat/useClientChatSettings'
import { useSession } from '@/composables/useSession'
import type { ChatSettings, ChatSettingsReplacement } from '@/services/chatSettingsService'

const NOT_IN_LICENSE = "This installation's license does not cover the AI chat. A license that includes it is required."

const getChatSettings = vi.fn()
const replaceChatSettings = vi.fn()

vi.mock('@/services/chatSettingsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/chatSettingsService')>()),
  getChatSettings: (...args: unknown[]) => getChatSettings(...args),
  replaceChatSettings: (...args: unknown[]) => replaceChatSettings(...args),
}))

// The answer of ProPR to a replacement: the models and the scope of the request become the stored settings.
function answerTo(settings: ChatSettings, body: ChatSettingsReplacement): ChatSettings {
  return {
    ...settings,
    models: (settings.models ?? []).map((model) => {
      const selection = body.models.find((entry) => entry.configuredModelId === model.configuredModelId)
      return { ...model, selected: !!selection, isDefault: selection?.isDefault === true, reasoningLevel: selection?.reasoningLevel ?? null }
    }),
    scope: {
      ...body.scope,
      scmScopes: (body.scope.scmScopes ?? []).map((entry) => ({
        scopeId: entry.scopeId,
        repositories: (entry.repositories ?? []).map((repository) => {
          const indexed = (settings.scopeCandidates ?? [])
            .flatMap((candidate) => candidate.repositories ?? [])
            .find((known) => known.repositoryId === repository.repositoryId)
          return { ...repository, displayPath: indexed?.displayPath ?? '' }
        }),
      })),
    },
  }
}

function entry(wrapper: VueWrapper, name: string) {
  const found = wrapper.findAll('[data-testid="chat-scope-entry"]').find((candidate) => candidate.attributes('data-scope-name') === name)
  if (!found) throw new Error(`No scope ${name}`)
  return found
}

function repository(wrapper: VueWrapper, path: string) {
  const found = wrapper.findAll<HTMLInputElement>('[data-testid="chat-repository-select"]')
    .find((candidate) => candidate.attributes('data-repository') === path)
  if (!found) throw new Error(`No repository ${path}`)
  return found
}

async function mountTab(settings: ChatSettings = chatSettings()) {
  getChatSettings.mockResolvedValue(settings)
  replaceChatSettings.mockImplementation(async (_clientId: string, body: ChatSettingsReplacement) => answerTo(settings, body))
  const wrapper = mount(ClientChatTab, { props: { clientId: 'client-1' } })
  await flushPromises()
  return wrapper
}

function removalTexts(wrapper: VueWrapper): string[] {
  return wrapper.findAll('[data-testid="chat-scope-removal"]').map((item) => item.text())
}

async function save(wrapper: VueWrapper) {
  await wrapper.get('[data-testid="chat-scope-save"]').trigger('click')
  await flushPromises()
}

describe('ClientChatTab', () => {
  beforeEach(() => {
    getChatSettings.mockReset()
    replaceChatSettings.mockReset()
    useSession().setLicensingState('commercial', [])
  })

  it('limits the scope to one repository of an organization scope and saves it with the stored models', async () => {
    const wrapper = await mountTab()
    expect(wrapper.get<HTMLInputElement>('[data-testid="chat-scm-mode-all"]').element.checked).toBe(true)
    expect(wrapper.find('[data-testid="chat-scope-entry"]').exists()).toBe(false)

    await wrapper.get('[data-testid="chat-scm-mode-selected"]').setValue(true)
    await entry(wrapper, 'Acme').get('[data-testid="chat-scope-select"]').setValue(true)
    // A repository scope takes no repositories, so only the organization scope lists them.
    await entry(wrapper, 'acme/tools').get('[data-testid="chat-scope-select"]').setValue(true)
    expect(entry(wrapper, 'acme/tools').find('[data-testid="chat-scope-repositories"]').exists()).toBe(false)
    await repository(wrapper, 'acme/shop').setValue(true)
    await save(wrapper)

    expect(replaceChatSettings).toHaveBeenCalledWith('client-1', {
      models: [],
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [
          { scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7' }] },
          { scopeId: 'scope-tools', repositories: [] },
        ],
        proCursorSourceMode: 'all',
        proCursorSourceIds: [],
      },
    })
    expect(wrapper.get('[data-testid="chat-scope-saved"]').text()).toBe('Chat scope saved.')
    expect(repository(wrapper, 'acme/shop').element.checked).toBe(true)
  })

  it('stores every scope again after a selection, and leaves the lists out of the request', async () => {
    const wrapper = await mountTab(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [{ scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '8', displayPath: 'acme/billing' }] }],
        proCursorSourceMode: 'selected',
        proCursorSourceIds: ['source-wiki'],
      },
    }))
    expect(repository(wrapper, 'acme/billing').element.checked).toBe(true)

    await wrapper.get('[data-testid="chat-scm-mode-all"]').setValue(true)
    await wrapper.get('[data-testid="chat-source-mode-all"]').setValue(true)
    await save(wrapper)

    expect(replaceChatSettings.mock.calls[0]![1].scope).toEqual({
      scmScopeMode: 'all',
      scmScopes: [],
      proCursorSourceMode: 'all',
      proCursorSourceIds: [],
    })
  })

  it('names a stored scope that is no longer an enabled scope, and saves its removal without another edit', async () => {
    const wrapper = await mountTab(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [{ scopeId: 'scope-disabled', repositories: [] }, { scopeId: 'scope-acme', repositories: [] }],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    }))

    expect(removalTexts(wrapper)).toEqual(['1 scope that is no longer an enabled scope of an active SCM connection.'])
    expect(wrapper.find('[data-testid="chat-scope-discard"]').exists()).toBe(false)
    await save(wrapper)

    expect(replaceChatSettings.mock.calls[0]![1].scope.scmScopes).toEqual([{ scopeId: 'scope-acme', repositories: [] }])
  })

  it('names a scope whose listed repositories all left the index, leaves it out of the selection and offers it again', async () => {
    const wrapper = await mountTab(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [
          { scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '404', displayPath: 'acme/removed' }] },
          { scopeId: 'scope-tools', repositories: [] },
        ],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    }))

    expect(removalTexts(wrapper)).toEqual([
      "The scope 'Acme': the pull request list covers none of the repositories that limited it. Select it again to give the chat every repository of the scope or to choose other repositories.",
    ])
    expect(entry(wrapper, 'Acme').get<HTMLInputElement>('[data-testid="chat-scope-select"]').element.checked).toBe(false)
    expect(entry(wrapper, 'acme/tools').get<HTMLInputElement>('[data-testid="chat-scope-select"]').element.checked).toBe(true)
    // The removal is a change of the stored scope, so the administrator can save it without another edit.
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-scope-save"]').element.disabled).toBe(false)

    // Selecting the scope again with one repository replaces the lost limit.
    await entry(wrapper, 'Acme').get('[data-testid="chat-scope-select"]').setValue(true)
    expect(wrapper.find('[data-testid="chat-scope-removals"]').exists()).toBe(false)
    await repository(wrapper, 'acme/billing').setValue(true)
    await save(wrapper)

    expect(replaceChatSettings.mock.calls[0]![1].scope.scmScopes).toEqual([
      { scopeId: 'scope-tools', repositories: [] },
      { scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '8' }] },
    ])
  })

  it('names a repository that left the index in a scope that keeps others, and saves the scope without it', async () => {
    const wrapper = await mountTab(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [{ scopeId: 'scope-acme', repositories: [
          { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' },
          { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '404', displayPath: 'acme/removed' },
        ] }],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    }))

    expect(removalTexts(wrapper)).toEqual(["The repository acme/removed in the scope 'Acme': the pull request list no longer covers it."])
    await save(wrapper)

    expect(replaceChatSettings.mock.calls[0]![1].scope.scmScopes).toEqual([
      { scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7' }] },
    ])
    expect(wrapper.find('[data-testid="chat-scope-removals"]').exists()).toBe(false)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-scope-save"]').element.disabled).toBe(true)
  })

  it('names the stored ProCursor sources when the installation runs without ProCursor, and saves the scope without them', async () => {
    const wrapper = await mountTab(chatSettings({
      proCursorAvailable: false,
      proCursorSources: [],
      scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'selected', proCursorSourceIds: ['source-docs', 'source-off'] },
    }))

    expect(removalTexts(wrapper)).toEqual([
      'The 2 selected ProCursor sources: ProPR runs without ProCursor, so this tab cannot show the sources or check that they are still enabled.',
    ])
    await save(wrapper)

    expect(replaceChatSettings.mock.calls[0]![1].scope).toMatchObject({ proCursorSourceMode: 'selected', proCursorSourceIds: [] })
  })

  it('drops a repository of a draft with unsaved changes that a new read no longer lists, and the scope with its last one', async () => {
    const settings = chatSettings()
    const wrapper = await mountTab(settings)
    await wrapper.get('[data-testid="chat-scm-mode-selected"]').setValue(true)
    await entry(wrapper, 'Acme').get('[data-testid="chat-scope-select"]').setValue(true)
    await repository(wrapper, 'acme/shop').setValue(true)

    // The repository leaves the pull request index while the administrator is on another tab.
    const [, billing] = settings.scopeCandidates![0]!.repositories!
    getChatSettings.mockResolvedValue({ ...settings, scopeCandidates: [{ ...settings.scopeCandidates![0]!, repositories: [billing!] }, settings.scopeCandidates![1]!] })
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()

    expect(entry(wrapper, 'Acme').get<HTMLInputElement>('[data-testid="chat-scope-select"]').element.checked).toBe(false)
    await entry(wrapper, 'acme/tools').get('[data-testid="chat-scope-select"]').setValue(true)
    await save(wrapper)
    expect(replaceChatSettings.mock.calls[0]![1].scope.scmScopes).toEqual([{ scopeId: 'scope-tools', repositories: [] }])
  })

  it('shows a failed read above the form of an earlier read and reads again on request', async () => {
    const wrapper = await mountTab()
    getChatSettings.mockRejectedValueOnce(new Error('The chat settings could not be loaded.'))
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-scope-refresh-error"]').text()).toContain('The chat settings could not be loaded.')
    expect(wrapper.find('[data-testid="chat-scope-scm"]').exists()).toBe(true)

    await wrapper.get('[data-testid="chat-scope-reread"]').trigger('click')
    await flushPromises()
    expect(getChatSettings).toHaveBeenCalledTimes(3)
    expect(wrapper.find('[data-testid="chat-scope-refresh-error"]').exists()).toBe(false)
  })

  it('keeps the save disabled while a read runs, so a replacement starts from the newest settings', async () => {
    const wrapper = await mountTab()
    await wrapper.get('[data-testid="chat-scm-mode-selected"]').setValue(true)
    let answer: (settings: ChatSettings) => void = () => {}
    getChatSettings.mockReturnValueOnce(new Promise<ChatSettings>((resolve) => { answer = resolve }))
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })

    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-scope-save"]').element.disabled).toBe(true)
    await save(wrapper)
    expect(replaceChatSettings).not.toHaveBeenCalled()

    answer(chatSettings())
    await flushPromises()
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-scope-save"]').element.disabled).toBe(false)
  })

  it('disables the save of a changed scope when the license stops covering the chat', async () => {
    const wrapper = await mountTab()
    await wrapper.get('[data-testid="chat-scm-mode-selected"]').setValue(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-scope-save"]').element.disabled).toBe(false)

    useSession().setLicensingState('commercial', [{
      key: 'ai-chat', displayName: 'AI chat', requiresCommercial: true, overrideState: 'default', isAvailable: false, message: NOT_IN_LICENSE, reason: 'notInLicense',
    }])
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(wrapper.get<HTMLInputElement>('[data-testid="chat-scm-mode-selected"]').element.checked).toBe(true)
    expect(wrapper.get<HTMLInputElement>('[data-testid="chat-scm-mode-all"]').element.disabled).toBe(true)
    expect(entry(wrapper, 'Acme').get<HTMLInputElement>('[data-testid="chat-scope-select"]').element.disabled).toBe(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="chat-scope-save"]').element.disabled).toBe(true)
    expect(wrapper.find('[data-testid="chat-scope-discard"]').exists()).toBe(false)
    await wrapper.get('[data-testid="chat-scope-save"]').trigger('click')
    expect(replaceChatSettings).not.toHaveBeenCalled()
  })

  it('selects ProCursor sources, and hides the ProCursor part when the installation runs without ProCursor', async () => {
    const wrapper = await mountTab()
    await wrapper.get('[data-testid="chat-source-mode-selected"]').setValue(true)
    const wiki = wrapper.findAll('[data-testid="chat-source-select"]').find((candidate) => candidate.attributes('data-source-name') === 'Wiki')!
    await wiki.setValue(true)
    await save(wrapper)
    expect(replaceChatSettings.mock.calls[0]![1].scope).toMatchObject({ proCursorSourceMode: 'selected', proCursorSourceIds: ['source-wiki'] })

    const without = await mountTab(chatSettings({ proCursorAvailable: false, proCursorSources: [] }))
    expect(without.find('[data-testid="chat-scope-procursor"]').exists()).toBe(false)
    expect(without.find('[data-testid="chat-scope-scm"]').exists()).toBe(true)
  })

  it('warns when the scope contains neither an SCM scope nor a ProCursor source', async () => {
    const wrapper = await mountTab()
    expect(wrapper.find('[data-testid="chat-scope-empty"]').exists()).toBe(false)

    await wrapper.get('[data-testid="chat-scm-mode-selected"]').setValue(true)
    await wrapper.get('[data-testid="chat-source-mode-none"]').setValue(true)

    expect(wrapper.find('[data-testid="chat-scope-empty"]').exists()).toBe(true)
  })

  it('hides the form after a failed read', async () => {
    getChatSettings.mockRejectedValue(new Error('The chat settings could not be loaded.'))
    const wrapper = mount(ClientChatTab, { props: { clientId: 'client-1' } })
    await flushPromises()

    expect(wrapper.find('[data-testid="chat-scope-scm"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="chat-scope-save"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="chat-scope-load-error"]').text()).toContain('The chat settings could not be loaded.')
  })

  it('keeps the models that the Chat models section saved when the scope is saved afterwards', async () => {
    const settings = chatSettings()
    getChatSettings.mockResolvedValue(settings)
    replaceChatSettings.mockImplementation(async (_clientId: string, body: ChatSettingsReplacement) => answerTo(settings, body))
    // The client page provides one store to both sections.
    const Page = defineComponent({
      setup() {
        provide(ClientChatSettingsKey, createClientChatSettings(() => 'client-1'))
        return () => h('div', [h(ClientChatModelsSection, { clientId: 'client-1' }), h(ClientChatTab, { clientId: 'client-1' })])
      },
    })
    const wrapper = mount(Page)
    await flushPromises()
    expect(getChatSettings).toHaveBeenCalledTimes(1)

    // The administrator changes the scope first and saves it only after saving the models.
    await wrapper.get('[data-testid="chat-scm-mode-selected"]').setValue(true)
    await entry(wrapper, 'Acme').get('[data-testid="chat-scope-select"]').setValue(true)
    const gpt = wrapper.findAll('[data-testid="chat-model-row"]').find((candidate) => candidate.attributes('data-model-name') === 'GPT-4o')!
    await gpt.get('[data-testid="chat-model-select"]').setValue(true)
    await wrapper.get('[data-testid="chat-models-save"]').trigger('click')
    await flushPromises()

    expect(replaceChatSettings.mock.calls[0]![1]).toEqual({
      models: [{ configuredModelId: 'model-gpt', isDefault: true, reasoningLevel: null }],
      scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'all', proCursorSourceIds: [] },
    })
    // The unsaved scope stays in the Chat tab.
    expect(entry(wrapper, 'Acme').get<HTMLInputElement>('[data-testid="chat-scope-select"]').element.checked).toBe(true)

    await save(wrapper)
    expect(replaceChatSettings.mock.calls[1]![1]).toEqual({
      models: [{ configuredModelId: 'model-gpt', isDefault: true, reasoningLevel: null }],
      scope: { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'scope-acme', repositories: [] }], proCursorSourceMode: 'all', proCursorSourceIds: [] },
    })
  })
})
