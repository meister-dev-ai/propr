// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { RouteLocationNormalizedLoaded, Router } from 'vue-router'

// The destination of a sign-in is the page a signed-out user requested, which ProPR opens after the sign-in. The login
// route carries it in its `redirect` query, so it survives a reload of the login page. A sign-in through an identity
// provider carries it in the query of the callback address that the provider returns to, so it also reaches a sign-in
// that runs in another tab. The login page and the callback pages store the destination in the session storage of the
// tab as well. The start page takes the stored destination after the sign-in and removes it.

const key = 'propr:sign-in-destination'
const maxLength = 2048
/** How long a stored destination waits for the end of the sign-in, including a round trip to an identity provider. */
const lifetimeMs = 10 * 60 * 1000

/**
 * The routes that are never a destination: the sign-in pages, the pages that continue a sign-in with a continuation of
 * their own, and the start page, which ProPR opens without a destination anyway.
 */
const routesWithoutReturn = new Set<unknown>([
  'home',
  'login',
  'login-callback',
  'tenant-login',
  'tenant-login-callback',
  'extension-consent',
  'sign-in-link',
])

type StoredDestination = { path: string; expiresAt: number }
type LoginRoute = { name: 'login'; query?: { redirect: string } }

// Holds the destination for a sign-in that ends without leaving the page, also when the session storage refuses it.
// `stored` records whether the session storage accepted the same write.
let remembered: (StoredDestination & { stored: boolean }) | undefined

/**
 * Whether `value` is an absolute path of this app: it starts with a single slash and holds no backslash and no control
 * character, so no browser reads it as an address on another host.
 */
function isAppPath(value: unknown): value is string {
  return typeof value === 'string'
    && value.length <= maxLength
    && value.startsWith('/')
    && !value.startsWith('//')
    && !/[\\\u0000-\u001f\u007f-\u009f]/.test(value)
}

/**
 * The `redirect` query that carries the destination `value` through the sign-in pages and the callback address of an
 * identity provider, or undefined when the value is not an absolute path of this app.
 */
export function destinationQuery(value: unknown): { redirect: string } | undefined {
  return isAppPath(value) ? { redirect: value } : undefined
}

/**
 * The longest encoded destination that the callback address of an identity provider carries. The API keeps the
 * callback address in the cookie of the sign-in flow, which also holds the state of the sign-in and is encrypted, and
 * a browser drops a cookie larger than 4 KB, which fails the sign-in.
 */
const maxCallbackDestinationLength = 1024

/**
 * The `redirect` query for the callback address of an identity provider. A destination longer than 1,024 characters
 * after encoding stays out of the callback address; the session storage of the tab still carries it.
 */
export function callbackDestinationQuery(value: unknown): { redirect: string } | undefined {
  const query = destinationQuery(value)
  return query && encodeURIComponent(query.redirect).length <= maxCallbackDestinationLength ? query : undefined
}

