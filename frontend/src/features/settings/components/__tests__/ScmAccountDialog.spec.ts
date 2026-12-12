// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import ScmAccountDialog from '../ScmAccountDialog.vue'
import type { PersonalScmCredential, PersonalScmTarget } from '@/services/personalScmCredentialsService'

const service = vi.hoisted(() => ({
  checkPersonalScmToken: vi.fn(),
  createPersonalScmCredential: vi.fn(),
  updatePersonalScmCredential: vi.fn(),
  listPersonalScmCredentialRepositories: vi.fn(),
}))
vi.mock('@/services/personalScmCredentialsService', () => service)

const targets: PersonalScmTarget[] = [
  {
    provider: 'forgejo',
    hostBaseUrl: 'https://git.example.com',
    scopes: [
      { scopePath: 'https://git.example.com/acme', displayName: 'acme' },
      { scopePath: 'https://git.example.com/platform', displayName: 'platform' },
    ],
  },
  {
    provider: 'gitLab',
    hostBaseUrl: 'https://gitlab.example.com',
    scopes: [{ scopePath: 'https://gitlab.example.com/group', displayName: 'group' }],
  },
]

const repositories = [
  { externalRepositoryId: '101', projectPath: 'acme/shop', displayName: 'shop' },
  { externalRepositoryId: '102', projectPath: 'acme/billing', displayName: 'billing' },
]

const stored: PersonalScmCredential = {
  id: 'c1',
  provider: 'forgejo',
  hostBaseUrl: 'https://git.example.com',
  scopePath: 'https://git.example.com/acme',
  displayName: 'Forgejo acme',
  accountLogin: 'alice',
  repositorySelection: 'selected',
  repositories: [repositories[0]!],
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
  lastVerifiedAt: null,
  lastVerificationError: null,
}

async function open(credential: PersonalScmCredential | null) {
  const wrapper = mount(ScmAccountDialog, { props: { isOpen: false, targets, credential } })
  await wrapper.setProps({ isOpen: true })
  return wrapper
}

beforeEach(() => Object.values(service).forEach((mock) => mock.mockReset()))

