<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <header class="app-header">
    <a href="https://meister-dev.ai" target="_blank" rel="noopener noreferrer" class="app-brand">
      <img :src="icon" alt="" aria-hidden="true" class="app-icon"/>
      <div>
        <span class="app-title">ProPR</span>
        <span class="app-subtitle">Admin Console</span>
        <span :class="['app-edition-badge', edition === 'commercial' ? 'app-edition-badge-commercial' : 'app-edition-badge-community']">
          {{ edition === 'commercial' ? 'Commercial' : 'Community' }}
        </span>
      </div>
    </a>
    <nav class="app-nav">
      <RouterLink v-if="canViewClients" :to="{ name: 'clients' }" class="nav-link" :class="{ 'router-link-active': $route.name === 'clients' || $route.name === 'client-detail' }"><i class="fi fi-rr-users"></i> Clients</RouterLink>
      <RouterLink :to="{ name: 'reviews' }" class="nav-link" :class="{ 'router-link-active': $route.name === 'reviews' || $route.name === 'job-protocol' || ($route.name === 'pull-request-view' && readOrigin($route.query) === 'reviews') }"><i class="fi fi-rr-search"></i> Reviews</RouterLink>
      <RouterLink :to="{ name: 'pull-requests' }" class="nav-link" data-testid="nav-pull-requests" :class="{ 'router-link-active': $route.name === 'pull-requests' || ($route.name === 'pull-request-view' && readOrigin($route.query) === 'pull-requests') }"><i class="fi fi-rr-code-pull-request"></i> Pull Requests</RouterLink>
      <!-- Absent rather than disabled when the capability is not licensed: a link that cannot go anywhere is
           worse than no link. The route guard and the server both repeat the check. -->
      <RouterLink v-if="canViewCodeQuality" :to="{ name: 'code-quality' }" class="nav-link" :class="{ 'router-link-active': $route.name === 'code-quality' }"><i class="fi fi-rr-chart-histogram"></i> Code Quality</RouterLink>
      <div v-if="hasAnyAdministrationAccess" class="nav-dropdown" @mouseenter="adminDropdownOpen = true" @mouseleave="adminDropdownOpen = false">
        <button class="nav-link dropdown-toggle" :class="{ 'router-link-active': $route.name === 'tenant-directory' || $route.name === 'tenant-settings' || $route.name === 'tenant-members' || $route.name === 'users' || $route.name === 'elevations' || $route.name === 'thread-memory' || $route.name === 'provider-settings' || $route.name === 'provider-add-ins' || $route.name === 'licensing' || $route.name === 'usage-statistics' || $route.name === 'runners' || $route.name === 'runners-all' || $route.name === 'reviewer-performance' }" @click="adminDropdownOpen = !adminDropdownOpen">
          <i class="fi fi-rr-shield-check"></i> Administration
          <!-- A dot rather than a count or an error colour. Shown only to platform administrators, who are
               the only ones who can act on it. -->
          <span v-if="showUpdateBadge" class="update-dot" data-testid="update-available-dot" role="img" :title="updateBadgeTitle" :aria-label="updateBadgeTitle"></span>
          <i class="fi fi-rr-angle-small-down ml-1 text-xs"></i>
        </button>
        <div v-if="adminDropdownOpen" class="dropdown-menu">
          <div v-if="defaultTenantAdminRoute || isAdmin" class="dropdown-section">
            <p class="dropdown-section-title">Access</p>
          <RouterLink v-if="defaultTenantAdminRoute" :to="defaultTenantAdminRoute" class="dropdown-item" :class="{ 'active': $route.name === 'tenant-directory' || $route.name === 'tenant-settings' || $route.name === 'tenant-members' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-building"></i> Tenants</RouterLink>
          <RouterLink v-if="isAdmin" :to="{ name: 'users' }" class="dropdown-item" :class="{ 'active': $route.name === 'users' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-user"></i> Users</RouterLink>
          <RouterLink v-if="canViewElevations" :to="{ name: 'elevations' }" class="dropdown-item" :class="{ 'active': $route.name === 'elevations' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-eye"></i> Elevations</RouterLink>
          </div>
          <div v-if="isAdmin" class="dropdown-section">
            <p class="dropdown-section-title">Providers</p>
          <RouterLink v-if="isAdmin" :to="{ name: 'provider-settings' }" class="dropdown-item" :class="{ 'active': $route.name === 'provider-settings' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-plug-connection"></i> SCM Providers</RouterLink>
          <RouterLink v-if="isAdmin" :to="{ name: 'provider-add-ins' }" class="dropdown-item" :class="{ 'active': $route.name === 'provider-add-ins' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-puzzle"></i> AI Provider Add-ins</RouterLink>
          </div>
          <div v-if="isAdmin || defaultRunnersRoute" class="dropdown-section">
            <p class="dropdown-section-title">Operations</p>
          <RouterLink v-if="defaultRunnersRoute" :to="defaultRunnersRoute" class="dropdown-item" :class="{ 'active': $route.name === 'runners' || $route.name === 'runners-all' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-computer"></i> Runners</RouterLink>
          <RouterLink v-if="isAdmin" :to="{ name: 'thread-memory' }" class="dropdown-item" :class="{ 'active': $route.name === 'thread-memory' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-brain"></i> Memory</RouterLink>
          </div>
          <div v-if="isAdmin || canViewReviewerPerformance" class="dropdown-section">
            <p class="dropdown-section-title">Installation</p>
          <RouterLink v-if="isAdmin" :to="{ name: 'licensing' }" class="dropdown-item" :class="{ 'active': $route.name === 'licensing' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-badge"></i> Licensing</RouterLink>
          <RouterLink v-if="isAdmin" :to="{ name: 'usage-statistics' }" class="dropdown-item" :class="{ 'active': $route.name === 'usage-statistics' }" @click="adminDropdownOpen = false">
            <i class="fi fi-rr-info"></i> Usage Statistics
            <span v-if="showUpdateBadge" class="update-dot" data-testid="update-available-item-dot" role="img" :title="updateBadgeTitle" :aria-label="updateBadgeTitle"></span>
          </RouterLink>
          <RouterLink v-if="canViewReviewerPerformance" :to="{ name: 'reviewer-performance' }" class="dropdown-item" :class="{ 'active': $route.name === 'reviewer-performance' }" @click="adminDropdownOpen = false"><i class="fi fi-rr-chart-line-up"></i> Reviewer Performance</RouterLink>
          </div>
        </div>
      </div>
    </nav>
    <div class="header-actions">
      <slot name="notifications" />
      <LicenseExpiryNotice />
      <a
        href="https://github.com/meister-dev-ai/propr"
        target="_blank"
        rel="noopener noreferrer"
        class="nav-link nav-link-button github-link"
        aria-label="View source on GitHub"
        title="View source on GitHub"
      >
        <span class="github-icon" aria-hidden="true" v-html="githubMark"></span>
        <span>GitHub</span>
      </a>
      <RouterLink :to="{ name: 'settings' }" class="nav-link nav-link-button" :class="{ 'router-link-active': $route.name === 'settings' }" aria-label="Settings" title="Settings">
        <i class="fi fi-rr-settings"></i>
        <span>Settings</span>
      </RouterLink>
      <button class="logout-btn" @click="logout" aria-label="Logout">
        <i class="fi fi-rr-exit"></i>
        <span>Logout</span>
      </button>
    </div>
  </header>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import { useSession } from '@/composables/useSession'
