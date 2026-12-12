// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { createRouter, createWebHistory } from 'vue-router'
import type { RouteLocationNormalizedGeneric, RouteLocationRaw, RouteRecordRaw } from 'vue-router'
import { useSession } from '@/composables/useSession'
import { RoleLevel } from '@/composables/roles'
import { redirectLegacyPrReview } from '@/features/pull-requests/pullRequestViewRoute'
import { takePendingLinkConfirmation } from '@/features/auth/pendingSignInLink'
import { extensionSignInLoginRoute, isExtensionSignInUnavailable, takeExtensionSignIn } from '@/features/auth/extensionSignInContinuation'
import {
  destinationQuery,
  loginRouteFor,
  rememberSignInDestination,
  signInDestination,
  takeSignInDestination,
} from '@/features/auth/signInDestination'

/**
 * The destination of a sign-in that the start page is opening. The start page removes the stored destination before
 * the navigation to it ends, so the router stores the destination again when the page fails to load, for example when
 * its code cannot be loaded. The recovery link of the callback page then opens the destination once more.
 */
let openingDestination: string | undefined

/** The tenant pages that became sections, by the route name each kept and the section it now opens. */
const TENANT_SECTION_ROUTE_NAMES = {
  settings: 'tenant-settings',
  members: 'tenant-members',
  budget: 'tenant-budget-overview',
  spend: 'tenant-spend',
} as const

const TENANT_SECTION_QUERY = {
  // Settings was the whole page; its landing section is the workspace's default, so it carries no section.
  settings: '',
  members: 'members',
  budget: 'budget',
  spend: 'spend',
} as const

