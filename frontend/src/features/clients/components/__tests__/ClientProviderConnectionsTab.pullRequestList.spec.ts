// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { computed, reactive, ref } from 'vue'

const connection = { id: 'connection-1', displayName: 'Azure DevOps', hostBaseUrl: 'https://dev.azure.com/acme', providerFamily: 'azureDevOps' }
const detailActiveTab = ref('settings')
const scopes = ref([{ id: 'scope-1', displayName: 'acme', isEnabled: true }])

vi.mock('@/features/provider-connections/view-models/useProviderConnectionsViewModel', () => ({
  useProviderConnectionsViewModel: () => ({
    clientId: 'client-1',
    connections: ref([connection]),
    scopes,
    reviewerIdentity: ref(null),
    reviewerCandidates: ref([]),
    loading: ref(false),
    scopesLoading: ref(false),
    reviewerLoading: ref(false),
    saving: ref(false),
    scopeSaving: ref(false),
    showCreateForm: ref(false),
    error: ref(''),
    createError: ref(''),
    editError: ref(''),
    scopeError: ref(''),
    reviewerError: ref(''),
    providerOptionsError: ref(''),
    busyConnectionId: ref(null),
    selectedConnectionId: ref('connection-1'),
    reviewerSearch: ref(''),
    selectedReviewerExternalUserId: ref(null),
    detailActiveTab,
    createForm: reactive({}),
    editForm: reactive({}),
    scopeForm: reactive({}),
    selectedConnection: computed(() => connection),
    editSecretRequired: ref(false),
    providerOptions: ref([]),
    hasEnabledProviderOptions: ref(true),
    multipleProviderUpgradeMessage: ref(''),
    canCreateConnection: ref(true),
  }),
}))

import ClientProviderConnectionsTab from '@/features/clients/components/ClientProviderConnectionsTab.vue'

describe('ClientProviderConnectionsTab pull request list page', () => {
  it('opens the selection of the repositories for the pull request list from the connection navigation', async () => {
    const wrapper = mount(ClientProviderConnectionsTab, {
      props: { clientId: 'client-1' },
      global: {
        stubs: {
          teleport: true,
          ProviderConnectionForm: true,
          ProviderConnectionStatusList: true,
          ProviderConnectionAuditTrail: true,
          ProviderScopePicker: true,
          ReviewerIdentityPicker: true,
          PullRequestListRepositoryPicker: { props: ['clientId', 'connectionId', 'scopes'], template: '<div data-testid="picker">{{ connectionId }}</div>' },
        },
      },
    })

    const link = wrapper.findAll('.sidebar-nav-link').find((button) => button.text().includes('Pull Request List'))!
    await link.trigger('click')

    expect(detailActiveTab.value).toBe('pull-request-list')
    expect(wrapper.get('[data-testid="picker"]').text()).toBe('connection-1')
  })
})
