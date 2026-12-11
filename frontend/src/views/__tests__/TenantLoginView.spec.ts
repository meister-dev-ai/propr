import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const getTenantLoginOptionsMock = vi.fn()
const getTenantExternalChallengeUrlMock = vi.fn()
const getAuthOptionsMock = vi.fn()
const resolveMock = vi.fn((to: { params: { tenantSlug: string }; query?: Record<string, string> }) => ({
  href: `/tenants/${to.params.tenantSlug}/login/callback${to.query ? `?${new URLSearchParams(to.query)}` : ''}`,
}))
const routeQuery: Record<string, unknown> = {}

vi.mock('vue-router', async () => {
  const actual = await vi.importActual<typeof import('vue-router')>('vue-router')

  return {
    ...actual,
    useRoute: () => ({
      params: {
        tenantSlug: 'acme',
      },
      query: routeQuery,
    }),
    useRouter: () => ({
      resolve: resolveMock,
    }),
  }
})

vi.mock('@/services/tenantAuthService', () => ({
  getTenantLoginOptions: getTenantLoginOptionsMock,
  getTenantExternalChallengeUrl: getTenantExternalChallengeUrlMock,
}))

vi.mock('@/services/authOptionsService', () => ({
  getAuthOptions: getAuthOptionsMock,
}))

async function mountView() {
  const { default: TenantLoginView } = await import('@/features/tenants/views/TenantLoginView.vue')
  return mount(TenantLoginView)
}

describe('TenantLoginView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    delete routeQuery.redirect

    getTenantExternalChallengeUrlMock.mockImplementation(
      (tenantSlug: string, providerId: string, returnUrl?: string) => {
        const query = returnUrl ? `?returnUrl=${encodeURIComponent(returnUrl)}` : ''
        return `https://api.example.test/auth/external/challenge/${tenantSlug}/${providerId}${query}`
      },
    )

    getAuthOptionsMock.mockResolvedValue({
      edition: 'commercial',
      availableSignInMethods: ['password', 'sso'],
      capabilities: [
        {
          key: 'sso-authentication',
          message: null,
        },
      ],
    })

    getTenantLoginOptionsMock.mockResolvedValue({
      tenantSlug: 'acme',
      localLoginEnabled: true,
      providers: [
        {
          providerId: 'provider-1',
          displayName: 'Acme Entra',
          providerKind: 'EntraId',
          providerLabel: 'Microsoft',
        },
      ],
    })
  })

  it('loads tenant-specific provider options and renders the challenge link', async () => {
    const wrapper = await mountView()
    await flushPromises()

    expect(getTenantLoginOptionsMock).toHaveBeenCalledWith('acme')
    expect(wrapper.text()).toContain('Acme Entra')
    expect(wrapper.text()).toContain('Microsoft')
    expect(wrapper.text()).toContain('Continue with single sign-on')
    expect(wrapper.find('[data-testid="tenant-local-username"]').exists()).toBe(false)

    const providerLink = wrapper.get('[data-testid="tenant-provider-link-provider-1"]')
    expect(providerLink.attributes('href')).toBe(
      'https://api.example.test/auth/external/challenge/acme/provider-1?returnUrl=http%3A%2F%2Flocalhost%3A3000%2Ftenants%2Facme%2Flogin%2Fcallback',
    )
  })

  it('returns from the identity provider to a callback address that carries the destination of the sign-in', async () => {
    routeQuery.redirect = '/reviews?state=open'
    const wrapper = await mountView()
    await flushPromises()

    expect(resolveMock).toHaveBeenCalledWith({
      name: 'tenant-login-callback',
      params: { tenantSlug: 'acme' },
      query: { redirect: '/reviews?state=open' },
    })
    const challenge = new URL(wrapper.get('[data-testid="tenant-provider-link-provider-1"]').attributes('href')!)
    const returnUrl = new URL(challenge.searchParams.get('returnUrl')!)
    expect(returnUrl.pathname).toBe('/tenants/acme/login/callback')
    expect(returnUrl.searchParams.get('redirect')).toBe('/reviews?state=open')
  })

  it('stores the destination of the sign-in when the user follows the provider link', async () => {
    routeQuery.redirect = '/reviews?state=open'
    const { takeSignInDestination } = await import('@/features/auth/signInDestination')
    takeSignInDestination()
    const wrapper = await mountView()
    await flushPromises()
    // jsdom does not navigate; the test stops the navigation to the identity provider after the handler of the page.
    const providerLink = wrapper.get('[data-testid="tenant-provider-link-provider-1"]')
    providerLink.element.addEventListener('click', (event) => event.preventDefault())
    await providerLink.trigger('click')

    expect(takeSignInDestination()).toBe('/reviews?state=open')
  })

  it('renders the installation SSO capability message when present', async () => {
    getAuthOptionsMock.mockResolvedValue({
      edition: 'community',
      availableSignInMethods: ['password'],
      capabilities: [
        {
          key: 'sso-authentication',
          message: 'A commercial license is required to use single sign-on, including in self-hosted deployments.',
        },
      ],
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.text()).toContain('A commercial license is required to use single sign-on, including in self-hosted deployments.')
  })

  it('does not show tenant-local login even when the tenant still reports it as enabled', async () => {
    getTenantLoginOptionsMock.mockResolvedValue({
      tenantSlug: 'acme',
      localLoginEnabled: true,
      providers: [
        {
          providerId: 'provider-1',
          displayName: 'Acme Entra',
          providerKind: 'EntraId',
          providerLabel: 'Microsoft',
        },
      ],
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="tenant-local-username"]').exists()).toBe(false)
  })

  it('states that the installation turns off the identity providers of tenants in place of the providers', async () => {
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
    })
    getTenantLoginOptionsMock.mockResolvedValue({
      tenantSlug: 'acme',
      localLoginEnabled: true,
      providers: [],
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="tenant-sign-in-turned-off"]').exists()).toBe(true)
    expect(wrapper.text()).not.toContain('No external providers are enabled for this tenant.')
  })

  it('shows no provider links when tenant login options omit external providers', async () => {
    getTenantLoginOptionsMock.mockResolvedValue({
      tenantSlug: 'acme',
      localLoginEnabled: true,
      providers: [],
    })

    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.text()).toContain('No external providers are enabled for this tenant.')
    expect(wrapper.find('[data-testid^="tenant-provider-link-"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="tenant-local-username"]').exists()).toBe(false)
  })

  it('keeps a clear route back to the main platform login page', async () => {
    const wrapper = await mountView()
    await flushPromises()

    expect(wrapper.text()).toContain('Back to platform sign-in')
  })
})