import { RoleLevel } from '@/composables/roles'
import { useUsageStatistics } from '@/composables/useUsageStatistics'
import icon from '@/assets/logo_standalone.png'
import githubMark from '@/assets/icons/github.svg?raw'
import LicenseExpiryNotice from '@/features/licensing/components/LicenseExpiryNotice.vue'
// The PR view reads its origin with readOrigin, so the header highlights the list that its back link returns to.
import { readOrigin } from '@/features/pull-requests/pullRequestViewRoute'

const router = useRouter()
const { logout: endSession, isAdmin, clientRoles, tenantRoles, edition, isCapabilityAvailable } = useSession()
const {
  updateAvailable,
  advisories,
  load: loadUsageStatistics,
  reset: resetUsageStatistics,
} = useUsageStatistics()

/** True for global admins or users with any visible client role. */
const canViewClients = computed(
  () => isAdmin.value || Object.values(clientRoles.value).some((r) => r >= RoleLevel.Viewer),
)

/**
 * Client access plus the licence, which is the whole rule for the code-quality views. A licence is not a role, so
 * an administrator of an installation without the capability sees no entry either.
 */
const canViewCodeQuality = computed(
  () => canViewClients.value && isCapabilityAvailable('code-insights'),
)

// A tenant-administration role plus the licence. The API gates tenant administration on the capability, so an
// entry shown without it would lead to a refusal rather than a page.
const canAccessTenantAdministration = computed(
  () => isCapabilityAvailable('multi-tenancy') && (isAdmin.value || Object.values(tenantRoles.value).some((role) => role >= 1)),
)