describe('source control token dialog', () => {
  it('checks a new token, lists the repositories it reaches and stores the selected ones', async () => {
    service.checkPersonalScmToken.mockResolvedValue({ accountLogin: 'alice', repositories })
    service.createPersonalScmCredential.mockResolvedValue(stored)
    const wrapper = await open(null)

    await wrapper.get('[data-testid="scm-account-host"]').setValue('forgejo|https://git.example.com')
    await wrapper.get('[data-testid="scm-account-scope"]').setValue('https://git.example.com/acme')
    await wrapper.get('[data-testid="scm-account-label"]').setValue('Forgejo acme')
    await wrapper.get('[data-testid="scm-account-token"]').setValue('alice-token')
    await wrapper.get('[data-testid="scm-account-check"]').trigger('click')
    await flushPromises()

    expect(service.checkPersonalScmToken).toHaveBeenCalledWith({
      provider: 'forgejo',
      hostBaseUrl: 'https://git.example.com',
      scopePath: 'https://git.example.com/acme',
      token: 'alice-token',
    })
    expect(wrapper.get('[data-testid="scm-account-login"]').text()).toContain('alice')

    await wrapper.get('[data-testid="scm-account-selected"]').setValue(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="scm-account-save"]').element.disabled).toBe(true)
    await wrapper.get('[data-testid="scm-account-repositories"] input[value="102"]').setValue(true)
    await wrapper.get('[data-testid="scm-account-save"]').trigger('click')
    await flushPromises()

    expect(service.createPersonalScmCredential).toHaveBeenCalledWith({
      provider: 'forgejo',
      hostBaseUrl: 'https://git.example.com',
      scopePath: 'https://git.example.com/acme',
      displayName: 'Forgejo acme',
      token: 'alice-token',
      repositorySelection: 'selected',
      repositoryIds: ['102'],
    })
    expect(wrapper.emitted('saved')?.[0]).toEqual([stored])
    expect(wrapper.emitted('update:isOpen')?.at(-1)).toEqual([false])
  })

  it('drops the checked account, repositories and selection when the organization changes', async () => {
    service.checkPersonalScmToken.mockResolvedValue({ accountLogin: 'alice', repositories })
    const wrapper = await open(null)

    await wrapper.get('[data-testid="scm-account-host"]').setValue('forgejo|https://git.example.com')
    await wrapper.get('[data-testid="scm-account-scope"]').setValue('https://git.example.com/acme')
    await wrapper.get('[data-testid="scm-account-label"]').setValue('Forgejo')
    await wrapper.get('[data-testid="scm-account-token"]').setValue('alice-token')
    await wrapper.get('[data-testid="scm-account-check"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="scm-account-selected"]').setValue(true)
    await wrapper.get('[data-testid="scm-account-repositories"] input[value="101"]').setValue(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="scm-account-save"]').element.disabled).toBe(false)

    await wrapper.get('[data-testid="scm-account-scope"]').setValue('https://git.example.com/platform')

    expect(wrapper.find('[data-testid="scm-account-login"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="scm-account-repositories"]').exists()).toBe(false)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="scm-account-save"]').element.disabled).toBe(true)
  })

  it('ignores the answer of a check when the token changed while the check ran', async () => {
    let answer: (value: unknown) => void = () => {}
    service.checkPersonalScmToken.mockReturnValue(new Promise((resolve) => { answer = resolve }))
    const wrapper = await open(null)

    await wrapper.get('[data-testid="scm-account-host"]').setValue('forgejo|https://git.example.com')
    await wrapper.get('[data-testid="scm-account-scope"]').setValue('https://git.example.com/acme')
    await wrapper.get('[data-testid="scm-account-token"]').setValue('first-token')
    await wrapper.get('[data-testid="scm-account-check"]').trigger('click')
    await wrapper.get('[data-testid="scm-account-token"]').setValue('second-token')
    answer({ accountLogin: 'alice', repositories })
    await flushPromises()

    expect(wrapper.find('[data-testid="scm-account-login"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="scm-account-check"]').text()).toBe('Check token')
  })

  it('selects the only organization of a host and offers only that host\'s organizations', async () => {
    const wrapper = await open(null)

    await wrapper.get('[data-testid="scm-account-host"]').setValue('gitLab|https://gitlab.example.com')

    const scope = wrapper.get<HTMLSelectElement>('[data-testid="scm-account-scope"]')
    expect(scope.element.value).toBe('https://gitlab.example.com/group')
    expect(scope.findAll('option').map((option) => option.text())).toEqual(['Select an organization', 'group'])
  })

  it('shows the reason a host refused the token and keeps the dialog open', async () => {
    service.createPersonalScmCredential.mockRejectedValue(new Error('The token could not be used for acme: unauthorized.'))
    const wrapper = await open(null)

    await wrapper.get('[data-testid="scm-account-host"]').setValue('forgejo|https://git.example.com')
    await wrapper.get('[data-testid="scm-account-scope"]').setValue('https://git.example.com/acme')
    await wrapper.get('[data-testid="scm-account-label"]').setValue('Forgejo acme')
    await wrapper.get('[data-testid="scm-account-token"]').setValue('revoked')
    await wrapper.get('[data-testid="scm-account-save"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[role="alert"]').text()).toBe('The token could not be used for acme: unauthorized.')
    expect(wrapper.emitted('update:isOpen')).toBeUndefined()
  })

  it('changes a stored token without sending a token when no replacement is entered', async () => {
    service.listPersonalScmCredentialRepositories.mockResolvedValue({ accountLogin: 'alice', repositories })
    service.updatePersonalScmCredential.mockResolvedValue(stored)
    const wrapper = await open(stored)

    expect(wrapper.get<HTMLSelectElement>('[data-testid="scm-account-host"]').element.disabled).toBe(true)
    await wrapper.get('[data-testid="scm-account-check"]').trigger('click')
    await flushPromises()
    expect(service.listPersonalScmCredentialRepositories).toHaveBeenCalledWith('c1')
    expect(service.checkPersonalScmToken).not.toHaveBeenCalled()

    await wrapper.get('[data-testid="scm-account-repositories"] input[value="102"]').setValue(true)
    await wrapper.get('[data-testid="scm-account-save"]').trigger('click')
    await flushPromises()

    expect(service.updatePersonalScmCredential).toHaveBeenCalledWith('c1', {
      displayName: 'Forgejo acme',
      repositorySelection: 'selected',
      repositoryIds: ['101', '102'],
      token: null,
    })
  })

  it('keeps a dialog opened again while an earlier save ran open with its input', async () => {
    let finishSave: (credential: PersonalScmCredential) => void = () => {}
    service.updatePersonalScmCredential.mockReturnValue(new Promise((resolve) => { finishSave = resolve }))
    const wrapper = await open(stored)
    await wrapper.get('[data-testid="scm-account-save"]').trigger('click')

    await wrapper.setProps({ isOpen: false })
    await wrapper.setProps({ isOpen: true, credential: null })
    await wrapper.get('[data-testid="scm-account-label"]').setValue('New token')
    finishSave(stored)
    await flushPromises()

    expect(wrapper.emitted('saved')).toEqual([[stored]])
    expect(wrapper.emitted('update:isOpen')).toBeUndefined()
    expect(wrapper.get<HTMLInputElement>('[data-testid="scm-account-label"]').element.value).toBe('New token')
  })
})
