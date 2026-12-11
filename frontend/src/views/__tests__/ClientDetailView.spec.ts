import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { RoleLevel } from '@/composables/roles'

const pushMock = vi.fn()
const replaceMock = vi.fn()
const getClientMock = vi.fn()
const patchClientMock = vi.fn()
const hasClientRoleMock = vi.fn((_clientId: string, _minRole: number) => false)
const hasTenantRoleMock = vi.fn((_tenantId: string, _minRole: RoleLevel) => false)
const getCapabilityMock = vi.fn((key: string) => {
  if (key === 'procursor') {
    return { key, isAvailable: true, message: null }
  }

  return { key, isAvailable: true, message: null }
})

vi.mock('vue-router', async () => {
  const actual = await vi.importActual<typeof import('vue-router')>('vue-router')

  return {
    ...actual,
    useRoute: () => ({
      params: { id: 'client-1' },
      query: {},
    }),
    useRouter: () => ({
      push: pushMock,
      replace: replaceMock,
    }),
  }
})

vi.mock('@/services/api', () => ({
  createAdminClient: () => ({
    GET: getClientMock,
    PATCH: patchClientMock,
    DELETE: vi.fn(),
  }),
}))

vi.mock('@/services/findingDismissalsService', () => ({
  dismissFinding: vi.fn(),
}))

vi.mock('@/services/promptOverridesService', () => ({
  listOverrides: vi.fn(),
  createOverride: vi.fn(),
  deleteOverride: vi.fn(),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: hasClientRoleMock,
    hasTenantRole: hasTenantRoleMock,
    getCapability: getCapabilityMock,
    isProCursorConfigured: { value: true },
  }),
}))

async function mountView() {
  const { default: ClientDetailView } = await import('@/features/clients/views/ClientDetailView.vue')

  return mount(ClientDetailView, {
    global: {
      stubs: {
        RouterLink: {
          props: ['to'],
          template: '<a :href="typeof to === \'string\' ? to : JSON.stringify(to)"><slot /></a>',
        },
        ClientCrawlConfigsTab: true,
        ClientWebhookConfigsTab: true,
        ClientProviderConnectionsTab: true,
        ClientAiConnectionsTab: true,
        ClientOverview: true,
        CopyClientConfigurationDialog: true,
        ClientProCursorTab: true,
        UsageDashboard: true,
        ConfirmDialog: true,
        ReviewHistorySection: true,
        TextViewerModal: true,
      },
    },
  })
}