// Elevations are part of multi-tenancy. The route guard and the API check the capability as well.
const canViewElevations = computed(() => isAdmin.value && isCapabilityAvailable('multi-tenancy'))

const hasAnyTenantAdminRole = computed(
  () => isAdmin.value || Object.values(tenantRoles.value).some((role) => role >= 1),
)

/**
 * Reviewer performance judges the tool from AI-estimated evidence, so it sits with the other operator surfaces:
 * platform administration or tenant administration, plus the licence.
 */
const canViewReviewerPerformance = computed(
  () => hasAnyTenantAdminRole.value && isCapabilityAvailable('code-insights'),
)

/**
 * No badge when there is nothing to compare. An installation with usage statistics off, or one that has never
 * reached the receiver, has no reported version, so nothing is rendered.
 */
const showUpdateBadge = computed(() => isAdmin.value && updateAvailable.value)

const updateBadgeTitle = computed(() =>
  advisories.value.length > 0
    ? 'A security advisory applies to the version you are running'
    : 'A newer release is available',
)

onMounted(refreshUpdateStatus)
watch(isAdmin, refreshUpdateStatus)

// The header renders only while a session is active, so this unmounts on sign-out. Clearing here stops the
// next session from rendering the previous session's installation state.
onUnmounted(resetUsageStatistics)

// Forced, because the header mounts once per session and the cached state may belong to the previous one.
function refreshUpdateStatus(): void {
  if (isAdmin.value) {
    void loadUsageStatistics(true)
  }
}

const defaultTenantAdminRoute = computed(() => {
  return canAccessTenantAdministration.value ? { name: 'tenant-directory' } : null
})

/**
 * A platform administrator administers every tenant, so their entry is the installation-wide fleet. They
 * hold no tenant membership to resolve an id from, and deriving one from memberships hid this entry from
 * precisely the operators the API accepts. A tenant's own administrators go to their own tenant. Hidden
 * without the capability, which is also what the route guard and the API enforce.
 */
const defaultRunnersRoute = computed(() => {
  if (!isCapabilityAvailable('distributed-execution')) {
    return null
  }

  if (isAdmin.value) {
    return { name: 'runners-all' }
  }

  const tenantId = Object.entries(tenantRoles.value).find(([, role]) => role >= 1)?.[0]
  return tenantId ? { name: 'runners', params: { tenantId } } : null
})

/**
 * The dropdown is shown when it would hold at least one entry. Tenant administration is one licensed entry
 * among several, so a tenant administrator of an installation without multi-tenancy still reaches the entries
 * their other capabilities give them.
 */
const hasAnyAdministrationAccess = computed(
  () => isAdmin.value
    || canAccessTenantAdministration.value
    || canViewReviewerPerformance.value
    || defaultRunnersRoute.value !== null,
)

const adminDropdownOpen = ref(false)

async function logout() {
  await endSession()
  router.push({ name: 'login' })
}
</script>

<style scoped>
.app-nav {
  display: flex;
  gap: 2rem;
  align-items: center;
  justify-content: center;
  flex: 1;
  margin: 0 2rem;
}

