import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Router } from 'vue-router'
import router from '@/app/router'

let destinations: typeof import('../signInDestination')
let storedValues: Map<string, string>
beforeEach(async () => {
  vi.restoreAllMocks()
  // A session storage of plain functions, so the spies of one test end with the test.
  storedValues = new Map()
  vi.stubGlobal('sessionStorage', {
    getItem: (key: string) => storedValues.get(key) ?? null,
    setItem: (key: string, value: string) => { storedValues.set(key, value) },
    removeItem: (key: string) => { storedValues.delete(key) },
    clear: () => storedValues.clear(),
  })
  vi.resetModules()
  destinations = await import('../signInDestination')
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const pullRequestLink = '/pull-requests/view?provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=42&clientId=1'

describe('validation of a sign-in destination', () => {
  it.each([
    pullRequestLink,
    '/reviews?state=open#latest',
    '/jobs/job-1/protocol#event-12',
    '/tenants/tenant-1?section=members',
    '/reviews?q=' + 'a'.repeat(2048 - '/reviews?q='.length),
  ])('accepts the internal path %s', (path) => {
    expect(destinations.signInDestination(path, router)).toBe(path)
  })

  it.each([
    ['an absolute URL', 'https://evil.example/reviews'],
    ['an absolute URL without a scheme separator', 'https:evil.example'],
    ['a protocol-relative URL', '//evil.example'],
    ['a backslash after the first slash', '/\\evil.example'],
    ['a backslash later in the path', '/reviews\\..\\evil.example'],
    ['a javascript URL', 'javascript:alert(1)'],
    ['an encoded protocol-relative path', '/%2F%2Fevil.example'],
    ['an encoded protocol-relative path without the leading slash', '%2F%2Fevil.example'],
    ['an encoded backslash', '/%5Cevil.example'],
    ['an encoded tab before a second slash', '/%09/evil.example'],
    ['a tab before a second slash', '/\t/evil.example'],
    ['a line break', '/reviews\n//evil.example'],
    ['a malformed encoding', '/reviews%E0%A4%A'],
    ['a value longer than 2,048 characters', '/reviews?q=' + 'a'.repeat(2048)],
    ['the login route', '/login'],
    ['the login route with a destination of its own', '/login?redirect=%2Freviews'],
    ['the callback of a sign-in', '/login/callback'],
    ['the sign-in page of a tenant', '/tenants/acme/login'],
    ['the callback of a tenant sign-in', '/tenants/acme/login/callback'],
    ['the start page', '/'],
    ['a relative path', 'reviews'],
    ['an empty value', ''],
    ['a repeated query value', ['/reviews', '/clients']],
    ['a missing value', undefined],
  ])('rejects %s', (_, value) => {
    expect(destinations.signInDestination(value, router)).toBeUndefined()
  })

  it.each(['/no/such/page', '/reviews/../login'])('rejects the path %s, which matches no page', (path) => {
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    expect(destinations.signInDestination(path, router)).toBeUndefined()
  })

  it('rejects a destination whose resolved address leaves the origin of the app', () => {
    const foreignRouter = {
      resolve: () => ({ matched: [{}], name: 'reviews', href: 'https://evil.example/reviews', fullPath: '/reviews' }),
    } as unknown as Pick<Router, 'resolve'>
    expect(destinations.signInDestination('/reviews', foreignRouter)).toBeUndefined()
  })
})

describe('storage of a sign-in destination', () => {
  it('returns a stored destination once', () => {
    destinations.rememberSignInDestination(pullRequestLink)
    expect(destinations.takeSignInDestination()).toBe(pullRequestLink)
    expect(destinations.takeSignInDestination()).toBeUndefined()
  })

  it('keeps the destination across a page load, as after the return from an identity provider', async () => {
    destinations.rememberSignInDestination(pullRequestLink)
    vi.resetModules()
    const reloaded = await import('../signInDestination')
    expect(reloaded.takeSignInDestination()).toBe(pullRequestLink)
  })

  it('drops a destination after ten minutes', () => {
    vi.useFakeTimers({ now: new Date('2026-12-08T09:00:00Z') })
    destinations.rememberSignInDestination('/reviews')
    vi.setSystemTime(new Date('2026-12-08T09:10:00.001Z'))
    expect(destinations.takeSignInDestination()).toBeUndefined()
  })

  it('drops a stored destination whose lifetime exceeds ten minutes', async () => {
    destinations.rememberSignInDestination('/reviews')
    const [storageKey] = [...storedValues.keys()]
    storedValues.set(storageKey!, JSON.stringify({ path: '/reviews', expiresAt: Date.now() + 24 * 60 * 60 * 1000 }))
    vi.resetModules()
    const reloaded = await import('../signInDestination')
    expect(reloaded.takeSignInDestination()).toBeUndefined()
  })

  it('keeps an earlier destination when a sign-in starts without one', () => {
    destinations.rememberSignInDestination('/reviews')
    destinations.rememberSignInDestination(undefined)
    expect(destinations.takeSignInDestination()).toBe('/reviews')
  })

  it.each(['https://evil.example/', '//evil.example', '/\\evil.example', '/reviews?q=' + 'a'.repeat(2048)])(
    'does not store %s',
    (value) => {
      destinations.rememberSignInDestination(value)
      expect(destinations.takeSignInDestination()).toBeUndefined()
    },
  )

  it('keeps the destination for a sign-in in the same page when the session storage refuses it', () => {
    vi.spyOn(sessionStorage, 'setItem').mockImplementation(() => { throw new Error('storage unavailable') })
    destinations.rememberSignInDestination('/reviews')
    expect(destinations.takeSignInDestination()).toBe('/reviews')
  })

  it('opens no destination in the same page when the stored destination cannot be removed', () => {
    destinations.rememberSignInDestination('/reviews')
    vi.spyOn(sessionStorage, 'removeItem').mockImplementation(() => { throw new Error('storage unavailable') })

    expect(destinations.takeSignInDestination()).toBeUndefined()
    // The stored destination stays in the storage and does not open on a later visit of the start page either.
    expect(destinations.takeSignInDestination()).toBeUndefined()
  })

  it('opens no destination after a page load when the stored destination cannot be removed', async () => {
    destinations.rememberSignInDestination('/reviews')
    vi.resetModules()
    const reloaded = await import('../signInDestination')
    vi.spyOn(sessionStorage, 'removeItem').mockImplementation(() => { throw new Error('storage unavailable') })
    expect(reloaded.takeSignInDestination()).toBeUndefined()
  })

  it('opens no destination when the session storage cannot be read and may still hold the stored copy', () => {
    destinations.rememberSignInDestination('/reviews')
    const getItem = vi.spyOn(sessionStorage, 'getItem').mockImplementation(() => { throw new Error('storage unavailable') })

    expect(destinations.takeSignInDestination()).toBeUndefined()
    // Once reads work again, the stored copy is still there, and the start page opens it once.
    getItem.mockRestore()
    expect(destinations.takeSignInDestination()).toBe('/reviews')
  })

  it('keeps the destination in memory usable when the session storage refused the write and cannot be read', () => {
    vi.spyOn(sessionStorage, 'setItem').mockImplementation(() => { throw new Error('storage unavailable') })
    destinations.rememberSignInDestination('/reviews')
    vi.spyOn(sessionStorage, 'getItem').mockImplementation(() => { throw new Error('storage unavailable') })

    expect(destinations.takeSignInDestination()).toBe('/reviews')
    expect(destinations.takeSignInDestination()).toBeUndefined()
  })
})

describe('redirect query of a sign-in page or callback address', () => {
  it('carries an absolute path of the app', () => {
    expect(destinations.destinationQuery(pullRequestLink)).toEqual({ redirect: pullRequestLink })
  })

  it.each(['https://evil.example/', '//evil.example', '/\\evil.example', '/reviews?q=' + 'a'.repeat(2048), undefined, ['/reviews']])(
    'carries no %s',
    (value) => {
      expect(destinations.destinationQuery(value)).toBeUndefined()
    },
  )

  it('carries a destination of up to 1,024 encoded characters in the callback address', () => {
    const longest = '/reviews?q=' + 'a'.repeat(1024 - encodeURIComponent('/reviews?q=').length)
    expect(destinations.callbackDestinationQuery(pullRequestLink)).toEqual({ redirect: pullRequestLink })
    expect(destinations.callbackDestinationQuery(longest)).toEqual({ redirect: longest })
  })

  it('leaves a longer destination out of the callback address, which the session storage still carries', () => {
    const tooLong = '/reviews?q=' + 'a'.repeat(1025 - encodeURIComponent('/reviews?q=').length)
    // Characters that the encoding expands count with their encoded length.
    const expanding = '/reviews?q=' + '&'.repeat(400)
    expect(destinations.callbackDestinationQuery(tooLong)).toBeUndefined()
    expect(destinations.callbackDestinationQuery(expanding)).toBeUndefined()
    expect(destinations.destinationQuery(expanding)).toEqual({ redirect: expanding })
  })

  it('carries no external address in the callback address', () => {
    expect(destinations.callbackDestinationQuery('https://evil.example/')).toBeUndefined()
  })
})

describe('login route with a destination', () => {
  it('carries the requested path in the redirect query', () => {
    expect(destinations.loginRouteFor(pullRequestLink)).toEqual({ name: 'login', query: { redirect: pullRequestLink } })
  })

  it('leaves out a path longer than 2,048 characters', () => {
    expect(destinations.loginRouteFor('/reviews?q=' + 'a'.repeat(2048))).toEqual({ name: 'login' })
  })

  it('stores the page that requires sign-in when the session ends on it', () => {
    const route = destinations.loginRouteAfterSessionEnd({ fullPath: pullRequestLink, meta: { requiresAuth: true } })
    expect(route).toEqual({ name: 'login', query: { redirect: pullRequestLink } })
    expect(destinations.takeSignInDestination()).toBe(pullRequestLink)
  })

  it('opens the login page without a destination when the session ends on a page that requires no sign-in', () => {
    expect(destinations.loginRouteAfterSessionEnd({ fullPath: '/403', meta: {} })).toEqual({ name: 'login' })
    expect(destinations.takeSignInDestination()).toBeUndefined()
  })
})
