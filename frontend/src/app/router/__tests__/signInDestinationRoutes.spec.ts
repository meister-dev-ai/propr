import { computed, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { Router } from 'vue-router'

const authenticated = ref(false)
const admin = ref(true)
vi.mock('@/composables/useSession', () => ({ useSession: () => ({
  isAuthenticated: computed(() => authenticated.value),
  isAdmin: computed(() => admin.value),
  clientRoles: computed(() => (admin.value ? { '1': 1 } : {})),
  tenantRoles: ref({}),
  hasClientRole: () => admin.value,
  hasTenantRole: () => false,
  isCapabilityAvailable: () => true,
}) }))
const page = { default: { template: '<div />' } }
vi.mock('@/features/auth/views/LoginView.vue', () => page)
vi.mock('@/features/auth/views/AccessDeniedView.vue', () => page)
vi.mock('@/features/auth/views/ExtensionConsentView.vue', () => page)
vi.mock('@/features/clients/views/ClientsView.vue', () => page)
vi.mock('@/features/reviews/views/ReviewHistoryView.vue', () => page)
vi.mock('@/features/pull-requests/views/PullRequestView.vue', () => page)
vi.mock('@/features/settings/views/SignInLinkConfirmationView.vue', () => page)
vi.mock('@/features/users/views/UsersView.vue', () => page)
// The code of the settings page fails to load, as a chunk does that the browser cannot fetch. Vitest wraps the error of
// the factory in an error of its own, so the tests expect a rejection without its text.
vi.mock('@/features/settings/views/SettingsView.vue', () => {
  throw new Error('The code of the page could not be loaded.')
})

const pullRequestQuery = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: '1' }
const pullRequestLink = '/pull-requests/view?provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=42&clientId=1'

function expectPullRequestView() {
  expect(router.currentRoute.value.name).toBe('pull-request-view')
  expect(router.currentRoute.value.query).toEqual(pullRequestQuery)
}

let router: Router
let destinations: typeof import('@/features/auth/signInDestination')
beforeEach(async () => {
  vi.restoreAllMocks()
  vi.resetModules()
  sessionStorage.clear()
  authenticated.value = false
  admin.value = true
  window.history.replaceState({}, '', '/')
  router = (await import('@/app/router')).default
  destinations = await import('@/features/auth/signInDestination')
})

/** Signs in the way the login page does: it stores the destination from its query and opens the start page. */
async function signIn() {
  authenticated.value = true
  destinations.rememberSignInDestination(router.currentRoute.value.query.redirect)
  await router.push({ name: 'home' })
}

describe('destination of a sign-in in the router', () => {
  it('sends a signed-out visit of a pull request link to the login page with the link as destination', async () => {
    await router.push(pullRequestLink)
    expect(router.currentRoute.value.name).toBe('login')
    expect(router.currentRoute.value.query).toEqual({ redirect: pullRequestLink })
  })

  it('sends a signed-out visit of an address longer than 2,048 characters to the login page without a destination', async () => {
    await router.push('/reviews?q=' + 'a'.repeat(2048))
    expect(router.currentRoute.value.name).toBe('login')
    expect(router.currentRoute.value.query).toEqual({})
  })

  it('opens the requested pull request after the sign-in', async () => {
    await router.push(pullRequestLink)
    await signIn()
    expectPullRequestView()
  })

  it.each([
    ['an external address', 'https://evil.example/'],
    ['a protocol-relative address', '//evil.example'],
    ['the login page', '/login'],
  ])('opens the start page when the destination is %s', async (_, redirect) => {
    await router.push({ name: 'login', query: { redirect } })
    await signIn()
    expect(router.currentRoute.value.name).toBe('clients')
  })

  it('stores the destination again when its page fails to load', async () => {
    authenticated.value = true
    destinations.rememberSignInDestination('/settings')

    await expect(router.push({ name: 'home' })).rejects.toThrow()

    expect(destinations.takeSignInDestination()).toBe('/settings')
  })

  it('stores no destination when a page fails to load outside the start of a sign-in', async () => {
    authenticated.value = true
    await router.push('/reviews')

    await expect(router.push('/settings')).rejects.toThrow()

    expect(destinations.takeSignInDestination()).toBeUndefined()
  })

  it('stores no destination again after the page of the destination has opened', async () => {
    await router.push(pullRequestLink)
    await signIn()
    expectPullRequestView()

    await expect(router.push('/settings')).rejects.toThrow()

    expect(destinations.takeSignInDestination()).toBeUndefined()
  })

  it('lets the access guards decide about a destination the user cannot open', async () => {
    admin.value = false
    await router.push('/users')
    await signIn()
    expect(router.currentRoute.value.name).toBe('access-denied')
  })

  it('sends a signed-in user from the login page to its destination', async () => {
    authenticated.value = true
    await router.push({ name: 'login', query: { redirect: pullRequestLink } })
    expectPullRequestView()
  })

  it('sends a signed-in user from the login page to the start page when the destination is external', async () => {
    authenticated.value = true
    await router.push({ name: 'login', query: { redirect: 'https://evil.example/' } })
    expect(router.currentRoute.value.name).toBe('clients')
  })

  it('opens the extension consent before the destination and drops the destination', async () => {
    await router.push(pullRequestLink)
    ;(await import('@/features/auth/extensionSignInContinuation')).rememberExtensionSignIn('protected-request')
    await signIn()
    expect(router.currentRoute.value.name).toBe('extension-consent')
    expect(router.currentRoute.value.query).toEqual({ request: 'protected-request' })

    await router.push({ name: 'home' })
    expect(router.currentRoute.value.name).toBe('clients')
  })

  it('opens the confirmation of a waiting tenant sign-in link with the destination in its query', async () => {
    await router.push(pullRequestLink)
    ;(await import('@/features/auth/pendingSignInLink')).rememberPendingLinkConfirmation()
    await signIn()
    expect(router.currentRoute.value.name).toBe('sign-in-link')
    expect(router.currentRoute.value.query).toEqual({ redirect: pullRequestLink })
  })

  it('opens the confirmation of a waiting tenant sign-in link without a query when no destination is stored', async () => {
    await router.push({ name: 'login' })
    ;(await import('@/features/auth/pendingSignInLink')).rememberPendingLinkConfirmation()
    await signIn()
    expect(router.currentRoute.value.name).toBe('sign-in-link')
    expect(router.currentRoute.value.query).toEqual({})
  })

  it('returns to the page on which the session ended, also after a navigation to the login page without the query', async () => {
    authenticated.value = true
    await router.push(pullRequestLink)
    authenticated.value = false
    await router.replace(destinations.loginRouteAfterSessionEnd(router.currentRoute.value))
    expect(router.currentRoute.value.query).toEqual({ redirect: pullRequestLink })

    // A page whose request was refused navigates to the login page on its own.
    await router.push({ name: 'login' })
    await signIn()
    expectPullRequestView()
  })
})