/** The path of `value` without its query and fragment, decoded once, or undefined for a malformed encoding. */
function decodedPathOf(value: string): string | undefined {
  const end = value.search(/[?#]/)
  try {
    return decodeURIComponent(end === -1 ? value : value.slice(0, end))
  } catch {
    return undefined
  }
}

function isSameOrigin(path: string): boolean {
  const origin = typeof window === 'undefined' ? 'http://propr.invalid' : window.location.origin
  try {
    return new URL(path, origin).origin === origin
  } catch {
    return false
  }
}

/**
 * Returns the route ProPR opens for the requested destination `value`, or undefined when the value is not a safe
 * destination. A safe destination is an absolute path of this app of at most 2,048 characters whose path stays such a
 * path when it is decoded, which the router resolves to a page other than a sign-in page, and which stays on the
 * origin of the app.
 */
export function signInDestination(value: unknown, router: Pick<Router, 'resolve'>): string | undefined {
  if (!isAppPath(value) || !isAppPath(decodedPathOf(value))) return undefined

  let resolved: ReturnType<Router['resolve']>
  try {
    resolved = router.resolve(value)
  } catch {
    return undefined
  }

  if (resolved.matched.length === 0 || routesWithoutReturn.has(resolved.name)) return undefined
  return isSameOrigin(value) && isSameOrigin(resolved.href) ? resolved.fullPath : undefined
}

/**
 * Stores the requested destination `value` for the end of the sign-in. A value that is not an absolute path of this
 * app leaves an earlier destination in place, so a sign-in that starts again from a login page without the query, for
 * example after a refused sign-in at an identity provider, still returns to the page the user requested.
 */
export function rememberSignInDestination(value: unknown): void {
  if (!isAppPath(value)) return
  const destination: StoredDestination = { path: value, expiresAt: Date.now() + lifetimeMs }
  let stored = false
  try {
    sessionStorage.setItem(key, JSON.stringify(destination))
    stored = true
  } catch {
    // Without session storage, the destination survives a sign-in in this page, not a round trip to an identity provider.
  }
  remembered = { ...destination, stored }
}

function parseStoredDestination(stored: string): StoredDestination | undefined {
  try {
    const parsed = JSON.parse(stored) as unknown
    if (parsed === null || typeof parsed !== 'object') return undefined
    const { path, expiresAt } = parsed as Partial<StoredDestination>
    return typeof path === 'string' && typeof expiresAt === 'number' ? { path, expiresAt } : undefined
  } catch {
    return undefined
  }
}

/**
 * Reads and removes the stored destination. Returns `'unreadable'` when the session storage cannot be read,
 * `'not-removed'` for a stored destination whose removal fails, and undefined when the session storage holds none.
 */
function takeStoredDestination(): StoredDestination | 'unreadable' | 'not-removed' | undefined {
  let stored: string | null
  try {
    stored = sessionStorage.getItem(key)
  } catch {
    return 'unreadable'
  }
  if (stored === null) return undefined

  try {
    sessionStorage.removeItem(key)
  } catch {
    return 'not-removed'
  }
  return parseStoredDestination(stored)
}

/**
 * Returns the destination of the sign-in when it has not expired, and removes it. A stored destination that cannot be
 * removed would open again on every later visit of the start page, so ProPR then opens no destination at all, neither
 * the stored one nor the copy in memory. The same applies when the session storage cannot be read and the copy in
 * memory was also written to it, because the stored copy may still exist and open once reads work again. When that
 * write failed, the copy in memory stays usable.
 */
export function takeSignInDestination(): string | undefined {
  const inMemory = remembered
  remembered = undefined
  const stored = takeStoredDestination()
  if (stored === 'not-removed') return undefined
  if (stored === 'unreadable' && inMemory?.stored) return undefined
  const destination = inMemory ?? (stored === 'unreadable' ? undefined : stored)
  if (!destination) return undefined

  const remaining = destination.expiresAt - Date.now()
  return remaining > 0 && remaining <= lifetimeMs ? destination.path : undefined
}

/** The login route for a signed-out visit of `fullPath`, with the path as the destination when it qualifies. */
export function loginRouteFor(fullPath: string): LoginRoute {
  const query = destinationQuery(fullPath)
  return query ? { name: 'login', query } : { name: 'login' }
}

/**
 * The login route after the session ended on the page `route`. A page that requires sign-in becomes the destination of
 * the next sign-in. The destination is stored as well, because several pages navigate to the login route without the
 * query when a request is refused after the end of the session, and that navigation replaces this one.
 */
export function loginRouteAfterSessionEnd(route: Pick<RouteLocationNormalizedLoaded, 'fullPath' | 'meta'>): LoginRoute {
  if (!route.meta.requiresAuth) return { name: 'login' }
  rememberSignInDestination(route.fullPath)
  return loginRouteFor(route.fullPath)
}
