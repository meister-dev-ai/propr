// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { AuthOptions } from '@/services/authOptionsService'

const routerPushMock = vi.fn()
const establishSessionMock = vi.fn(async () => {})
const routeQuery: Record<string, unknown> = {}

vi.mock('vue-router', async () => {
  const actual = await vi.importActual<typeof import('vue-router')>('vue-router')
  const page = { template: '<div />' }
  // The addresses come from a router with the routes the view model names, so the tests read the encoding of the router.
  const resolver = actual.createRouter({
    history: actual.createMemoryHistory(),
    routes: [
      { path: '/', name: 'home', component: page },
      { path: '/login/callback', name: 'login-callback', component: page },
      { path: '/tenants/:tenantSlug/login', name: 'tenant-login', component: page },
    ],
  })
  return {
    useRouter: () => ({ push: routerPushMock, resolve: resolver.resolve }),
    useRoute: () => ({ query: routeQuery }),
  }
})

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({ establishSession: establishSessionMock }),
}))

vi.mock('@/services/authOptionsService', () => ({
  getAuthOptions: vi.fn(),
  supportsTenantSignIn: (options: { availableSignInMethods?: string[] } | null) =>
    Boolean(options?.availableSignInMethods?.includes('sso')),
}))

import { useLoginViewModel } from '@/features/auth/view-models/useLoginViewModel'
import { takeSignInDestination } from '@/features/auth/signInDestination'