const router = createRouter({
  history: createWebHistory(import.meta.env.BASE_URL),
  routes: [
    {
      path: '/',
      name: 'home',
      redirect: () => {
        const { isAuthenticated, isAdmin, clientRoles, tenantRoles, isCapabilityAvailable } = useSession()
        if (!isAuthenticated.value) {
          return { name: 'login' }
        }

        // Every sign-in ends on the start page, which takes the destination of the sign-in first. The confirmation of a
        // waiting link opens before the destination and receives it in its query, so the confirmation page offers it
        // after the link. The extension consent opens before the destination and drops it.
        const destination = signInDestination(takeSignInDestination(), router)

        // A person who chose to link a waiting tenant sign-in to an existing account signed in to that account, and
        // confirms the link next.
        if (takePendingLinkConfirmation()) {
          return { name: 'sign-in-link', query: destinationQuery(destination) }
        }
        const extension = takeExtensionSignIn()
        if (extension) return extension
        if (destination) {
          openingDestination = destination
          return destination
        }

        const hasAnyAdminRole = isAdmin.value || Object.values(clientRoles.value).some((role) => role >= RoleLevel.Administrator)
        if (hasAnyAdminRole) {
          return { name: 'clients' }
        }

        const firstTenantAdminId = Object.entries(tenantRoles.value)
          .find(([, role]) => role >= 1)?.[0]

        return firstTenantAdminId && isCapabilityAvailable('multi-tenancy')
          ? { name: 'tenant-directory' }
          : { name: 'reviews' }
      },
    },
    {
      path: '/tenants',
      name: 'tenant-directory',
      component: () => import('@/features/tenants/views/TenantDirectoryView.vue'),
      meta: { requiresAuth: true, requiresTenantDirectoryAccess: true, requiresCapability: 'multi-tenancy' },
    },
    {
      path: '/login',
      name: 'login',
      component: () => import('@/features/auth/views/LoginView.vue'),
    },
    {
      path: '/extension/authorize',
      name: 'extension-consent',
      component: () => import('@/features/auth/views/ExtensionConsentView.vue'),
      meta: { requiresAuth: true },
    },
    {
      path: '/login/callback',
      name: 'login-callback',
      component: () => import('@/features/auth/views/LoginCallbackView.vue'),
    },
    {
      path: '/tenants/:tenantSlug/login',
      name: 'tenant-login',
      component: () => import('@/features/tenants/views/TenantLoginView.vue'),
    },
    {
      path: '/tenants/:tenantSlug/login/callback',
      name: 'tenant-login-callback',
      component: () => import('@/features/tenants/views/TenantExternalCallbackView.vue'),
    },
    {
      path: '/tenants/:tenantId',
      name: 'tenant-detail',
      component: () => import('@/features/tenants/views/TenantDetailView.vue'),
      meta: { requiresAuth: true, requiresTenantAdmin: true, requiresCapability: 'multi-tenancy' },
    },
    // What used to be four tenant pages are sections of the workspace above. The routes keep their names and
    // their guard so existing links (and anything holding a bookmark) land on the right section instead of 404.
    ...(['settings', 'members', 'budget', 'spend'] as const).map((section): RouteRecordRaw => ({
      path: `/tenants/:tenantId/${section}`,
      name: TENANT_SECTION_ROUTE_NAMES[section],
      redirect: (to) => ({
        name: 'tenant-detail',
        params: { tenantId: to.params.tenantId },
        query: TENANT_SECTION_QUERY[section] ? { section: TENANT_SECTION_QUERY[section] } : {},
      }),
      meta: { requiresAuth: true, requiresTenantAdmin: true, requiresCapability: 'multi-tenancy' },
    })),
    {
      path: '/clients',
      name: 'clients',
      component: () => import('@/features/clients/views/ClientsView.vue'),
      meta: { requiresAuth: true, requiresClientAccess: true },
    },
    {
      path: '/reviews',
      name: 'reviews',
      component: () => import('@/features/reviews/views/ReviewHistoryView.vue'),
      meta: { requiresAuth: true },
    },
    {
      path: '/pull-requests',
      name: 'pull-requests',
      component: () => import('@/features/pull-requests/views/PullRequestsView.vue'),
      meta: { requiresAuth: true, chatPanel: true },
    },
    {
      path: '/pull-requests/view',
      name: 'pull-request-view',
      component: () => import('@/features/pull-requests/views/PullRequestView.vue'),
      // The clientId of a shared link selects one of the clients that reach the pull request. A recipient without a
      // role in that client opens the pull request through one of their own clients, so the guard does not check it.
      meta: { requiresAuth: true, requiresClientAccess: true, clientQuerySelectsClient: true, chatPanel: true },
    },
    {
      path: '/jobs/:id/protocol',
      name: 'job-protocol',
      component: () => import('@/features/job-protocol/views/JobProtocolView.vue'),
      meta: { requiresAuth: true, requiresClientAccess: true },
    },
    {
      path: '/pats',
      redirect: '/settings',
    },
    {
      path: '/settings',
      name: 'settings',
      component: () => import('@/features/settings/views/SettingsView.vue'),
      meta: { requiresAuth: true },
    },
    {
      // The confirmation of a link between a tenant sign-in that waits in this browser and the account that is signed in.
      path: '/settings/sign-in-link',
      name: 'sign-in-link',
      component: () => import('@/features/settings/views/SignInLinkConfirmationView.vue'),
      meta: { requiresAuth: true },
    },
    {
      path: '/users',
      name: 'users',
      component: () => import('@/features/users/views/UsersView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true },
    },
    {
      path: '/code-quality',
      name: 'code-quality',
      component: () => import('@/features/code-insights/views/CodeQualityView.vue'),
      // What a developer needs from the collected findings: client access plus the licence, no extra role. The
      // capability check mirrors the nav check so a deep link cannot reach what a hidden link would not offer;
      // the server denies it too, so this guard is a courtesy rather than the boundary.
      meta: { requiresAuth: true, requiresClientAccess: true, requiresCapability: 'code-insights' },
    },
    {
      path: '/reviewer-performance',
      name: 'reviewer-performance',
      component: () => import('@/features/code-insights/views/ReviewerPerformanceView.vue'),
      // Judging the reviewer is an operator's job, and the evidence underneath it is AI-estimated and
      // uncalibrated, so it sits with the other Administration entries rather than in front of every developer.
      meta: { requiresAuth: true, requiresAnyTenantAdmin: true, requiresCapability: 'code-insights' },
    },
    {
      // The area used to be one page. A bookmark should land somewhere useful rather than on a 404.
      path: '/code-insights',
      redirect: { name: 'code-quality' },
    },
    {
      path: '/thread-memory',
      name: 'thread-memory',
      component: () => import('@/features/thread-memory/views/ThreadMemoryView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true },
    },
    {
      path: '/provider-settings',
      name: 'provider-settings',
      component: () => import('@/features/provider-settings/views/ProviderSettingsView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true },
    },
    {
      path: '/licensing',
      name: 'licensing',
      component: () => import('@/features/licensing/views/LicensingView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true },
    },
    {
      // Which provider add-ins this host loaded and which it skipped. Platform administrators only, because
      // the directories, the file paths and the content hashes describe the installation.
      path: '/provider-add-ins',
      name: 'provider-add-ins',
      component: () => import('@/features/provider-add-ins/views/ProviderAddInsView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true },
    },
    {
      // What this installation reports about itself, and the control over it. Platform administrators only,
      // because the setting and the identity in the payload are installation-wide.
      path: '/usage-statistics',
      name: 'usage-statistics',
      component: () => import('@/features/usage-statistics/views/UsageStatisticsView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true },
    },
    {
      // The elevations of all platform administrators with the content each one read. Platform administrators
      // only, because the list spans every tenant. Elevations are part of multi-tenancy.
      path: '/elevations',
      name: 'elevations',
      component: () => import('@/features/elevations/views/ElevationsView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true, requiresCapability: 'multi-tenancy' },
    },
    {
      // The whole installation's fleet. Reserved to platform administrators, because it spans tenants and
      // administering one is not grounds for reading the rest — the same rule the API applies.
      path: '/runners',
      name: 'runners-all',
      component: () => import('@/features/runners/views/RunnersView.vue'),
      meta: { requiresAuth: true, requiresAdmin: true, requiresCapability: 'distributed-execution' },
    },
    {
      // One tenant's fleet, for that tenant's own administrators. requiresTenantAdmin checks the tenant
      // named in the route rather than merely that the caller administers something, so this cannot be
      // reached for somebody else's tenant by editing the URL.
      path: '/tenants/:tenantId/runners',
      name: 'runners',
      component: () => import('@/features/runners/views/RunnersView.vue'),
      props: true,
      meta: { requiresAuth: true, requiresTenantAdmin: true, requiresCapability: 'distributed-execution' },
    },
    {
      path: '/clients/:id/providers',
      name: 'client-detail-providers',
      redirect: (to) => ({
        name: 'client-detail',
        params: { id: to.params.id },
        query: { ...to.query, tab: 'providers' },
      }),
      meta: { requiresAuth: true, requiresClientAdmin: true, idParamIsClient: true },
    },
    {
      // Old links name a pull request by the coordinates of a review job. The PR view resolves them to the identity
      // of the pull request.
      path: '/pr-review',
      name: 'pr-review',
      redirect: redirectLegacyPrReview,
      meta: { requiresAuth: true, requiresClientAccess: true },
    },
    {
      path: '/403',
      name: 'access-denied',
      component: () => import('@/features/auth/views/AccessDeniedView.vue'),
    },
    {
      path: '/:id',
      name: 'client-detail',
      component: () => import('@/features/clients/views/ClientDetailView.vue'),
      meta: { requiresAuth: true, requiresClientAccess: true, idParamIsClient: true },
    },
    {
      path: '/:id/procursor/sources/:sourceId/events',
      name: 'client-procursor-source-events',
      component: () => import('@/features/procursor/views/ProCursorSourceEventsView.vue'),
      meta: { requiresAuth: true, requiresClientAdmin: true, idParamIsClient: true },
      // An installation without ProCursor has no source events, so a link to them opens the client page.
      beforeEnter: (to) =>
        useSession().isProCursorConfigured.value || { name: 'client-detail', params: { id: to.params.id } },
    },
  ],
})

const ACCESS_DENIED: RouteLocationRaw = { name: 'access-denied' }

function resolveTenantDirectoryGuard(
  to: RouteLocationNormalizedGeneric,
  isAdmin: boolean,
  tenantRoles: Record<string, number>,
): RouteLocationRaw | undefined {
  if (!to.meta.requiresTenantDirectoryAccess || isAdmin) {
    return undefined
  }
  const hasAnyTenantAdminRole = Object.values(tenantRoles).some((role) => role >= 1)
  return hasAnyTenantAdminRole ? undefined : ACCESS_DENIED
}

/**
 * Denies a route reserved to operators. Satisfied by a platform administrator or by administering any tenant,
 * unlike the tenant-scoped guard below, which checks the tenant named in the route.
 */
function resolveAnyTenantAdminGuard(
  to: RouteLocationNormalizedGeneric,
  isAdmin: boolean,
  tenantRoles: Record<string, number>,
): RouteLocationRaw | undefined {
  if (!to.meta.requiresAnyTenantAdmin || isAdmin) {
    return undefined
  }
  return Object.values(tenantRoles).some((role) => role >= RoleLevel.Administrator) ? undefined : ACCESS_DENIED
}

function resolveTenantAdminGuard(
  to: RouteLocationNormalizedGeneric,
  isAdmin: boolean,
  hasTenantRole: (tenantId: string, minRole: RoleLevel) => boolean,
): RouteLocationRaw | undefined {
  if (!to.meta.requiresTenantAdmin || isAdmin) {
    return undefined
  }
  const routeTenantId = typeof to.params.tenantId === 'string' ? to.params.tenantId : undefined
  return routeTenantId && hasTenantRole(routeTenantId, RoleLevel.Administrator) ? undefined : ACCESS_DENIED
}

function resolveRequiredClientRole(to: RouteLocationNormalizedGeneric): RoleLevel | null {
  if (to.meta.requiresClientAdmin) {
    return RoleLevel.Administrator
  }
  // The pages that require client access only read, so a client viewer opens them; their actions check the role again.
  return to.meta.requiresClientAccess ? RoleLevel.Viewer : null
}

/**
 * The client a route is about, when it names one at all.
 *
 * A route whose `:id` is a client says so with `idParamIsClient`. Without it the parameter is something
 * else (the protocol route's `:id` is a job), and reading that as a client denies the page to everyone
 * except a platform administrator, whose check short-circuits before this one. A route that names no
 * client falls through to the any-client-role check below, with the server as the real boundary. A route
 * with `clientQuerySelectsClient` reads its `clientId` query as a choice among several clients, which the
 * page replaces when the user has no role in it, so that query names no client here.
 */
function resolveRouteClientId(to: RouteLocationNormalizedGeneric): string | undefined {
  if (typeof to.query.clientId === 'string' && to.meta.clientQuerySelectsClient !== true) {
    return to.query.clientId
  }
  return to.meta.idParamIsClient === true && typeof to.params.id === 'string' ? to.params.id : undefined
}

function resolveClientAccessGuard(
  to: RouteLocationNormalizedGeneric,
  isAdmin: boolean,
  hasClientRole: (clientId: string, minRole: RoleLevel) => boolean,
  clientRoles: Record<string, number>,
): RouteLocationRaw | undefined {
  const requiredClientRole = resolveRequiredClientRole(to)
  if (requiredClientRole === null || isAdmin) {
    return undefined
  }

  const routeClientId = resolveRouteClientId(to)
  if (routeClientId) {
    return hasClientRole(routeClientId, requiredClientRole) ? undefined : ACCESS_DENIED
  }

  const hasAnyMatchingRole = Object.values(clientRoles).some((role) => role >= requiredClientRole)
  return hasAnyMatchingRole ? undefined : ACCESS_DENIED
}

/**
 * Denies a route whose licensed capability is unavailable. Applies to admins too: a licence is not a role, and
 * an administrator of an installation that has not bought a capability still cannot use it.
 */
function resolveCapabilityGuard(
  to: RouteLocationNormalizedGeneric,
  isCapabilityAvailable: (key: string) => boolean,
): RouteLocationRaw | undefined {
  const required = to.meta.requiresCapability
  if (typeof required !== 'string') {
    return undefined
  }
  return isCapabilityAvailable(required) ? undefined : ACCESS_DENIED
}

/**
 * Sends a signed-in user from a sign-in page to the start page, which opens the destination in the `redirect` query of
 * the sign-in page. This happens when the user signed in from another tab and reloads the sign-in page.
 */
function resolveLoginRedirectGuard(
  to: RouteLocationNormalizedGeneric,
  isAuthenticated: boolean,
): RouteLocationRaw | undefined {
  if ((to.name !== 'login' && to.name !== 'tenant-login') || !isAuthenticated) {
    return undefined
  }
  rememberSignInDestination(to.query.redirect)
  return { name: 'home' }
}

router.beforeEach((to) => {
  const {
    isAuthenticated,
    isAdmin,
    hasClientRole,
    hasTenantRole,
    clientRoles,
    tenantRoles,
    isCapabilityAvailable,
  } = useSession()

  if (to.meta.requiresAuth && !isAuthenticated.value) {
    if (to.name === 'extension-consent') {
      if (isExtensionSignInUnavailable(to.query)) return
      return extensionSignInLoginRoute(to.query.request)
    }
    return loginRouteFor(to.fullPath)
  }
  if (to.meta.requiresAdmin && !isAdmin.value) {
    return ACCESS_DENIED
  }

  return (
    resolveCapabilityGuard(to, isCapabilityAvailable) ??
    resolveAnyTenantAdminGuard(to, isAdmin.value, tenantRoles.value) ??
    resolveTenantDirectoryGuard(to, isAdmin.value, tenantRoles.value) ??
    resolveTenantAdminGuard(to, isAdmin.value, hasTenantRole) ??
    resolveClientAccessGuard(to, isAdmin.value, hasClientRole, clientRoles.value) ??
    resolveLoginRedirectGuard(to, isAuthenticated.value)
  )
})

router.afterEach(() => {
  openingDestination = undefined
})

router.onError(() => {
  if (openingDestination) rememberSignInDestination(openingDestination)
  openingDestination = undefined
})

export default router
