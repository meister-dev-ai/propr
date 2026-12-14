// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import type { ClientScmScopeDto } from '@/services/providerConnectionsService'

const getSelection = vi.fn()
const listProjects = vi.fn()
const listOptions = vi.fn()
const saveRepositories = vi.fn()
const removeRepository = vi.fn()

vi.mock('@/services/pullRequestListService', () => ({
  getPullRequestListSelection: (...args: unknown[]) => getSelection(...args),
  listPullRequestListProjects: (...args: unknown[]) => listProjects(...args),
  listPullRequestListOptions: (...args: unknown[]) => listOptions(...args),
  savePullRequestListRepositories: (...args: unknown[]) => saveRepositories(...args),
  removePullRequestListRepository: (...args: unknown[]) => removeRepository(...args),
}))

import PullRequestListRepositoryPicker from '@/components/PullRequestListRepositoryPicker.vue'

function scope(overrides: Partial<ClientScmScopeDto> = {}): ClientScmScopeDto {
  return {
    id: 'scope-1',
    clientId: 'client-1',
    connectionId: 'connection-1',
    scopeType: 'organization',
    externalScopeId: 'acme',
    scopePath: 'https://dev.azure.com/acme',
    displayName: 'Acme',
    verificationStatus: 'verified',
    isEnabled: true,
    lastVerifiedAt: null,
    lastVerificationError: null,
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-01T10:00:00Z',
    ...overrides,
  } as ClientScmScopeDto
}

function mountPicker(scopes: ClientScmScopeDto[] = [scope()]) {
  return mount(PullRequestListRepositoryPicker, { props: { clientId: 'client-1', connectionId: 'connection-1', scopes } })
}