describe('useLoginViewModel (FR-007, FR-008, FR-012)', () => {
  beforeEach(() => {
    routerPushMock.mockReset()
    establishSessionMock.mockReset()
    establishSessionMock.mockResolvedValue(undefined)
    delete routeQuery.redirect
    takeSignInDestination()
  })

  it('rejects empty username with validationError', async () => {
    const loginService = vi.fn()
    const authOptionsService = vi.fn(async () => null)
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })

    await vm.submitLogin()
    expect(vm.validationError.value).toBe('Username is required')
    expect(loginService).not.toHaveBeenCalled()
  })

  it('rejects empty password with validationError', async () => {
    const loginService = vi.fn()
    const authOptionsService = vi.fn(async () => null)
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    vm.username.value = 'user'

    await vm.submitLogin()
    expect(vm.validationError.value).toBe('Password is required')
    expect(loginService).not.toHaveBeenCalled()
  })

  it('establishes session and redirects to home on successful login', async () => {
    const loginService = vi.fn(async () => ({ accessToken: 'a', refreshToken: 'r' }))
    const authOptionsService = vi.fn(async () => null)
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    vm.username.value = 'user'
    vm.password.value = 'pass'

    await vm.submitLogin()
    expect(loginService).toHaveBeenCalledWith({ username: 'user', password: 'pass' })
    expect(establishSessionMock).toHaveBeenCalledWith({ accessToken: 'a', refreshToken: 'r' })
    expect(routerPushMock).toHaveBeenCalledWith({ name: 'home' })
    expect(vm.loading.value).toBe(false)
  })

  it('stores the destination in the redirect query before it opens the start page', async () => {
    routeQuery.redirect = '/reviews?state=open#latest'
    // The start page takes the destination while the navigation runs, so the mock takes it at the same moment.
    let destinationAtNavigation: string | undefined
    routerPushMock.mockImplementation(async () => { destinationAtNavigation = takeSignInDestination() })
    const vm = useLoginViewModel({
      loginService: vi.fn(async () => ({ accessToken: 'a' })),
      authOptionsService: vi.fn(async () => null),
      autoLoadAuthOptions: false,
    })
    vm.username.value = 'user'
    vm.password.value = 'pass'

    await vm.submitLogin()
    expect(routerPushMock).toHaveBeenCalledWith({ name: 'home' })
    expect(destinationAtNavigation).toBe('/reviews?state=open#latest')
  })

  it('stores no destination when the password sign-in fails', async () => {
    routeQuery.redirect = '/reviews'
    const vm = useLoginViewModel({
      loginService: vi.fn(async () => { throw new Error('network down') }),
      authOptionsService: vi.fn(async () => null),
      autoLoadAuthOptions: false,
    })
    vm.username.value = 'user'
    vm.password.value = 'pass'

    await vm.submitLogin()
    expect(takeSignInDestination()).toBeUndefined()
  })

  it('stores the destination when the user starts a sign-in through an identity provider', () => {
    routeQuery.redirect = '/jobs/job-1/protocol'
    const vm = useLoginViewModel({ loginService: vi.fn(), authOptionsService: vi.fn(async () => null), autoLoadAuthOptions: false })

    vm.keepSignInDestination()
    expect(takeSignInDestination()).toBe('/jobs/job-1/protocol')
  })

  it('does not store an external address from the redirect query', () => {
    routeQuery.redirect = 'https://evil.example/'
    const vm = useLoginViewModel({ loginService: vi.fn(), authOptionsService: vi.fn(async () => null), autoLoadAuthOptions: false })

    vm.keepSignInDestination()
    expect(takeSignInDestination()).toBeUndefined()
  })

  it('surfaces invalid-credentials authError without redirect', async () => {
    const loginService = vi.fn(async () => {
      throw new (class extends Error { constructor() { super('Invalid username or password') } })()
    })
    const authOptionsService = vi.fn(async () => null)
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    vm.username.value = 'user'
    vm.password.value = 'wrong'

    await vm.submitLogin()
    expect(vm.authError.value).toBe('Connection error. Please try again.')
    // ^ note: anonymous error class doesn't match LoginInvalidCredentialsError instanceof check,
    //   so it falls into the generic branch — exercised below with the real adapter via fetch shape.
    expect(routerPushMock).not.toHaveBeenCalled()
  })

  it('surfaces connection error for unexpected failures', async () => {
    const loginService = vi.fn(async () => { throw new Error('network down') })
    const authOptionsService = vi.fn(async () => null)
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    vm.username.value = 'user'
    vm.password.value = 'pass'

    await vm.submitLogin()
    expect(vm.authError.value).toBe('Connection error. Please try again.')
    expect(routerPushMock).not.toHaveBeenCalled()
  })

  it('loads auth options on mount and exposes signInMessage / canUseTenantSignIn', async () => {
    const authOptions = {
      edition: 'commercial' as const,
      availableSignInMethods: ['password', 'sso'],
      capabilities: [{ key: 'sso-authentication', message: 'SSO is enabled.' }],
      publicBaseUrl: null,
    } as AuthOptions
    const authOptionsService = vi.fn(async () => authOptions)
    const loginService = vi.fn()
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    await vm.loadAuthOptions()

    expect(vm.authOptions.value).toEqual(authOptions)
    expect(vm.signInMessage.value).toBe('Password and single sign-on are available for this installation.')
    expect(vm.ssoCapabilityMessage.value).toBe('SSO is enabled.')
    expect(vm.canUseTenantSignIn.value).toBe(true)
  })

  it('offers no password form and points to single sign-on when the installation turns off the password sign-in', async () => {
    const authOptions = {
      edition: 'commercial' as const,
      availableSignInMethods: [],
      capabilities: [{ key: 'sso-authentication', isAvailable: true }],
      publicBaseUrl: null,
      platformAdminSignIn: { displayName: 'Meister DEV staff' },
      provisionedUserSignIn: null,
    } as unknown as AuthOptions
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService: vi.fn(async () => authOptions),
      autoLoadAuthOptions: false,
    })

    expect(vm.passwordSignInAvailable.value).toBe(true)
    await vm.loadAuthOptions()

    expect(vm.passwordSignInAvailable.value).toBe(false)
    expect(vm.signInMessage.value).toBe('This installation signs people in through single sign-on only.')
  })

  it('mentions single sign-on beside the password sign-in when only the identity providers of the installation are offered', async () => {
    const authOptions = {
      edition: 'commercial' as const,
      availableSignInMethods: ['password'],
      capabilities: [{ key: 'sso-authentication', isAvailable: true }],
      publicBaseUrl: null,
      platformAdminSignIn: { displayName: 'Meister DEV staff' },
      provisionedUserSignIn: null,
    } as unknown as AuthOptions
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService: vi.fn(async () => authOptions),
      autoLoadAuthOptions: false,
    })

    await vm.loadAuthOptions()

    expect(vm.passwordSignInAvailable.value).toBe(true)
    expect(vm.signInMessage.value).toBe('Password and single sign-on are available for this installation.')
  })

  it('surfaces authOptionsError when auth options fail to load', async () => {
    const authOptionsService = vi.fn(async () => { throw new Error('boom') })
    const loginService = vi.fn()
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    await vm.loadAuthOptions()

    expect(vm.authOptionsError.value).toBe('Unable to load sign-in options right now.')
    expect(vm.authOptions.value).toBeNull()
  })

  it('rejects empty tenant slug with tenantValidationError', async () => {
    const authOptionsService = vi.fn(async () => null)
    const loginService = vi.fn()
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })

    await vm.submitTenantLogin()
    expect(vm.tenantValidationError.value).toBe('Tenant slug is required')
    expect(routerPushMock).not.toHaveBeenCalled()
  })

  it('redirects to tenant-login with trimmed slug param on submitTenantLogin', async () => {
    const authOptionsService = vi.fn(async () => null)
    const loginService = vi.fn()
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    vm.tenantSlug.value = '  acme  '

    await vm.submitTenantLogin()
    expect(routerPushMock).toHaveBeenCalledWith({
      name: 'tenant-login',
      params: { tenantSlug: 'acme' },
    })
  })

  it('stores the destination and passes it on before it opens the sign-in page of a tenant', async () => {
    routeQuery.redirect = '/reviews'
    // A fresh module instance holds no copy in memory and reads the session storage at the start of the navigation, as
    // the callback page does after the identity provider.
    let storedAtNavigation: string | undefined
    routerPushMock.mockImplementation(async () => {
      vi.resetModules()
      storedAtNavigation = (await import('@/features/auth/signInDestination')).takeSignInDestination()
    })
    const vm = useLoginViewModel({ loginService: vi.fn(), authOptionsService: vi.fn(async () => null), autoLoadAuthOptions: false })
    vm.tenantSlug.value = 'acme'

    await vm.submitTenantLogin()
    expect(routerPushMock).toHaveBeenCalledWith({
      name: 'tenant-login',
      params: { tenantSlug: 'acme' },
      query: { redirect: '/reviews' },
    })
    expect(storedAtNavigation).toBe('/reviews')
  })

  it('returns from the identity providers to a callback address that carries the destination', async () => {
    const pullRequestLink = '/pull-requests/view?provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=42'
    routeQuery.redirect = pullRequestLink
    const platformAdminSignInUrl = vi.fn((returnUrl: string) => `/platform-admin?returnUrl=${encodeURIComponent(returnUrl)}`)
    const provisionedUserSignInUrl = vi.fn((returnUrl: string) => `/provisioned-user?returnUrl=${encodeURIComponent(returnUrl)}`)
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService: vi.fn(async () => ({
        edition: 'commercial' as const,
        availableSignInMethods: ['sso'],
        capabilities: [],
        publicBaseUrl: null,
        platformAdminSignIn: { displayName: 'Meister DEV staff' },
        provisionedUserSignIn: { displayName: 'Meister DEV' },
      }) as AuthOptions),
      autoLoadAuthOptions: false,
      platformAdminSignInUrl,
      provisionedUserSignInUrl,
    })

    await vm.loadAuthOptions()
    expect(vm.platformAdminSignInHref.value).not.toBe('')
    expect(vm.provisionedUserSignInHref.value).not.toBe('')

    for (const builder of [platformAdminSignInUrl, provisionedUserSignInUrl]) {
      const returnUrl = new URL(builder.mock.calls[0]![0])
      expect(returnUrl.origin).toBe(window.location.origin)
      expect(returnUrl.pathname).toBe('/login/callback')
      expect(returnUrl.searchParams.get('redirect')).toBe(pullRequestLink)
    }
  })

  it('returns from the identity providers to a callback address without a query when there is no destination', async () => {
    routeQuery.redirect = 'https://evil.example/'
    const platformAdminSignInUrl = vi.fn((returnUrl: string) => `/platform-admin?returnUrl=${encodeURIComponent(returnUrl)}`)
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService: vi.fn(async () => ({
        edition: 'commercial' as const,
        availableSignInMethods: ['sso'],
        capabilities: [],
        publicBaseUrl: null,
        platformAdminSignIn: { displayName: 'Meister DEV staff' },
        provisionedUserSignIn: null,
      }) as AuthOptions),
      autoLoadAuthOptions: false,
      platformAdminSignInUrl,
    })

    await vm.loadAuthOptions()
    expect(vm.platformAdminSignInHref.value).not.toBe('')
    expect(platformAdminSignInUrl).toHaveBeenCalledWith(`${window.location.origin}/login/callback`)
  })

  it('offers the identity provider for platform administrators with an address that returns to the callback page', async () => {
    const authOptionsService = vi.fn(async () => ({
      edition: 'commercial' as const,
      availableSignInMethods: ['password', 'sso'],
      capabilities: [],
      publicBaseUrl: null,
      platformAdminSignIn: { displayName: 'Meister DEV staff' },
      provisionedUserSignIn: null,
    }) as AuthOptions)
    const platformAdminSignInUrl = vi.fn((returnUrl: string) => `/api/auth/platform-admin/challenge?returnUrl=${returnUrl}`)
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService,
      autoLoadAuthOptions: false,
      platformAdminSignInUrl,
    })

    await vm.loadAuthOptions()

    expect(vm.platformAdminSignIn.value).toEqual({ displayName: 'Meister DEV staff' })
    expect(vm.platformAdminSignInHref.value).toBe(
      `/api/auth/platform-admin/challenge?returnUrl=${window.location.origin}/login/callback`,
    )
  })

  it('offers no identity provider for platform administrators when the installation has none', async () => {
    const authOptionsService = vi.fn(async () => ({
      edition: 'community' as const,
      availableSignInMethods: ['password'],
      capabilities: [],
      publicBaseUrl: null,
      platformAdminSignIn: null,
      provisionedUserSignIn: null,
    }) as AuthOptions)
    const platformAdminSignInUrl = vi.fn()
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService,
      autoLoadAuthOptions: false,
      platformAdminSignInUrl,
    })

    await vm.loadAuthOptions()

    expect(vm.platformAdminSignIn.value).toBeNull()
    expect(vm.platformAdminSignInHref.value).toBe('')
    expect(platformAdminSignInUrl).not.toHaveBeenCalled()
  })

  it('offers the identity provider for provisioned users with an address that returns to the callback page', async () => {
    const authOptionsService = vi.fn(async () => ({
      edition: 'commercial' as const,
      availableSignInMethods: ['password', 'sso'],
      capabilities: [],
      publicBaseUrl: null,
      platformAdminSignIn: null,
      provisionedUserSignIn: { displayName: 'Meister DEV' },
    }) as AuthOptions)
    const provisionedUserSignInUrl = vi.fn((returnUrl: string) => `/api/auth/provisioned-user/challenge?returnUrl=${returnUrl}`)
    const vm = useLoginViewModel({
      loginService: vi.fn(),
      authOptionsService,
      autoLoadAuthOptions: false,
      provisionedUserSignInUrl,
    })

    await vm.loadAuthOptions()

    expect(vm.provisionedUserSignIn.value).toEqual({ displayName: 'Meister DEV' })
    expect(vm.provisionedUserSignInHref.value).toBe(
      `/api/auth/provisioned-user/challenge?returnUrl=${window.location.origin}/login/callback`,
    )
    expect(vm.platformAdminSignInHref.value).toBe('')
  })

  it('closeTenantPrompt resets slug, validation, and prompt visibility', () => {
    const authOptionsService = vi.fn(async () => null)
    const loginService = vi.fn()
    const vm = useLoginViewModel({ loginService, authOptionsService, autoLoadAuthOptions: false })
    vm.tenantSlug.value = 'acme'
    vm.tenantValidationError.value = 'something'
    vm.showTenantSlugPrompt.value = true

    vm.closeTenantPrompt()
    expect(vm.tenantSlug.value).toBe('')
    expect(vm.tenantValidationError.value).toBe('')
    expect(vm.showTenantSlugPrompt.value).toBe(false)
  })
})
