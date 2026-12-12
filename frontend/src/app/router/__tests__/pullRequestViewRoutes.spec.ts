// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { computed, ref } from 'vue'
import { describe, expect, it, vi } from 'vitest'

// The user is a client viewer of client-a and holds no role in client-b.
vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    isAuthenticated: computed(() => true),
    isAdmin: computed(() => false),
    clientRoles: ref<Record<string, number>>({ 'client-a': -1 }),
    tenantRoles: ref<Record<string, number>>({}),
    edition: computed(() => 'commercial' as const),
    hasClientRole: (clientId: string, minRole: number) => clientId === 'client-a' && minRole <= -1,
    hasTenantRole: () => false,
    isCapabilityAvailable: () => true,
  }),
}))

import router from '@/app/router'

describe('client access of the PR view route', () => {
  // The clientId of a shared PR view link selects one of the clients that reach the pull request. The view replaces a
  // client the user does not reach, so the guard lets the link through.
  it('opens a PR view link that names a client without a role of the user', async () => {
    await router.push({ name: 'pull-request-view', query: { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-b' } })

    expect(router.currentRoute.value.name).toBe('pull-request-view')
  })

  it('still refuses a page whose clientId names the client it shows', async () => {
    await router.push({ name: 'job-protocol', params: { id: 'job-1' }, query: { clientId: 'client-b' } })
    expect(router.currentRoute.value.name).toBe('access-denied')

    await router.push({ name: 'job-protocol', params: { id: 'job-1' }, query: { clientId: 'client-a' } })
    expect(router.currentRoute.value.name).toBe('job-protocol')
  })
})
