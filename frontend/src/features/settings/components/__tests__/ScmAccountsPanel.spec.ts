// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ScmAccountsPanel from '../ScmAccountsPanel.vue'
import type { PersonalScmCredential, PersonalScmCredentialOptions } from '@/services/personalScmCredentialsService'

const service = vi.hoisted(() => ({
  getPersonalScmCredentialOptions: vi.fn(),
  listPersonalScmCredentials: vi.fn(),
  verifyPersonalScmCredential: vi.fn(),
  deletePersonalScmCredential: vi.fn(),
  checkPersonalScmToken: vi.fn(),
  createPersonalScmCredential: vi.fn(),
  updatePersonalScmCredential: vi.fn(),
  listPersonalScmCredentialRepositories: vi.fn(),
}))
vi.mock('@/services/personalScmCredentialsService', () => service)

const options: PersonalScmCredentialOptions = {
  personalTokensPermitted: true,
  targets: [{
    provider: 'forgejo',
    hostBaseUrl: 'https://git.example.com',
    scopes: [{ scopePath: 'https://git.example.com/acme', displayName: 'acme' }],
  }],
}

const credential: PersonalScmCredential = {
  id: 'c1',
  provider: 'forgejo',
  hostBaseUrl: 'https://git.example.com',
  scopePath: 'https://git.example.com/acme',
  displayName: 'Forgejo acme',
  accountLogin: 'alice',
  repositorySelection: 'selected',
  repositories: [{ externalRepositoryId: '101', projectPath: 'acme/shop', displayName: 'shop' }],
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
  lastVerifiedAt: '2026-12-02T00:00:00Z',
  lastVerificationError: null,
}

beforeEach(() => {
  Object.values(service).forEach((mock) => mock.mockReset())
  service.getPersonalScmCredentialOptions.mockResolvedValue(options)
  service.listPersonalScmCredentials.mockResolvedValue([credential])
})

describe('source control accounts', () => {
  it('lists each token with its host, organization, account and repositories, and never shows a token value', async () => {
    // A response that carried a token value by mistake must not bring it onto the page.
    service.listPersonalScmCredentials.mockResolvedValue([{ ...credential, token: 'ghp_leaked_token_value' }])
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    const row = wrapper.get('[data-testid="scm-accounts-list"] li')
    expect(row.text()).toContain('Forgejo acme')
    expect(row.text()).toContain('Forgejo · https://git.example.com · acme')
    expect(row.text()).toContain('Account alice · acme/shop')
    expect(wrapper.find('[data-testid="scm-accounts-add"]').exists()).toBe(true)
    expect(wrapper.html()).not.toContain('ghp_leaked_token_value')
  })

  it('keeps the stored tokens and their Delete button when only the hosts fail to load', async () => {
    service.getPersonalScmCredentialOptions.mockRejectedValue(new Error('Could not load the hosts of your clients.'))
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    const row = wrapper.get('[data-testid="scm-accounts-list"] li')
    expect(row.text()).toContain('Forgejo acme')
    expect(row.findAll('button').map((button) => button.text())).toContain('Delete')
    expect(wrapper.get('[role="alert"]').text()).toBe('Could not load the hosts of your clients.')
    expect(wrapper.find('[data-testid="scm-accounts-retry"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="scm-accounts-add"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="scm-accounts-not-permitted"]').exists()).toBe(false)
  })

  it('explains why no token can be added when the clients permit none', async () => {
    service.getPersonalScmCredentialOptions.mockResolvedValue({ personalTokensPermitted: false, targets: [] })
    service.listPersonalScmCredentials.mockResolvedValue([])
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    expect(wrapper.find('[data-testid="scm-accounts-add"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="scm-accounts-not-permitted"]').text()).toContain('cannot store personal tokens')
  })

  it('shows the error of a failed verification on the token', async () => {
    service.verifyPersonalScmCredential.mockResolvedValue({
      ...credential,
      lastVerificationError: 'The token could not be used for acme on https://git.example.com: unauthorized.',
    })
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    await wrapper.findAll('[data-testid="scm-accounts-list"] li button').find((button) => button.text() === 'Verify')!.trigger('click')
    await flushPromises()

    expect(service.verifyPersonalScmCredential).toHaveBeenCalledWith('c1')
    expect(wrapper.get('[data-testid="scm-account-error"]').text()).toContain('unauthorized')
  })

  it('deletes a token only after confirmation', async () => {
    service.deletePersonalScmCredential.mockResolvedValue(undefined)
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    await wrapper.findAll('[data-testid="scm-accounts-list"] li button').find((button) => button.text() === 'Delete')!.trigger('click')
    expect(service.deletePersonalScmCredential).not.toHaveBeenCalled()
    await wrapper.get('.confirm-dialog .btn-danger').trigger('click')
    await flushPromises()

    expect(service.deletePersonalScmCredential).toHaveBeenCalledWith('c1')
    expect(wrapper.find('[data-testid="scm-accounts-list"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="scm-accounts-empty"]').exists()).toBe(true)
  })

  it('keeps a token whose deletion failed', async () => {
    service.deletePersonalScmCredential.mockRejectedValue(new Error('The token could not be deleted.'))
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    await wrapper.findAll('[data-testid="scm-accounts-list"] li button').find((button) => button.text() === 'Delete')!.trigger('click')
    await wrapper.get('.confirm-dialog .btn-danger').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="scm-accounts-list"] li').text()).toContain('Forgejo acme')
    expect(wrapper.get('[role="alert"]').text()).toBe('The token could not be deleted.')
  })

  it('keeps the retry of a failed load when a verification of a listed token succeeds', async () => {
    service.getPersonalScmCredentialOptions.mockRejectedValue(new Error('Could not load the hosts of your clients.'))
    service.verifyPersonalScmCredential.mockResolvedValue(credential)
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()

    await wrapper.findAll('[data-testid="scm-accounts-list"] li button').find((button) => button.text() === 'Verify')!.trigger('click')
    await flushPromises()

    expect(service.verifyPersonalScmCredential).toHaveBeenCalledWith('c1')
    expect(wrapper.get('[data-testid="scm-accounts-load-error"]').text()).toBe('Could not load the hosts of your clients.')
    expect(wrapper.find('[data-testid="scm-accounts-retry"]').exists()).toBe(true)
  })

  it('keeps the buttons of a token disabled while its verification runs, also when another token is verified', async () => {
    const second: PersonalScmCredential = { ...credential, id: 'c2', displayName: 'Forgejo platform' }
    service.listPersonalScmCredentials.mockResolvedValue([credential, second])
    const answers = new Map<string, (verified: PersonalScmCredential) => void>()
    service.verifyPersonalScmCredential.mockImplementation((id: string) =>
      new Promise((resolve) => { answers.set(id, resolve) }))
    const wrapper = mount(ScmAccountsPanel)
    await flushPromises()
    const buttons = (index: number) => wrapper.findAll('[data-testid="scm-accounts-list"] li')[index]!.findAll('button')

    await buttons(0).find((button) => button.text() === 'Verify')!.trigger('click')
    await buttons(1).find((button) => button.text() === 'Verify')!.trigger('click')
    answers.get('c2')!(second)
    await flushPromises()

    expect(buttons(0).map((button) => button.attributes('disabled'))).toEqual(['', '', ''])
    expect(buttons(1).map((button) => button.attributes('disabled'))).toEqual([undefined, undefined, undefined])

    answers.get('c1')!(credential)
    await flushPromises()

    expect(buttons(0).map((button) => button.attributes('disabled'))).toEqual([undefined, undefined, undefined])
  })
})
