// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ChatSetupDialog from '@/features/chat/components/ChatSetupDialog.vue'
import type * as ChatService from '@/services/chatService'
import type { ChatAgent, ChatDefinitions } from '@/services/chatService'

const service = vi.hoisted(() => ({ getChatDefinitionText: vi.fn() }))
vi.mock('@/services/chatService', async importOriginal => ({ ...await importOriginal<typeof ChatService>(), ...service }))

const DEFINITIONS: ChatDefinitions = {
  instructions: [
    { id: 'i1', owner: 'tenant', name: 'Tone', repositories: [] },
    { id: 'i2', owner: 'client', name: 'Migrations', repositories: ['acme/shop'] },
  ],
  skills: [
    { id: 's1', owner: 'client', name: 'Release notes', description: 'Writes release notes.' },
    { id: 's2', owner: 'builtIn', name: 'Prepare a review', description: 'Summarizes a pull request.' },
  ],
  agents: [{ id: 'a1', owner: 'client', name: 'Release manager', description: 'Plans releases.', modelId: null, skillIds: ['s1'] }],
}

describe('ChatSetupDialog', () => {
  let wrapper: VueWrapper

  function open(agent: ChatAgent | null = null, skill: ChatDefinitions['skills'][number] | null = null) {
    wrapper = mount(ChatSetupDialog, { props: { clientId: 'c1', definitions: DEFINITIONS, agent, skill }, global: { stubs: { teleport: true } } })
    return {
      names: (part: string) => wrapper.findAll(`[data-testid="chat-setup-${part}"] [data-testid="chat-setup-entry"]`).map(entry => entry.attributes('data-name')),
      read: (name: string) => wrapper.get(`[data-name="${name}"] [data-testid="chat-setup-read"]`).trigger('click'),
    }
  }

  beforeEach(() => {
    service.getChatDefinitionText.mockReset()
  })
  afterEach(() => wrapper.unmount())

  it('lists the instructions and every skill for the agent General', () => {
    const { names } = open()
    expect(names('agent')).toEqual([])
    expect(names('instructions')).toEqual(['Tone', 'Migrations'])
    expect(names('skills')).toEqual(['Release notes', 'Prepare a review'])
    expect(wrapper.get('[data-name="Migrations"]').text()).toContain('acme/shop')
  })

  it('lists the selected agent with its skills', () => {
    const { names } = open(DEFINITIONS.agents[0], DEFINITIONS.skills[0])
    expect(names('agent')).toEqual(['Release manager'])
    expect(names('skills')).toEqual(['Release notes'])
    expect(wrapper.get('[data-name="Release notes"]').find('[data-testid="chat-setup-selected"]').exists()).toBe(true)
  })

  it('shows the text and the files, and reads them again after the entry was closed', async () => {
    service.getChatDefinitionText.mockResolvedValue({ text: 'Write one line.', files: [{ path: 'template.md', text: '# Notes' }] })
    const { read } = open()
    await read('Release notes')
    await flushPromises()
    expect(service.getChatDefinitionText).toHaveBeenCalledExactlyOnceWith('c1', 's1')
    expect(wrapper.get('[data-testid="chat-setup-text"]').text()).toBe('Write one line.')
    expect(wrapper.get('[data-testid="chat-setup-file"]').text()).toBe('# Notes')

    await read('Release notes')
    expect(wrapper.find('[data-testid="chat-setup-text"]').exists()).toBe(false)
    await read('Release notes')
    await flushPromises()
    expect(service.getChatDefinitionText).toHaveBeenCalledTimes(2)
  })

  it('ignores the failure of a read that the user closed before', async () => {
    let fail = (_: Error): void => undefined
    service.getChatDefinitionText
      .mockReturnValueOnce(new Promise((_, reject) => { fail = reject }))
      .mockResolvedValueOnce({ text: 'Answer briefly.', files: [] })
    const { read } = open()
    await read('Tone')
    await read('Tone')
    await read('Tone')
    fail(new Error('The connection was lost.'))
    await flushPromises()
    expect(wrapper.get('[data-testid="chat-setup-text"]').text()).toBe('Answer briefly.')
    expect(wrapper.find('[role="alert"]').exists()).toBe(false)
  })

  it('shows why a text cannot be read', async () => {
    service.getChatDefinitionText.mockRejectedValue(new Error('No such definition applies in this client.'))
    const { read } = open()
    await read('Tone')
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toBe('No such definition applies in this client.')
  })
})
