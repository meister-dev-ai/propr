// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { createMemoryHistory, createRouter, type Router } from 'vue-router'

const { getPendingLinkMock, confirmLinkMock } = vi.hoisted(() => ({
  getPendingLinkMock: vi.fn(),
  confirmLinkMock: vi.fn(),
}))

vi.mock('@/services/tenantAuthService', async () => ({
  ...(await vi.importActual<typeof import('@/services/tenantAuthService')>('@/services/tenantAuthService')),
  getPendingTenantSignInLink: getPendingLinkMock,
  confirmPendingTenantSignInLink: confirmLinkMock,
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({ username: ref('person'), loadClientRoles: vi.fn(async () => true) }),
}))

const waitingSignIn = {
  tenantSlug: 'globex',
  tenantDisplayName: 'Globex',
  providerDisplayName: 'Globex Entra',
  providerLabel: 'Microsoft',
  email: 'person@acme.test',
  canCreateAccount: false,
  expiresAt: '2026-10-27T10:15:00Z',
}

async function mountView(query: Record<string, string>) {
  const page = { template: '<div />' }
  const { default: SignInLinkConfirmationView } = await import('@/features/settings/views/SignInLinkConfirmationView.vue')
  const router: Router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', name: 'home', component: page },
      { path: '/settings', name: 'settings', component: page },
      { path: '/settings/sign-in-link', name: 'sign-in-link', component: SignInLinkConfirmationView },
      { path: '/reviews', name: 'reviews', component: page },
    ],
  })
  await router.push({ name: 'sign-in-link', query })
  await router.isReady()
  // The global test setup replaces RouterView and RouterLink; this test renders the real components.
  const wrapper = mount({ template: '<router-view />' }, {
    global: { plugins: [router], stubs: { RouterView: false, RouterLink: false } },
  })
  await flushPromises()
  return wrapper
}

describe('SignInLinkConfirmationView', () => {
  beforeEach(() => {
    window.location.hash = ''
    getPendingLinkMock.mockReset()
    getPendingLinkMock.mockResolvedValue(waitingSignIn)
    confirmLinkMock.mockReset()
    confirmLinkMock.mockResolvedValue({ tenantSlug: 'globex' })
  })

  it('opens the requested page after the link when the address carries a destination', async () => {
    const wrapper = await mountView({ redirect: '/reviews?state=open' })

    await wrapper.get('[data-testid="sign-in-link-confirm"]').trigger('click')
    await flushPromises()

    const link = wrapper.get('[data-testid="sign-in-link-destination"]')
    expect(link.text()).toBe('Open the requested page')
    expect(link.attributes('href')).toBe('/reviews?state=open')
    expect(wrapper.find('[data-testid="sign-in-link-start-page"]').exists()).toBe(false)
  })

  it.each<Record<string, string>>([{}, { redirect: 'https://evil.example/' }])('opens the start page after the link for the query %o', async (query) => {
    const wrapper = await mountView(query)

    await wrapper.get('[data-testid="sign-in-link-confirm"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="sign-in-link-start-page"]').text()).toBe('Open the start page')
    expect(wrapper.find('[data-testid="sign-in-link-destination"]').exists()).toBe(false)
  })
})
