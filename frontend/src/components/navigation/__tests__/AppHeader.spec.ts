import { RouterLinkStub, mount } from '@vue/test-utils'
import { computed, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const pushMock = vi.fn()
const clearTokensMock = vi.fn()
const isAdmin = ref(false)
const clientRoles = ref<Record<string, number>>({})
const tenantRoles = ref<Record<string, number>>({})
const edition = ref<'community' | 'commercial'>('commercial')
const availableCapabilities = ref<string[]>([])
const updateAvailable = ref(false)
const advisories = ref<Array<{ id: string; severity: string }>>([])
const loadUsageStatisticsMock = vi.fn()

vi.mock('vue-router', async () => {
  const actual = await vi.importActual<typeof import('vue-router')>('vue-router')

  return {
    ...actual,
    useRouter: () => ({
      push: pushMock,
    }),
  }
})

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    clearTokens: clearTokensMock,
    isAdmin: computed(() => isAdmin.value),
    clientRoles,
    tenantRoles,
    edition: computed(() => edition.value),
    isCapabilityAvailable: (key: string) => availableCapabilities.value.includes(key),
  }),
}))

vi.mock('@/composables/useUsageStatistics', () => ({
  useUsageStatistics: () => ({
    updateAvailable: computed(() => updateAvailable.value),
    advisories: computed(() => advisories.value),
    load: loadUsageStatisticsMock,
  }),
}))

async function mountHeader(routeName = 'reviews', query: Record<string, string> = {}) {
  return mountHeaderWithQuery(routeName, query)
}

async function mountHeaderWithQuery(routeName: string, query: Record<string, string | string[]>) {
  const { default: AppHeader } = await import('@/components/navigation/AppHeader.vue')

  return mount(AppHeader, {
    global: {
      stubs: {
        RouterLink: RouterLinkStub,
        LicenseExpiryNotice: true,
      },
      mocks: {
        $route: {
          name: routeName,
          query,
        },
      },
    },
  })
}