describe('PullRequestListRepositoryPicker', () => {
  beforeEach(() => {
    for (const mock of [getSelection, listProjects, listOptions, saveRepositories, removeRepository]) mock.mockReset()
  })

  it('tells that the pull request list shows nothing from the connection while no repository is selected', async () => {
    getSelection.mockResolvedValue({ projectLabel: 'Project', repositories: [] })
    const wrapper = mountPicker()
    await flushPromises()

    expect(wrapper.text()).toContain('Only the repositories selected here appear in the pull request list.')
    expect(wrapper.get('[data-testid="pr-list-empty"]').text()).toContain('No repository is selected.')
    expect(listOptions).not.toHaveBeenCalled()
  })

  it('lists the repositories of a project, keeps the stored selection checked and saves the checked repositories', async () => {
    getSelection.mockResolvedValue({
      projectLabel: 'Project',
      repositories: [{ id: 'sel-1', scopeId: 'scope-1', projectKey: 'p1', repositoryId: 'r1', displayPath: 'Shop/web' }],
    })
    listProjects.mockResolvedValue([{ scopeId: 'scope-1', projectId: 'p1', projectName: 'Shop' }])
    listOptions.mockResolvedValue([
      { repositoryId: 'r1', displayPath: 'Shop/web', name: 'web', isSelected: true },
      { repositoryId: 'r2', displayPath: 'Shop/api', name: 'api', isSelected: false },
    ])
    saveRepositories.mockResolvedValue([
      { id: 'sel-1', scopeId: 'scope-1', projectKey: 'p1', repositoryId: 'r1', displayPath: 'Shop/web' },
      { id: 'sel-2', scopeId: 'scope-1', projectKey: 'p1', repositoryId: 'r2', displayPath: 'Shop/api' },
    ])
    const wrapper = mountPicker()
    await flushPromises()

    await wrapper.get('[data-testid="pr-list-scope"]').setValue('scope-1')
    await flushPromises()
    expect(listProjects).toHaveBeenCalledWith('client-1', 'connection-1', 'scope-1')
    expect(listOptions).not.toHaveBeenCalled()

    await wrapper.get('[data-testid="pr-list-project"]').setValue('p1')
    await flushPromises()
    expect(listOptions).toHaveBeenCalledWith('client-1', 'connection-1', 'scope-1', 'p1')
    const boxes = wrapper.findAll('[data-testid="pr-list-options"] input[type="checkbox"]')
    expect(boxes.map((box) => (box.element as HTMLInputElement).checked)).toEqual([true, false])

    await boxes[1]!.setValue(true)
    await wrapper.get('[data-testid="pr-list-save"]').trigger('click')
    await flushPromises()

    expect(saveRepositories).toHaveBeenCalledWith('client-1', 'connection-1', 'scope-1', 'p1', ['r1', 'r2'])
    expect(wrapper.findAll('[data-testid="pr-list-selected"]').map((row) => row.find('strong').text())).toEqual(['Shop/web', 'Shop/api'])
  })

  it('lists the repositories of a scope without projects as soon as the scope is chosen', async () => {
    getSelection.mockResolvedValue({ projectLabel: null, repositories: [] })
    listOptions.mockResolvedValue([{ repositoryId: '7', displayPath: 'acme/shop', name: 'shop', isSelected: false }])
    const wrapper = mountPicker([scope({ scopePath: 'acme' })])
    await flushPromises()

    await wrapper.get('[data-testid="pr-list-scope"]').setValue('scope-1')
    await flushPromises()

    expect(wrapper.find('[data-testid="pr-list-project"]').exists()).toBe(false)
    expect(listOptions).toHaveBeenCalledWith('client-1', 'connection-1', 'scope-1', undefined)
    expect(wrapper.get('[data-testid="pr-list-options"]').text()).toContain('acme/shop')
  })

  it('removes a selected repository', async () => {
    getSelection.mockResolvedValue({
      projectLabel: null,
      repositories: [{ id: 'sel-1', scopeId: 'scope-1', projectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' }],
    })
    removeRepository.mockResolvedValue(undefined)
    const wrapper = mountPicker()
    await flushPromises()

    await wrapper.get('[data-testid="pr-list-selected"] button').trigger('click')
    await flushPromises()

    expect(removeRepository).toHaveBeenCalledWith('client-1', 'connection-1', 'sel-1')
    expect(wrapper.find('[data-testid="pr-list-empty"]').exists()).toBe(true)
  })

  it('unchecks a removed repository of the scope that is open for changes', async () => {
    getSelection.mockResolvedValue({
      projectLabel: null,
      repositories: [{ id: 'sel-1', scopeId: 'scope-1', projectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' }],
    })
    listOptions.mockResolvedValue([{ repositoryId: '7', displayPath: 'acme/shop', name: 'shop', isSelected: true }])
    removeRepository.mockResolvedValue(undefined)
    const wrapper = mountPicker([scope({ scopePath: 'acme' })])
    await flushPromises()
    await wrapper.get('[data-testid="pr-list-scope"]').setValue('scope-1')
    await flushPromises()
    const box = () => wrapper.get('[data-testid="pr-list-options"] input[type="checkbox"]').element as HTMLInputElement
    expect(box().checked).toBe(true)

    await wrapper.get('[data-testid="pr-list-selected"] button').trigger('click')
    await flushPromises()

    expect(box().checked).toBe(false)
  })

  it('shows the message of a failed read of the selection, the projects, the repositories, a save and a removal', async () => {
    getSelection.mockRejectedValueOnce(new Error('The selected repositories could not be loaded.'))
    const failed = mountPicker()
    await flushPromises()
    expect(failed.text()).toContain('The selected repositories could not be loaded.')

    getSelection.mockResolvedValue({
      projectLabel: 'Project',
      repositories: [{ id: 'sel-1', scopeId: 'scope-1', projectKey: 'p1', repositoryId: 'r1', displayPath: 'Shop/web' }],
    })
    listProjects.mockRejectedValueOnce(new Error('Azure DevOps refused the projects.'))
    const wrapper = mountPicker()
    await flushPromises()
    await wrapper.get('[data-testid="pr-list-scope"]').setValue('scope-1')
    await flushPromises()
    expect(wrapper.text()).toContain('Azure DevOps refused the projects.')

    listProjects.mockResolvedValue([{ scopeId: 'scope-1', projectId: 'p1', projectName: 'Shop' }])
    await wrapper.get('[data-testid="pr-list-scope"]').setValue('scope-1')
    await wrapper.get('[data-testid="pr-list-scope"]').trigger('change')
    await flushPromises()
    listOptions.mockRejectedValueOnce(new Error('The repositories could not be loaded.'))
    await wrapper.get('[data-testid="pr-list-project"]').setValue('p1')
    await flushPromises()
    expect(wrapper.text()).toContain('The repositories could not be loaded.')

    listOptions.mockResolvedValue([{ repositoryId: 'r1', displayPath: 'Shop/web', name: 'web', isSelected: true }])
    await wrapper.get('[data-testid="pr-list-project"]').trigger('change')
    await flushPromises()
    saveRepositories.mockRejectedValueOnce(new Error('A selected repository is not among the repositories of the scope.'))
    await wrapper.get('[data-testid="pr-list-save"]').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('A selected repository is not among the repositories of the scope.')

    removeRepository.mockRejectedValueOnce('refused')
    await wrapper.get('[data-testid="pr-list-selected"] button').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('The repository could not be removed.')
  })

  it('asks for an enabled scope when the connection has none', async () => {
    getSelection.mockResolvedValue({ projectLabel: null, repositories: [] })
    const wrapper = mountPicker([scope({ isEnabled: false })])
    await flushPromises()

    expect(wrapper.get('[data-testid="pr-list-no-scopes"]').text()).toContain('Add or enable a scope on the Scopes page first.')
  })
})
