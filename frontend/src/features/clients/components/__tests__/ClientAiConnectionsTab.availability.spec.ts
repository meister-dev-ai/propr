// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h, provide, ref } from 'vue'
import type { AiConnectionDto } from '@/services/aiConnectionsService'
import {
  ClientDetailVmKey,
  normalizeReviewPasses,
  useClientDetailViewModel,
  type ClientDetailViewModel,
} from '../../view-models/useClientDetailViewModel'
import ClientAiConnectionsTab from '../ClientAiConnectionsTab.vue'

const connections = vi.hoisted(() => ({
  listAiConnections: vi.fn(),
  createAiConnection: vi.fn(),
  updateAiConnection: vi.fn(),
  discoverAiModels: vi.fn(),
  probeAiConnection: vi.fn(),
  listPermittedProviders: vi.fn(),
  verifyAiConnection: vi.fn(),
  activateAiConnection: vi.fn(),
  deactivateAiConnection: vi.fn(),
  deleteAiConnection: vi.fn(),
}))

vi.mock('@/services/aiConnectionsService', () => connections)
vi.mock('@/services/logicalModelsService', () => ({ listEffectiveForClient: vi.fn().mockResolvedValue([]) }))
vi.mock('@/services/modelCatalogService', () => ({
  listProviders: vi.fn().mockResolvedValue([]),
  listModels: vi.fn().mockResolvedValue([]),
}))

vi.mock('vue-router', async (importOriginal) => ({
  ...await importOriginal<typeof import('vue-router')>(),
  useRoute: () => ({ params: { id: 'client-1' }, query: {} }),
  useRouter: () => ({ replace: vi.fn() }),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: () => true,
    getCapability: () => null,
    isProCursorConfigured: ref(false),
  }),
}))

const workingProfile = {
  id: 'p-working',
  displayName: 'Azure (prod)',
  providerKind: 'azureOpenAi',
  baseUrl: 'https://prod.openai.azure.com/',
  authMode: 'azureOpenAi:ApiKey',
  isActive: false,
  configuredModels: [],
  purposeBindings: [],
  verification: { status: 'verified' },
  availability: { state: 'available', unresolvedValues: [] },
} as unknown as AiConnectionDto

const quarantinedProfile = {
  id: 'p-quarantined',
  displayName: 'Contoso (prod)',
  providerKind: 'azureOpenAi',
  baseUrl: 'https://contoso.example.com/v1',
  authMode: 'azureOpenAi:ApiKey',
  isActive: false,
  configuredModels: [],
  purposeBindings: [],
  verification: { status: 'verified' },
  availability: {
    state: 'unavailable',
    reason: 'providerFamilyAbsent',
    providerIdentity: 'ContosoLlm',
    unresolvedValues: [],
  },
} as unknown as AiConnectionDto

const tabGlobal = {
  stubs: {
    ClientLogicalModelsSection: true,
    ClientPurposeRolesSection: true,
    ClientReviewPassesEditor: true,
    ModelCatalogPicker: true,
    teleport: true,
  },
}

function mountTab() {
  return mount(ClientAiConnectionsTab, {
    props: { clientId: 'client-1', active: true },
    global: tabGlobal,
  })
}

