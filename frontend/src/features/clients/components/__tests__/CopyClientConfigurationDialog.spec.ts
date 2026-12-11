import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const { listSources, listConnections, copyConfiguration } = vi.hoisted(() => ({
  listSources: vi.fn(),
  listConnections: vi.fn(),
  copyConfiguration: vi.fn(),
}))

vi.mock('@/services/clientConfigurationCopyService', () => ({
  listConfigurationSources: listSources,
  listConfigurationSourceConnections: listConnections,
  copyClientConfiguration: copyConfiguration,
}))

async function openDialog() {
  const { default: CopyClientConfigurationDialog } = await import('../CopyClientConfigurationDialog.vue')
  return mount(CopyClientConfigurationDialog, {
    props: { isOpen: true, clientId: 'target', clientName: 'Destination', budgetAvailable: true, proCursorAvailable: true, codeInsightsAvailable: true, chatAvailable: true },
    global: {
      stubs: {
        Teleport: true,
        VAutocomplete: {
          name: 'VAutocomplete',
          props: ['items', 'modelValue', 'label'],
          emits: ['update:modelValue'],
          template: `<button type="button" :aria-label="label" @click="$emit('update:modelValue', items.slice(0, 1).map(item => item.id))">Select first</button>`,
        },
      },
    },
  })
}

describe('CopyClientConfigurationDialog', () => {
  beforeEach(() => {
    vi.resetAllMocks()
    listSources.mockResolvedValue([{ id: 'source', displayName: 'Source' }])
    listConnections.mockResolvedValue({
      scmConnections: [{ id: 'scm-a', displayName: 'Git', provider: 'GitHub' }, { id: 'scm-b', displayName: 'Other Git' }],
      aiConnections: [{ id: 'ai-a', displayName: 'Chat', provider: 'OpenAI' }, { id: 'ai-b', displayName: 'Other AI' }],
    })
    copyConfiguration.mockResolvedValue(undefined)
  })

  it('requires confirmation and sends only the selected source connection IDs and categories', async () => {
    const wrapper = await openDialog()
    await flushPromises()
    await wrapper.get('select').setValue('source')
    await flushPromises()
    await wrapper.get('input[value="clientSettings"]').setValue(true)
    await wrapper.get('input[value="scmConnections"]').setValue(true)
    await wrapper.get('input[value="aiConnections"]').setValue(true)
    await wrapper.get('input[value="aiDefinitions"]').setValue(true)
    await wrapper.get('[aria-label="Select SCM connections"]').trigger('click')
    await wrapper.get('[aria-label="Select AI connections"]').trigger('click')

    await wrapper.get('form').trigger('submit')
    expect(wrapper.text()).toContain('Are you sure')
    expect(wrapper.text()).toContain('Source')
    expect(wrapper.text()).toContain('Destination')
    expect(wrapper.text()).toContain('ProPR refuses the copy if the destination already has one of the same kind and name.')
    expect(copyConfiguration).not.toHaveBeenCalled()

    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(copyConfiguration).toHaveBeenCalledWith('target', {
      sourceClientId: 'source',
      clientSettings: true,
      budgetSettings: false,
      proCursorSettings: false,
      codeInsightsSettings: false,
      aiDefinitions: true,
      scmConnections: true,
      aiConnections: true,
      scmConnectionIds: ['scm-a'],
      aiConnectionIds: ['ai-a'],
    })
    expect(wrapper.emitted('copied')).toHaveLength(1)
    wrapper.unmount()
  })

  it('uses the latest source list when an earlier request finishes after reopening', async () => {
    let finishEarlier!: (clients: { id: string; displayName: string }[]) => void
    listSources.mockReturnValueOnce(new Promise(resolve => { finishEarlier = resolve }))
      .mockResolvedValueOnce([{ id: 'new', displayName: 'Current source' }])
    const wrapper = await openDialog()
    await wrapper.setProps({ isOpen: false })
    await wrapper.setProps({ isOpen: true })
    await flushPromises()
    finishEarlier([{ id: 'old', displayName: 'Obsolete source' }])
    await flushPromises()

    expect(wrapper.get('select').text()).toContain('Current source')
    expect(wrapper.get('select').text()).not.toContain('Obsolete source')
    wrapper.unmount()
  })

  it('clears selected connections when the source changes', async () => {
    listSources.mockResolvedValue([{ id: 'source', displayName: 'Source' }, { id: 'other', displayName: 'Other' }])
    const wrapper = await openDialog()
    await flushPromises()
    await wrapper.get('select').setValue('source')
    await flushPromises()
    await wrapper.get('input[value="scmConnections"]').setValue(true)
    await wrapper.get('[aria-label="Select SCM connections"]').trigger('click')
    listConnections.mockResolvedValueOnce({
      scmConnections: [{ id: 'other-scm', displayName: 'Other SCM' }],
      aiConnections: [],
    })
    await wrapper.get('select').setValue('other')
    await flushPromises()

    expect((wrapper.get('input[value="scmConnections"]').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.getComponent({ name: 'VAutocomplete' }).props('modelValue')).toEqual([])
    expect(wrapper.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    expect(copyConfiguration).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})