describe('ClientDetailView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole === 0)
    hasTenantRoleMock.mockReturnValue(false)
    getClientMock.mockResolvedValue({
      data: {
        id: 'client-1',
        tenantId: 'tenant-1',
        displayName: 'Acme Review Team',
        isActive: true,
        createdAt: '2026-04-25T10:00:00Z',
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
      },
      response: { status: 200 },
    })
    patchClientMock.mockResolvedValue({
      data: {
        id: 'client-1',
        displayName: 'Acme Review Team',
        isActive: true,
        createdAt: '2026-04-25T10:00:00Z',
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
      },
    })
  })

  it('shows only read-only review and usage tabs for client users', async () => {
    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.text()).toContain('Review History')
    expect(wrapper.text()).toContain('Tokens & Usage')
    expect(wrapper.text()).not.toContain('System')
    expect(wrapper.text()).not.toContain('SCM Providers')
    expect(wrapper.text()).not.toContain('Dismissed Findings')
    expect(wrapper.text()).not.toContain('Prompt Overrides')
  })

  it('keeps configuration tabs visible for client administrators', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.text()).toContain('System')
    expect(wrapper.text()).toContain('SCM Providers')
    expect(wrapper.text()).toContain('Dismissed Findings')
    expect(wrapper.text()).toContain('Prompt Overrides')
    expect(wrapper.text()).not.toContain('Copy config from')
  })

  it('opens the configuration copy dialog from the client identity actions', async () => {
    hasClientRoleMock.mockReturnValue(true)
    hasTenantRoleMock.mockImplementation((tenantId, minRole) =>
      tenantId === 'tenant-1' && minRole === RoleLevel.Administrator,
    )
    const wrapper = await mountView()
    await flushPromises()

    const dialog = wrapper.getComponent({ name: 'CopyClientConfigurationDialog' })
    const copyAction = wrapper.get('.client-system-tab .section-card-header-actions')
      .findAll('button').find(button => button.text() === 'Copy config from')
    expect(dialog.props('isOpen')).toBe(false)
    expect(wrapper.get('.sidebar-nav').text()).not.toContain('Copy config from')
    expect(copyAction).toBeDefined()

    await copyAction!.trigger('click')

    expect(dialog.props('isOpen')).toBe(true)
    expect(wrapper.get('.sidebar-nav-link.active').text()).toBe('System')
  })

  it('shows advanced settings toggles only for client administrators', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const adminWrapper = await mountView()
    await flushPromises()

    expect(adminWrapper.find('input[name="scmCommentPostingEnabled"]').exists()).toBe(true)
    expect(adminWrapper.find('input[name="enableMultiPassUnion"]').exists()).toBe(true)
    expect(adminWrapper.find('input[name="reviewEveryIncrementEnabled"]').exists()).toBe(true)
    expect(adminWrapper.find('input[name="outputLanguage"]').exists()).toBe(true)

    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole === 0)

    const userWrapper = await mountView()
    await flushPromises()

    expect(userWrapper.find('input[name="scmCommentPostingEnabled"]').exists()).toBe(false)
    expect(userWrapper.find('input[name="enableMultiPassUnion"]').exists()).toBe(false)
    expect(userWrapper.find('input[name="reviewEveryIncrementEnabled"]').exists()).toBe(false)
    expect(userWrapper.find('input[name="outputLanguage"]').exists()).toBe(false)
  })

  it('sends enableMultiPassUnion when saving advanced settings', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    await wrapper.find('input[name="enableMultiPassUnion"]').setValue(true)
    await wrapper.find('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: {
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: true,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
        outputLanguage: 'en',
      },
    })
  })

  it('sends reviewEveryIncrementEnabled when saving advanced settings', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    await wrapper.find('input[name="reviewEveryIncrementEnabled"]').setValue(true)
    await wrapper.find('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: {
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: true,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
        outputLanguage: 'en',
      },
    })
  })

  it('saves the grouping toggle and token limit together', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    const toggle = wrapper.get<HTMLInputElement>('input[name="groupFileReviews"]')
    const limit = wrapper.get<HTMLInputElement>('input[name="groupFileReviewMaxInputTokens"]')
    expect(toggle.element.checked).toBe(false)
    expect(limit.element.value).toBe('80000')
    await toggle.setValue(true)
    await limit.setValue('12000')
    await wrapper.get('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: expect.objectContaining({ groupFileReviews: true, groupFileReviewMaxInputTokens: 12000 }),
    })
  })

  it('disables saving when a group review token limit is invalid', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()
    await wrapper.get('input[name="groupFileReviewMaxInputTokens"]').setValue('100001')

    const save = wrapper.get<HTMLButtonElement>('button.scm-advanced-settings-save-btn')
    expect(save.element.disabled).toBe(true)
    expect(wrapper.text()).toContain('Enter a whole number from 1,000 to 100,000.')
  })

  /**
   * The setting decides whether ProPR ever speaks when it closes one of its own threads, and it had no
   * control at all: it existed in the API and the database and nowhere a person could reach it, quietly
   * defaulting to the quieter option.
   */
  it('sends the chosen comment-resolution behaviour when saving advanced settings', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    await wrapper.find('select[name="commentResolutionBehavior"]').setValue('withReply')
    await wrapper.find('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: {
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'withReply',
        includeLinkedItemsInContext: true,
        outputLanguage: 'en',
      },
    })
  })

  it('shows the behaviour the client is actually on rather than the default', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)
    getClientMock.mockResolvedValue({
      data: {
        id: 'client-1',
        displayName: 'Acme Review Team',
        isActive: true,
        createdAt: '2026-04-25T10:00:00Z',
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'disabled',
        includeLinkedItemsInContext: true,
      },
      response: { status: 200 },
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(
      wrapper.find<HTMLSelectElement>('select[name="commentResolutionBehavior"]').element.value,
    ).toBe('disabled')
  })

  it('sends the configured output language when saving advanced settings', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    await wrapper.find('input[name="outputLanguage"]').setValue('de')
    await wrapper.find('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: {
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
        outputLanguage: 'de',
      },
    })
  })

  it('shows a stored review-every-increment setting rather than the default', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)
    getClientMock.mockResolvedValue({
      data: {
        id: 'client-1',
        displayName: 'Acme Review Team',
        isActive: true,
        createdAt: '2026-04-25T10:00:00Z',
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: true,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
      },
      response: { status: 200 },
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(
      wrapper.find<HTMLInputElement>('input[name="reviewEveryIncrementEnabled"]').element.checked,
    ).toBe(true)
  })

  it('shows the stored output language rather than the default', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)
    getClientMock.mockResolvedValue({
      data: {
        id: 'client-1',
        displayName: 'Acme Review Team',
        isActive: true,
        createdAt: '2026-04-25T10:00:00Z',
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
        outputLanguage: 'pt-BR',
      },
      response: { status: 200 },
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.find<HTMLInputElement>('input[name="outputLanguage"]').element.value).toBe('pt-BR')
  })

  it('offers Not set and the shared level names for the baseline reasoning level and saves the chosen one', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    const select = wrapper.find<HTMLSelectElement>('select[name="baselineReasoningLevel"]')
    expect(select.findAll('option').map(option => [option.attributes('value'), option.text()])).toEqual([
      ['', 'Not set'],
      ['none', 'none'],
      ['minimal', 'minimal'],
      ['low', 'low'],
      ['medium', 'medium'],
      ['high', 'high'],
      ['xhigh', 'xhigh'],
      ['max', 'max'],
    ])
    expect(select.element.value).toBe('')

    await select.setValue('high')
    await wrapper.find('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: expect.objectContaining({ baselineReasoningLevel: 'high' }),
    })
  })

  // The patch leaves the stored level as it is when the field is absent, so Not set is sent as an empty value.
  it('shows the stored baseline reasoning level and clears it with an empty value', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)
    getClientMock.mockResolvedValue({
      data: {
        id: 'client-1',
        displayName: 'Acme Review Team',
        isActive: true,
        createdAt: '2026-04-25T10:00:00Z',
        scmCommentPostingEnabled: true,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
        baselineReasoningLevel: 'ultra',
      },
      response: { status: 200 },
    })

    const wrapper = await mountView()
    await flushPromises()

    // A name outside the shared names, set through the API, stays selectable.
    const select = wrapper.find<HTMLSelectElement>('select[name="baselineReasoningLevel"]')
    expect(select.element.value).toBe('ultra')

    await select.setValue('')
    await wrapper.find('button.scm-advanced-settings-save-btn').trigger('click')
    await flushPromises()

    expect(patchClientMock).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: expect.objectContaining({ baselineReasoningLevel: '' }),
    })
  })

  it('enables the budget Save button after entering a cap value', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: number) => minRole <= 1)

    const wrapper = await mountView()
    await flushPromises()

    const budgetNav = wrapper.findAll('.sidebar-nav-link').find((b) => b.text().includes('Budget'))
    expect(budgetNav).toBeTruthy()
    await budgetNav!.trigger('click')
    await flushPromises()

    const saveBtn = wrapper.find('button.budget-save-btn')
    expect(saveBtn.exists()).toBe(true)
    // Nothing changed yet, so Save starts disabled.
    expect(saveBtn.attributes('disabled')).toBeDefined()

    await wrapper.find('input[name="monthlyBudgetSoftCapUsd"]').setValue('50')
    await flushPromises()

    // Entering a cap makes the config dirty, so Save must activate.
    expect(saveBtn.attributes('disabled')).toBeUndefined()
  })

})