describe('AppHeader', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    isAdmin.value = false
    clientRoles.value = {}
    tenantRoles.value = {}
    edition.value = 'commercial'
    // Tenant administration is licensed, so the entry follows the capability rather than the edition.
    availableCapabilities.value = ['multi-tenancy']
    updateAvailable.value = false
    advisories.value = []
  })

  it('shows Tenants inside the Administration dropdown for tenant administrators', async () => {
    tenantRoles.value = { 'tenant-1': 1 }

    const wrapper = await mountHeader()

    expect(wrapper.text()).not.toContain('TenantsReviews')

    await wrapper.get('.dropdown-toggle').trigger('click')

    const tenantLink = wrapper.findAllComponents(RouterLinkStub)
      .find((component) => component.text() === 'Tenants')

    expect(tenantLink?.props('to')).toEqual({ name: 'tenant-directory' })
    expect(wrapper.text()).toContain('Administration')
  })

  it('keeps global-only entries hidden for tenant administrators', async () => {
    tenantRoles.value = { 'tenant-1': 1 }

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).toContain('Tenants')
    expect(wrapper.text()).not.toContain('Licensing')
    expect(wrapper.text()).not.toContain('SCM Providers')
    expect(wrapper.text()).not.toContain('Users')
    expect(wrapper.text()).not.toContain('Memory')
  })

  it('shows Tenants alongside the existing global administration entries for platform admins', async () => {
    isAdmin.value = true

    const wrapper = await mountHeader('tenant-directory')
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).toContain('Tenants')
    expect(wrapper.text()).toContain('Licensing')
    expect(wrapper.text()).toContain('SCM Providers')
    expect(wrapper.text()).toContain('Users')
    expect(wrapper.text()).toContain('Memory')
  })

  it('offers Elevations to a platform administrator when multi-tenancy is licensed', async () => {
    isAdmin.value = true

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    const elevationsLink = wrapper.findAllComponents(RouterLinkStub)
      .find((component) => component.text() === 'Elevations')

    expect(elevationsLink?.props('to')).toEqual({ name: 'elevations' })
  })

  it('leaves Elevations out for a platform administrator when multi-tenancy is not licensed', async () => {
    isAdmin.value = true
    availableCapabilities.value = []

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).not.toContain('Elevations')
    expect(wrapper.text()).toContain('Users')
  })

  it('shows the Clients navigation for read-only client users', async () => {
    clientRoles.value = { 'client-1': 0 }

    const wrapper = await mountHeader('clients')

    expect(wrapper.text()).toContain('Clients')
  })

  it('hides Tenants when multi-tenancy is not licensed', async () => {
    isAdmin.value = true
    availableCapabilities.value = []

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).not.toContain('Tenants')
    expect(wrapper.text()).toContain('Licensing')
  })

  // The edition can read commercial while the license leaves multi-tenancy out, and the entry follows the
  // capability in that case rather than the edition.
  it('hides Tenants for a tenant administrator when multi-tenancy is not licensed', async () => {
    tenantRoles.value = { 'tenant-1': 1 }
    availableCapabilities.value = []

    const wrapper = await mountHeader()

    expect(wrapper.text()).not.toContain('Tenants')
  })
  it('offers Code Quality when the capability is licensed and the caller can see a client', async () => {
    clientRoles.value = { 'client-1': 0 }
    availableCapabilities.value = ['multi-tenancy', 'code-insights']

    const wrapper = await mountHeader()

    expect(wrapper.text()).toContain('Code Quality')
  })

  it('leaves Code Quality out entirely when the capability is not licensed', async () => {
    // Absent rather than disabled: a link that cannot go anywhere is worse than no link.
    clientRoles.value = { 'client-1': 0 }
    availableCapabilities.value = []

    const wrapper = await mountHeader()

    expect(wrapper.text()).not.toContain('Code Quality')
  })

  it('leaves Code Quality out for an administrator of an unlicensed installation', async () => {
    // A licence is not a role.
    isAdmin.value = true
    availableCapabilities.value = []

    const wrapper = await mountHeader()

    expect(wrapper.text()).not.toContain('Code Quality')
  })

  it('does not offer a client user Reviewer Performance anywhere', async () => {
    // It judges the tool from AI-estimated evidence, so it belongs with the operator surfaces.
    clientRoles.value = { 'client-1': 0 }
    availableCapabilities.value = ['multi-tenancy', 'code-insights']

    const wrapper = await mountHeader()

    expect(wrapper.text()).not.toContain('Reviewer Performance')
  })

  it('offers Reviewer Performance inside Administration to a tenant administrator', async () => {
    tenantRoles.value = { 'tenant-1': 1 }
    availableCapabilities.value = ['multi-tenancy', 'code-insights']

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).toContain('Reviewer Performance')
  })

  // A platform administrator holds no tenant membership, so deriving the link's tenant from memberships
  // hid Runners from precisely the operator the installation-wide API accepts.
  it('points a platform administrator at the installation-wide fleet without a tenant membership', async () => {
    isAdmin.value = true
    tenantRoles.value = {}
    availableCapabilities.value = ['distributed-execution']

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    const runnersLink = wrapper.findAllComponents(RouterLinkStub)
      .find((component) => component.text() === 'Runners')

    expect(runnersLink?.props('to')).toEqual({ name: 'runners-all' })
  })

  it('points a tenant administrator at their own tenant fleet', async () => {
    tenantRoles.value = { 'tenant-1': 1 }
    availableCapabilities.value = ['distributed-execution']

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    const runnersLink = wrapper.findAllComponents(RouterLinkStub)
      .find((component) => component.text() === 'Runners')

    expect(runnersLink?.props('to')).toEqual({ name: 'runners', params: { tenantId: 'tenant-1' } })
  })

  // A provisioned user is a tenant member with client access to the workspaces of its organization. With every
  // capability licensed, the header offers the reviews, the clients and the settings, and no administration.
  it('offers a tenant member with client access no administration entry', async () => {
    tenantRoles.value = { 'tenant-1': 0 }
    clientRoles.value = { 'client-1': 0 }
    availableCapabilities.value = ['multi-tenancy', 'code-insights', 'distributed-execution']

    const wrapper = await mountHeader()

    expect(wrapper.text()).toContain('Reviews')
    expect(wrapper.text()).toContain('Clients')
    expect(wrapper.find('[aria-label="Settings"]').exists()).toBe(true)
    expect(wrapper.find('.dropdown-toggle').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('Tenants')
    expect(wrapper.text()).not.toContain('Users')
  })

  it('keeps Runners hidden from a tenant member who administers nothing', async () => {
    tenantRoles.value = { 'tenant-1': 0 }
    availableCapabilities.value = ['distributed-execution']

    const wrapper = await mountHeader()

    expect(wrapper.text()).not.toContain('Runners')
  })

  it('leaves Runners out for an installation without distributed execution', async () => {
    isAdmin.value = true
    availableCapabilities.value = []

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).not.toContain('Runners')
  })

  it('leaves Reviewer Performance out for an unlicensed installation', async () => {
    isAdmin.value = true
    availableCapabilities.value = []

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).not.toContain('Reviewer Performance')
  })

  it('offers Usage Statistics to a platform administrator', async () => {
    isAdmin.value = true

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    const link = wrapper.findAllComponents(RouterLinkStub)
      .find((component) => component.text().includes('Usage Statistics'))

    expect(link?.props('to')).toEqual({ name: 'usage-statistics' })
  })

  it('hides Usage Statistics from a tenant administrator', async () => {
    // The setting is installation-wide, as is the identity in the payload.
    tenantRoles.value = { 'tenant-1': 1 }

    const wrapper = await mountHeader()
    await wrapper.get('.dropdown-toggle').trigger('click')

    expect(wrapper.text()).not.toContain('Usage Statistics')
  })

  it('highlights Pull Requests for a PR view opened from the pull request list, and Reviews otherwise', async () => {
    const active = (wrapper: Awaited<ReturnType<typeof mountHeader>>) =>
      wrapper.findAll('.nav-link.router-link-active').map((link) => link.text())

    expect(active(await mountHeader('pull-request-view', { from: 'pull-requests' }))).toEqual(['Pull Requests'])
    expect(active(await mountHeader('pull-request-view'))).toEqual(['Reviews'])
  })

  // The PR view trims the origin and takes the first of repeated values; the header reads it the same way.
  it('highlights the list that the back link of the PR view returns to', async () => {
    const active = (wrapper: Awaited<ReturnType<typeof mountHeader>>) =>
      wrapper.findAll('.nav-link.router-link-active').map((link) => link.text())

    expect(active(await mountHeader('pull-request-view', { from: ' pull-requests ' }))).toEqual(['Pull Requests'])
    expect(active(await mountHeaderWithQuery('pull-request-view', { from: ['pull-requests', 'reviews'] }))).toEqual(['Pull Requests'])
    expect(active(await mountHeader('pull-request-view', { from: 'somewhere' }))).toEqual(['Reviews'])
  })

  it('marks a newer release with a dot', async () => {
    isAdmin.value = true
    updateAvailable.value = true

    const wrapper = await mountHeader()

    expect(wrapper.find('[data-testid="update-available-dot"]').exists()).toBe(true)
  })

  it('shows nothing when the receiver has reported nothing', async () => {
    // Nothing is rendered when there is no reported version to compare against, for example on an
    // installation with usage statistics off.
    isAdmin.value = true
    updateAvailable.value = false

    const wrapper = await mountHeader()

    expect(wrapper.find('[data-testid="update-available-dot"]').exists()).toBe(false)
  })

  it('does not mark an update for a user who cannot act on it', async () => {
    tenantRoles.value = { 'tenant-1': 1 }
    updateAvailable.value = true

    const wrapper = await mountHeader()

    expect(wrapper.find('[data-testid="update-available-dot"]').exists()).toBe(false)
    expect(loadUsageStatisticsMock).not.toHaveBeenCalled()
  })
})
