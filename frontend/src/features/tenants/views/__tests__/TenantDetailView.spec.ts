// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'

const getTenantMock = vi.fn()
const getAuthOptionsMock = vi.fn()
const listTenantSsoProvidersMock = vi.fn()
const createTenantSsoProviderMock = vi.fn()
const updateTenantSsoProviderMock = vi.fn()
const deleteTenantSsoProviderMock = vi.fn()
const notifyMock = vi.fn()
const listAiDefinitionsMock = vi.fn()
const listTenantChatConnectionsMock = vi.fn()
const ssoCapabilityRef = ref({ isAvailable: true, message: null as string | null })

vi.mock('vue-router', async () => {
  const actual = await vi.importActual<typeof import('vue-router')>('vue-router')

  return {
    ...actual,
    useRouter: () => ({
      push: vi.fn(),
      replace: vi.fn(),
    }),
    useRoute: () => ({
      params: {
        tenantId: 'tenant-1',
      },
      query: {},
    }),
  }
})

vi.mock('@/services/tenantAdminService', () => ({
  getTenant: getTenantMock,
  updateTenantReviewLimits: vi.fn(),
}))

vi.mock('@/services/authOptionsService', () => ({
  getAuthOptions: getAuthOptionsMock,
}))

vi.mock('@/services/tenantSsoProvidersService', () => ({
  listTenantSsoProviders: listTenantSsoProvidersMock,
  createTenantSsoProvider: createTenantSsoProviderMock,
  updateTenantSsoProvider: updateTenantSsoProviderMock,
  deleteTenantSsoProvider: deleteTenantSsoProviderMock,
}))

vi.mock('@/services/aiDefinitionsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/aiDefinitionsService')>()),
  listAiDefinitions: listAiDefinitionsMock,
}))

vi.mock('@/services/chatSettingsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/chatSettingsService')>()),
  listTenantChatConnections: listTenantChatConnectionsMock,
}))

vi.mock('@/composables/useNotification', () => ({
  useNotification: () => ({
    notify: notifyMock,
  }),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    getCapability: () => ssoCapabilityRef.value,
    isCapabilityAvailable: () => true,
    isAdmin: ref(false),
    isProCursorConfigured: ref(false),
  }),
}))

/** Opens a section from the sidebar, as a person would, since only the active section is mounted. */
async function openSection(wrapper: Awaited<ReturnType<typeof mountView>>, section: string) {
  await wrapper.get(`[data-testid="tenant-nav-${section}"]`).trigger('click')
  await flushPromises()
}

async function mountView() {
  const { default: TenantDetailView } = await import('@/features/tenants/views/TenantDetailView.vue')

  return mount(TenantDetailView, {
    global: {
      stubs: {
        RouterLink: {
          props: ['to'],
          template: '<a :href="typeof to === \'string\' ? to : JSON.stringify(to)"><slot /></a>',
        },
      },
    },
  })
}