.header-actions {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.nav-link {
  color: var(--color-text);
  text-decoration: none;
  font-size: 0.95rem;
  font-weight: 500;
  opacity: 0.7;
  transition: all 0.2s;
  padding: 0.5rem 0;
  border-bottom: 2px solid transparent;
}

.nav-link:hover,
.nav-link.router-link-active {
  opacity: 1;
  color: var(--color-text);
  border-bottom-color: var(--color-accent);
}

.nav-link-button {
  display: inline-flex;
  align-items: center;
  gap: 0.5rem;
  border: 1px solid var(--color-border);
  border-radius: 0.75rem;
  padding: 0.55rem 0.9rem;
  background: var(--color-surface);
  color: var(--color-text-muted);
  font-weight: 600;
  font-size: 0.95rem;
  opacity: 1;
}

.nav-link-button.router-link-active,
.nav-link-button:hover {
  border-color: rgba(34, 211, 238, 0.3);
  background: rgba(34, 211, 238, 0.08);
}

.nav-link-button i {
  color: var(--color-accent);
}

/* The SVG is injected via v-html, so it carries no scoped-style attribute;
   color cascades through currentColor, and :deep() reaches it for sizing. */
.github-icon {
  display: inline-flex;
  color: var(--color-accent);
}

.github-icon :deep(svg) {
  display: block;
  width: 1.05rem;
  height: 1.05rem;
}

.logout-btn {
  display: inline-flex;
  align-items: center;
  gap: 0.5rem;
  border: 1px solid var(--color-border);
  border-radius: 0.75rem;
  padding: 0.55rem 0.9rem;
  background: var(--color-surface);
  color: var(--color-text-muted);
  font-weight: 600;
  font-size: 0.95rem;
  transition: background-color 0.2s ease, border-color 0.2s ease, color 0.2s ease, transform 0.2s ease;
}

.logout-btn i {
  font-size: 1rem;
  color: var(--color-danger);
}

.logout-btn:hover {
  background: rgba(239, 68, 68, 0.08);
  border-color: rgba(239, 68, 68, 0.28);
  color: var(--color-text);
  transform: translateY(-1px);
}

.app-title {
  display: block;
  font-size: 1.4rem;
  font-weight: 800;
  line-height: 1;
  letter-spacing: -0.04em;
  color: var(--color-text);
}

.app-subtitle {
  display: block;
  margin-top: 0.18rem;
  font-size: 0.7rem;
  color: var(--color-text-muted);
  letter-spacing: 0.12em;
  text-transform: uppercase;
  font-weight: 700;
}

.app-edition-badge {
  display: inline-flex;
  align-items: center;
  margin-top: 0.4rem;
  padding: 0.2rem 0.55rem;
  border-radius: var(--radius-pill);
  font-size: 0.72rem;
  font-weight: 700;
  letter-spacing: 0.04em;
}

.app-edition-badge-community {
  background: rgba(148, 163, 184, 0.16);
  color: var(--color-text-muted);
}

.app-edition-badge-commercial {
  background: rgba(34, 197, 94, 0.16);
  color: var(--color-success);
}

.update-dot {
  display: inline-block;
  width: 0.4rem;
  height: 0.4rem;
  margin-inline-start: 0.35rem;
  border-radius: var(--radius-pill);
  background: var(--color-warning);
  vertical-align: super;
}

/* Dropdown */
.nav-dropdown {
  position: relative;
  display: flex;
  align-items: center;
}

.dropdown-toggle {
  background: none;
  border: none;
  cursor: pointer;
  display: flex;
  align-items: center;
  gap: 0.5rem;
  font-family: inherit;
}

/* Nine entries read as one list, so they are grouped by what an operator came to do. A section shows only
   when one of its own entries does, so a role that hides every entry hides the heading with them. */
.dropdown-section {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
}

.dropdown-section + .dropdown-section {
  margin-top: 0.35rem;
  padding-top: 0.35rem;
  border-top: 1px solid var(--color-border);
}

.dropdown-section-title {
  margin: 0;
  padding: 0.25rem 0.75rem 0.1rem;
  font-size: 0.7rem;
  font-weight: 600;
  letter-spacing: 0.04em;
  text-transform: uppercase;
  color: var(--color-text-muted);
}

.dropdown-menu {
  position: absolute;
  top: 100%;
  left: 50%;
  transform: translateX(-50%);
  margin-top: 0.5rem;
  background: var(--color-surface);
  border: 1px solid var(--color-border);
  border-radius: 0.75rem;
  padding: 0.5rem;
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  min-width: 160px;
  box-shadow: 0 10px 25px -5px rgba(0, 0, 0, 0.3), 0 8px 10px -6px rgba(0, 0, 0, 0.2);
  z-index: 50;
  animation: dropdown-fade-in 0.2s cubic-bezier(0.16, 1, 0.3, 1);
}

/* Invisible bridge so hover doesn't break when moving cursor to dropdown */
.nav-dropdown::after {
  content: '';
  position: absolute;
  top: 100%;
  left: 0;
  right: 0;
  height: 0.75rem;
  z-index: 10;
}

@keyframes dropdown-fade-in {
  from { opacity: 0; transform: translate(-50%, -10px); }
  to { opacity: 1; transform: translate(-50%, 0); }
}

.dropdown-item {
  display: flex;
  align-items: center;
  gap: 0.75rem;
  padding: 0.6rem 0.75rem;
  color: var(--color-text);
  text-decoration: none;
  border-radius: 0.5rem;
  font-size: 0.9rem;
  font-weight: 500;
  transition: all 0.2s;
  opacity: 0.8;
}

.dropdown-item i {
  font-size: 1.1rem;
  opacity: 0.7;
}

.dropdown-item:hover, .dropdown-item.active {
  background: rgba(34, 211, 238, 0.08);
  color: var(--color-accent);
  opacity: 1;
}

.dropdown-item:hover i, .dropdown-item.active i {
  opacity: 1;
}

.ml-1 {
  margin-left: 0.25rem;
}

.text-xs {
  font-size: 0.75rem;
}
</style>