describe('an unavailable connection in the client connections list', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    connections.listAiConnections.mockResolvedValue([workingProfile, quarantinedProfile])
    connections.listPermittedProviders.mockResolvedValue({
      providers: [
        {
          providerKind: 'azureOpenAi',
          label: 'Azure OpenAI / AI Foundry',
          isPermitted: true,
          protocolModes: [{ value: 'Auto', label: 'Auto' }],
          authModes: [{ value: 'azureOpenAi:ApiKey', label: 'API Key' }],
          credentialFields: { 'azureOpenAi:ApiKey': [{ name: 'apiKey', label: 'API key', isSecret: true, isRequired: true }] },
        },
      ],
      isRestricted: false,
    })
  })

  // The row stays in the list, marked, with what is wrong and what to do about it. Dropping it would hide a
  // configured profile from the operator who has to fix it.
  it('marks the row and states the reason and the remedy, leaving the other row untouched', async () => {
    const wrapper = mountTab()
    await flushPromises()

    expect(wrapper.text()).toContain('Azure (prod)')
    expect(wrapper.text()).toContain('Contoso (prod)')
    expect(wrapper.findAll('[data-testid="ai-provider-unavailable"]')).toHaveLength(1)

    const notes = wrapper.findAll('[data-testid="ai-unavailable-note"]')
    expect(notes).toHaveLength(1)
    expect(notes[0].text()).toContain('ContosoLlm')
    expect(notes[0].text()).toContain('Install')
  })

  // Verifying reaches a provider and activating puts the profile in front of a review, and neither can work
  // while the family is missing. Editing and deleting are what is left to do about it.
  it('offers neither verify nor activate on the unavailable row, and still offers delete', async () => {
    const wrapper = mountTab()
    await flushPromises()

    expect(wrapper.findAll('[data-testid="ai-verify"]')).toHaveLength(1)
    expect(wrapper.findAll('[data-testid="ai-activate"]')).toHaveLength(1)
    expect(wrapper.findAll('[data-testid="ai-delete"]')).toHaveLength(2)
  })

  // An operator who opened the profile from a link reads it here and nowhere else.
  it('repeats the reason and the remedy in the detail view, with the same actions withheld', async () => {
    const wrapper = mountTab()
    await flushPromises()

    const cards = wrapper.findAll('.ai-profile-card')
    await cards[1].trigger('click')
    await flushPromises()

    const note = wrapper.find('[data-testid="ai-unavailable-note-detail"]')
    expect(note.exists()).toBe(true)
    expect(note.text()).toContain('ContosoLlm')
    expect(note.text()).toContain('Install')
    expect(wrapper.find('[data-testid="ai-verify-detail"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="ai-activate-detail"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="ai-delete-detail"]').exists()).toBe(true)
  })
})

it('saves review passes while the unsaved System token limit is invalid', async () => {
  const client = {
    id: 'client-1',
    displayName: 'Engineering',
    isActive: true,
    createdAt: '2026-06-20T00:00:00Z',
    scmCommentPostingEnabled: true,
    enableMultiPassUnion: true,
    groupFileReviews: true,
    groupFileReviewMaxInputTokens: 25_000,
    reviewEveryIncrementEnabled: false,
    includeLinkedItemsInContext: true,
  }
  const reviewPasses = [{ ordinal: 0, logicalModelName: 'Quality' }]
  const patchClient = vi.fn().mockResolvedValue({ data: { ...client, reviewPasses }, response: { ok: true } })
  connections.listAiConnections.mockResolvedValue([])
  connections.listPermittedProviders.mockResolvedValue({ providers: [], isRestricted: false })

  let vm!: ClientDetailViewModel
  const wrapper = mount(defineComponent({
    setup() {
      vm = useClientDetailViewModel({
        clientDetailService: {
          getClient: async () => ({ data: client }),
          getReviewProfiles: async () => ({ data: null }),
          getClientReviewProfile: async () => ({ data: null }),
          patchClient,
        },
      })
      provide(ClientDetailVmKey, vm)
      return () => h(ClientAiConnectionsTab, { clientId: client.id, active: true })
    },
  }), { global: tabGlobal })
  await flushPromises()

  vm.editedGroupFileReviewMaxInputTokens.value = ''
  vm.editedOutputLanguage.value = 'de'
  await wrapper.get('[data-testid="ai-subnav-passes"]').trigger('click')
  wrapper.getComponent({ name: 'ClientReviewPassesEditor' }).vm.$emit('update:modelValue', reviewPasses)
  await flushPromises()

  const save = wrapper.get<HTMLButtonElement>('[data-testid="review-passes-save"]')
  expect(vm.groupFileReviewMaxInputTokensError.value).toBeTruthy()
  expect(save.element.disabled).toBe(false)
  await save.trigger('click')
  await flushPromises()

  expect(patchClient).toHaveBeenCalledExactlyOnceWith(client.id, { reviewPasses: normalizeReviewPasses(reviewPasses) })
  expect(vm.client.value?.groupFileReviewMaxInputTokens).toBe(25_000)
  expect(vm.editedGroupFileReviewMaxInputTokens.value).toBe('')
  expect(vm.editedOutputLanguage.value).toBe('de')
  expect(save.element.disabled).toBe(true)
  wrapper.unmount()
})