describe('TenantDetailView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    ssoCapabilityRef.value = { isAvailable: true, message: null }

    getTenantMock.mockResolvedValue({
      id: 'tenant-1',
      slug: 'acme',
      displayName: 'Acme Corp',
      isActive: true,
      localLoginEnabled: true,
      isEditable: true,
      createdAt: '2026-04-24T12:00:00Z',
      updatedAt: '2026-04-24T12:00:00Z',
    })

    getAuthOptionsMock.mockResolvedValue({
      edition: 'commercial',
      availableSignInMethods: ['password', 'sso'],
      capabilities: [
        {
          key: 'sso-authentication',
          isAvailable: true,
          message: null,
        },
      ],
      publicBaseUrl: 'https://propr.example.test/api',
    })

    listTenantSsoProvidersMock.mockResolvedValue([
      {
        id: 'provider-1',
        tenantId: 'tenant-1',
        displayName: 'Acme Entra',
        providerKind: 'EntraId',
        protocolKind: 'Oidc',
        issuerOrAuthorityUrl: 'https://login.microsoftonline.com/common/v2.0',
        clientId: 'acme-client-id',
        secretConfigured: true,
        scopes: ['openid', 'profile', 'email'],
        allowedEmailDomains: ['acme.test'],
        isEnabled: true,
        autoCreateUsers: true,
        createdAt: '2026-04-24T12:00:00Z',
        updatedAt: '2026-04-24T12:00:00Z',
      },
    ])
  })

  it('loads tenant policy and provider settings for the current tenant route', async () => {
    const wrapper = await mountView()
    await flushPromises()

    expect(getTenantMock).toHaveBeenCalledWith('tenant-1')
    expect(listTenantSsoProvidersMock).toHaveBeenCalledWith('tenant-1')
    expect(wrapper.text()).toContain('Acme Corp')
    // The membership policy is what the workspace opens on; the providers it governs are their own section.
    expect(wrapper.text()).toContain('Tenant memberships are created when someone signs in through an enabled provider')

    await openSection(wrapper, 'sso')
    expect(wrapper.text()).toContain('Acme Entra')
  })

  it('opens the review limits of the tenant from the sidebar', async () => {
    getTenantMock.mockResolvedValue({
      id: 'tenant-1',
      slug: 'acme',
      displayName: 'Acme Corp',
      isActive: true,
      localLoginEnabled: true,
      isEditable: true,
      createdAt: '2026-04-24T12:00:00Z',
      updatedAt: '2026-04-24T12:00:00Z',
      reviewExecutionLimits: { maxConcurrentReviews: 1, maxReviewDurationSeconds: 3600 },
    })

    const wrapper = await mountView()
    await flushPromises()
    await openSection(wrapper, 'review-limits')

    expect(wrapper.get('[data-testid="tenant-max-concurrent-reviews-readout"]').text()).toBe('1 review at a time')
    expect(wrapper.get('[data-testid="tenant-max-review-duration-readout"]').text()).toBe('1 hour')
  })

  it('offers the chat agents of the System tenant, which has no other configuration', async () => {
    listAiDefinitionsMock.mockResolvedValue([
      { id: 'tone', owner: 'tenant', kind: 'instruction', name: 'Tone', enabled: true, available: true, version: 1, estimatedTokens: 5 },
    ])
    getTenantMock.mockResolvedValue({
      id: 'tenant-1',
      slug: 'system',
      displayName: 'System',
      isActive: true,
      localLoginEnabled: true,
      isEditable: false,
      createdAt: '2026-04-24T12:00:00Z',
      updatedAt: '2026-04-24T12:00:00Z',
    })

    const wrapper = await mountView()
    await flushPromises()
    expect(wrapper.find('[data-testid="tenant-nav-connections"]').exists()).toBe(false)
    await openSection(wrapper, 'chat-agents')

    expect(listAiDefinitionsMock).toHaveBeenCalledWith({ kind: 'tenant', id: 'tenant-1' })
    expect(wrapper.get('[data-testid="ai-definition-row"]').text()).toContain('Tone')
    // The System tenant has no AI connections, so the page does not ask for them.
    expect(listTenantChatConnectionsMock).not.toHaveBeenCalled()
  })

  it('shows the stable tenant redirect URI for provider registration', async () => {
    const wrapper = await mountView()
    await flushPromises()
    await openSection(wrapper, 'sso')

    await wrapper.get('[data-testid="provider-add"]').trigger('click')
    await flushPromises()

    const redirectUri = wrapper.get('[data-testid="tenant-provider-redirect-uri"]')
    expect((redirectUri.element as HTMLInputElement).value).toBe('https://propr.example.test/api/auth/external/callback/acme')
  })

  it('creates a tenant provider from the settings screen and shows it in the list', async () => {
    createTenantSsoProviderMock.mockResolvedValue({
      id: 'provider-2',
      tenantId: 'tenant-1',
      displayName: 'Acme Google',
      providerKind: 'Google',
      protocolKind: 'Oidc',
      issuerOrAuthorityUrl: 'https://accounts.google.com',
      clientId: 'google-client-id',
      secretConfigured: true,
      scopes: ['openid', 'email'],
      allowedEmailDomains: ['acme.test'],
      isEnabled: true,
      autoCreateUsers: false,
      createdAt: '2026-04-24T12:30:00Z',
      updatedAt: '2026-04-24T12:30:00Z',
    })

    const wrapper = await mountView()
    await flushPromises()
    await openSection(wrapper, 'sso')

    await wrapper.get('[data-testid="provider-add"]').trigger('click')
    await flushPromises()

    await wrapper.get('[data-testid="provider-display-name"]').setValue('Acme Google')
    await wrapper.get('[data-testid="provider-kind"]').setValue('Google')
    await wrapper.get('[data-testid="provider-protocol-kind"]').setValue('Oidc')
    await wrapper.get('[data-testid="provider-authority-url"]').setValue('https://accounts.google.com')
    await wrapper.get('[data-testid="provider-client-id"]').setValue('google-client-id')
    await wrapper.get('[data-testid="provider-client-secret"]').setValue('google-secret')
    await wrapper.get('[data-testid="provider-scopes"]').setValue('openid, email')
    await wrapper.get('[data-testid="provider-allowed-domains"]').setValue('acme.test')
    await wrapper.get('[data-testid="provider-auto-create-users"]').setValue(false)
    await wrapper.get('[data-testid="provider-submit"]').trigger('submit')
    await flushPromises()

    expect(createTenantSsoProviderMock).toHaveBeenCalledWith(
      'tenant-1',
      expect.objectContaining({
        displayName: 'Acme Google',
        providerKind: 'Google',
        protocolKind: 'Oidc',
        clientId: 'google-client-id',
        clientSecret: 'google-secret',
        scopes: ['openid', 'email'],
        allowedEmailDomains: ['acme.test'],
        autoCreateUsers: false,
      }),
    )
    expect(wrapper.text()).toContain('Acme Google')
    expect(notifyMock).toHaveBeenCalledWith('Tenant provider created.')
  })

  it('edits an existing provider from the settings screen, prefilled and saved via update', async () => {
    updateTenantSsoProviderMock.mockResolvedValue({
      id: 'provider-1',
      tenantId: 'tenant-1',
      displayName: 'Acme Entra (renamed)',
      providerKind: 'EntraId',
      protocolKind: 'Oidc',
      issuerOrAuthorityUrl: 'https://login.microsoftonline.com/common/v2.0',
      clientId: 'acme-client-id',
      secretConfigured: true,
      scopes: ['openid', 'profile', 'email'],
      allowedEmailDomains: ['acme.test'],
      isEnabled: true,
      autoCreateUsers: true,
      createdAt: '2026-04-24T12:00:00Z',
      updatedAt: '2026-04-24T13:00:00Z',
    })

    const wrapper = await mountView()
    await flushPromises()
    await openSection(wrapper, 'sso')

    await wrapper.get('[data-testid="provider-edit"]').trigger('click')
    await flushPromises()

    // The form is prefilled from the provider being edited (the secret stays blank).
    const displayName = wrapper.get('[data-testid="provider-display-name"]')
    expect((displayName.element as HTMLInputElement).value).toBe('Acme Entra')

    await displayName.setValue('Acme Entra (renamed)')
    await wrapper.get('[data-testid="provider-submit"]').trigger('submit')
    await flushPromises()

    expect(updateTenantSsoProviderMock).toHaveBeenCalledWith(
      'tenant-1',
      'provider-1',
      expect.objectContaining({ displayName: 'Acme Entra (renamed)' }),
    )
    expect(createTenantSsoProviderMock).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('Acme Entra (renamed)')
    expect(notifyMock).toHaveBeenCalledWith('Tenant provider updated.')
  })

  it('hides provider management and states the reason when the installation does not allow identity providers of tenants', async () => {
    getAuthOptionsMock.mockResolvedValue({
      edition: 'commercial',
      availableSignInMethods: ['password'],
      capabilities: [
        {
          key: 'sso-authentication',
          isAvailable: true,
          message: null,
        },
      ],
      publicBaseUrl: 'https://propr.example.test/api',
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(listTenantSsoProvidersMock).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="tenant-nav-sso"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('This installation does not allow identity providers of tenants.')
  })

  it('keeps tenant policy editing available while hiding provider management when SSO is unavailable', async () => {
    ssoCapabilityRef.value = {
      isAvailable: false,
      message: 'A commercial license is required to use single sign-on, including in self-hosted deployments.',
    }

    const wrapper = await mountView()
    await flushPromises()

    expect(getTenantMock).toHaveBeenCalledWith('tenant-1')
    expect(listTenantSsoProvidersMock).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('A commercial license is required to use single sign-on, including in self-hosted deployments.')
    expect(wrapper.find('[data-testid="provider-submit"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Tenant memberships are created when someone signs in through an enabled provider')
  })
})
