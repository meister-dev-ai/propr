// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mount } from '@vue/test-utils'
import { reactive } from 'vue'
import { describe, expect, it } from 'vitest'
import ProviderConnectionForm from '@/components/ProviderConnectionForm.vue'

describe('ProviderConnectionForm', () => {
  it('captures create-mode connection details and emits submit', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
        submitButtonClass: 'btn-primary provider-create-submit',
      },
    })

    await wrapper.find('input[placeholder="e.g. GitHub Enterprise"]').setValue('GitHub Enterprise')
    await wrapper.find('input[placeholder="https://github.com"]').setValue('https://github.example.com')
    await wrapper.find('input[placeholder="Paste the provider secret"]').setValue('ghp_test')
    await wrapper.get('.provider-create-submit').trigger('click')

    expect(form.displayName).toBe('GitHub Enterprise')
    expect(form.hostBaseUrl).toBe('https://github.example.com')
    expect(form.secret).toBe('ghp_test')
    expect(wrapper.emitted('submit')).toHaveLength(1)
  })

  it('supports edit-mode save and cancel actions', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: 'GitHub Cloud',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'edit',
        form,
        submitLabel: 'Save Changes',
        busyLabel: 'Saving…',
        showCancel: true,
      },
    })

    expect(wrapper.text()).not.toContain('Provider')
    expect(wrapper.text()).toContain('leave blank to keep current')

    await wrapper.find('input[placeholder="Optional replacement secret"]').setValue('replacement-secret')
    await wrapper.get('.provider-form-submit').trigger('click')
    await wrapper.get('.provider-form-cancel').trigger('click')

    expect(form.secret).toBe('replacement-secret')
    expect(wrapper.emitted('submit')).toHaveLength(1)
    expect(wrapper.emitted('cancel')).toHaveLength(1)
  })

  it('shows required secret copy during an auth-mode change in edit mode', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'appInstallation' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: 'GitHub Cloud',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'edit',
        form,
        secretRequired: true,
        submitLabel: 'Save Changes',
        busyLabel: 'Saving…',
      },
    })

    expect(wrapper.text()).toContain('required for this authentication change')
    expect(wrapper.find('input[placeholder="Paste the GitHub App private key (PEM)"]').exists()).toBe(true)
  })

  it('includes Azure DevOps in the shared provider selector', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    const providerSelect = wrapper.findAll('select')[0]
    expect(providerSelect.exists()).toBe(true)
    expect(providerSelect.findAll('option').map((option) => option.text())).toEqual([
      'Azure DevOps',
      'GitHub',
      'GitLab',
      'Forgejo',
    ])

    await providerSelect.setValue('azureDevOps')

    expect(form.providerFamily).toBe('azureDevOps')
    expect(wrapper.find('input[placeholder="https://dev.azure.com or https://ado-server.example.com/tfs"]').exists()).toBe(true)
  })

  it('shows Azure DevOps OAuth fields in create mode when Azure DevOps is selected', async () => {
    const form = reactive({
      providerFamily: 'azureDevOps' as const,
      hostBaseUrl: 'https://dev.azure.com',
      authenticationKind: 'oauthClientCredentials' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    expect(wrapper.find('input[placeholder="https://dev.azure.com or https://ado-server.example.com/tfs"]').exists()).toBe(true)
    expect(wrapper.find('input[placeholder="contoso.onmicrosoft.com or tenant GUID"]').exists()).toBe(true)
    expect(wrapper.find('input[placeholder="Azure app registration client ID"]').exists()).toBe(true)

    await wrapper.find('input[placeholder="contoso.onmicrosoft.com or tenant GUID"]').setValue('contoso.onmicrosoft.com')
    await wrapper.find('input[placeholder="Azure app registration client ID"]').setValue('11111111-1111-1111-1111-111111111111')

    expect(form.oAuthTenantId).toBe('contoso.onmicrosoft.com')
    expect(form.oAuthClientId).toBe('11111111-1111-1111-1111-111111111111')
    const authenticationSelect = wrapper.findAll('select')[1]!
    expect(authenticationSelect.findAll('option').map(option => option.element.value)).toEqual(['oauthClientCredentials', 'personalAccessToken'])
    expect(form.authenticationKind).toBe('oauthClientCredentials')
    await authenticationSelect.setValue('personalAccessToken')
    expect(form.authenticationKind).toBe('personalAccessToken')
    expect(wrapper.find('input[placeholder="Azure app registration client ID"]').exists()).toBe(false)
  })

  it('shows GitHub App fields and private-key copy for GitHub App authentication', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'appInstallation' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    expect(wrapper.text()).toContain('GitHub App ID')
    expect(wrapper.text()).toContain('Installation ID')
    expect(wrapper.text()).toContain('Private Key (PEM)')
    expect(wrapper.find('input[placeholder="123456"]').exists()).toBe(true)
    expect(wrapper.find('input[placeholder="987654321"]').exists()).toBe(true)
    expect(wrapper.find('input[placeholder="Paste the GitHub App private key (PEM)"]').exists()).toBe(true)

    await wrapper.find('input[placeholder="123456"]').setValue('123456')
    await wrapper.find('input[placeholder="987654321"]').setValue('789012')
    await wrapper.find('input[placeholder="Paste the GitHub App private key (PEM)"]').setValue('-----BEGIN PRIVATE KEY-----')

    expect(form.gitHubAppId).toBe(123456)
    expect(form.gitHubAppInstallationId).toBe(789012)
    expect(form.secret).toBe('-----BEGIN PRIVATE KEY-----')
  })

  it('shows Azure DevOps Server Windows-account fields only for self-hosted windows auth', async () => {
    const form = reactive({
      providerFamily: 'azureDevOps' as const,
      hostBaseUrl: 'https://ado-server.example.com/tfs',
      authenticationKind: 'windowsUserAccount' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    const textInputs = wrapper.findAll('input[type="text"]')
    expect(textInputs.some((input) => input.attributes('placeholder')?.includes('ado-user'))).toBe(true)
    expect(wrapper.find('input[placeholder="contoso.onmicrosoft.com or tenant GUID"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('require HTTPS')
    expect(wrapper.text()).toContain('trusted inside that runtime')

    const authOptions = wrapper.findAll('select')[1].findAll('option').map((option) => option.text())
    expect(authOptions).toContain('Windows User Account')

    const userNameInput = textInputs.find((input) => input.attributes('placeholder')?.includes('ado-user'))
    expect(userNameInput).toBeTruthy()
    await userNameInput!.setValue('CONTOSO\\ado-user')
    expect(form.userName).toBe('CONTOSO\\ado-user')
  })

  it('does not show the Azure DevOps Server HTTPS hint for hosted Azure DevOps', async () => {
    const form = reactive({
      providerFamily: 'azureDevOps' as const,
      hostBaseUrl: 'https://dev.azure.com',
      authenticationKind: 'oauthClientCredentials' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    expect(wrapper.text()).not.toContain('require HTTPS')
    expect(wrapper.text()).not.toContain('trusted inside that runtime')
  })

  it('renders the data-retention switches and days input with the default hint', () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '',
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    expect(wrapper.text()).toContain('Data retention')
    expect(wrapper.find('[data-testid="retention-store-threads"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="retention-store-diffs"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="retention-days"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Leave blank to use the 30-day default.')

    const threadsToggle = wrapper.find('[data-testid="retention-store-threads"]')
    expect((threadsToggle.element as HTMLInputElement).checked).toBe(false)
    const diffsToggle = wrapper.find('[data-testid="retention-store-diffs"]')
    expect((diffsToggle.element as HTMLInputElement).checked).toBe(false)
  })

  it('captures retention edits onto the bound model', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '' as string | number,
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    await wrapper.find('[data-testid="retention-store-threads"]').setValue(true)
    await wrapper.find('[data-testid="retention-store-diffs"]').setValue(true)
    await wrapper.find('[data-testid="retention-days"]').setValue('90')

    expect(form.storeThreads).toBe(true)
    expect(form.storeDiffs).toBe(true)
    expect(String(form.retentionDays)).toBe('90')
  })

  it('reflects an existing connection retention configuration in edit mode', () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: true,
      storeDiffs: true,
      retentionDays: '120' as string | number,
      displayName: 'GitHub Cloud',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'edit',
        form,
        submitLabel: 'Save Changes',
        busyLabel: 'Saving…',
      },
    })

    expect((wrapper.find('[data-testid="retention-store-threads"]').element as HTMLInputElement).checked).toBe(true)
    expect((wrapper.find('[data-testid="retention-store-diffs"]').element as HTMLInputElement).checked).toBe(true)
    expect((wrapper.find('[data-testid="retention-days"]').element as HTMLInputElement).value).toBe('120')
  })

  it('rejects zero or negative retention days and accepts a blank value', async () => {
    const form = reactive({
      providerFamily: 'github' as const,
      hostBaseUrl: 'https://github.com',
      authenticationKind: 'personalAccessToken' as const,
      userName: '',
      oAuthTenantId: '',
      oAuthClientId: '',
      gitHubAppId: '',
      gitHubAppInstallationId: '',
      storeThreads: false,
      storeDiffs: false,
      retentionDays: '0' as string | number,
      displayName: '',
      secret: '',
      isActive: true,
    })

    const wrapper = mount(ProviderConnectionForm, {
      props: {
        mode: 'create',
        form,
        submitLabel: 'Save Connection',
        busyLabel: 'Saving…',
      },
    })

    expect(wrapper.find('[data-testid="retention-days-error"]').exists()).toBe(true)

    await wrapper.find('[data-testid="retention-days"]').setValue('-5')
    expect(wrapper.find('[data-testid="retention-days-error"]').exists()).toBe(true)

    await wrapper.find('[data-testid="retention-days"]').setValue('')
    expect(wrapper.find('[data-testid="retention-days-error"]').exists()).toBe(false)

    await wrapper.find('[data-testid="retention-days"]').setValue('30')
    expect(wrapper.find('[data-testid="retention-days-error"]').exists()).toBe(false)
  })
})
