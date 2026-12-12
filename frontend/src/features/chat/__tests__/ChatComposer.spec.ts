// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import ChatComposer from '@/features/chat/components/ChatComposer.vue'

const MODELS = [
  { id: 'm1', name: 'GPT', connectionName: 'Azure' },
  { id: 'm2', name: 'GPT', connectionName: 'OpenAI' },
  { id: 'm3', name: 'Opus', connectionName: 'Claude' },
]

function composer(overrides: Record<string, unknown> = {}) {
  const send = vi.fn().mockResolvedValue(true)
  const wrapper = mount(ChatComposer, {
    props: { models: MODELS, modelId: 'm1', agents: [], agent: null, skills: [], skill: null, maxCharacters: 10, ready: true, active: false, sending: false, stopping: false, error: '', placeholder: '', send,
      text: '', 'onUpdate:text': (text: string) => wrapper.setProps({ text }), ...overrides } as never,
  })
  return { wrapper, send, input: wrapper.get<HTMLTextAreaElement>('[data-testid="chat-input"]') }
}

describe('ChatComposer', () => {
  it('sends with Ctrl+Enter and leaves the text to the panel', async () => {
    const { send, input } = composer()
    await input.setValue('Hello')
    await input.trigger('keydown', { key: 'Enter', ctrlKey: true })
    await flushPromises()
    expect(send).toHaveBeenCalledExactlyOnceWith('Hello')
    expect(input.element.value).toBe('Hello')
  })

  it.each([['   ', false], ['12345678901', true]])('does not send the text "%s"', async (text, tooLong) => {
    const { wrapper, send, input } = composer()
    await input.setValue(text)
    await wrapper.get('form').trigger('submit')
    expect(send).not.toHaveBeenCalled()
    expect(wrapper.get('[data-testid="chat-send"]').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="chat-too-long"]').exists()).toBe(tooLong)
  })

  it('keeps the text until the conversation is read', async () => {
    const { wrapper, send, input } = composer({ ready: false })
    await input.setValue('Hello')
    await wrapper.get('form').trigger('submit')
    expect(send).not.toHaveBeenCalled()
    expect(wrapper.get('[data-testid="chat-send"]').attributes('disabled')).toBeDefined()
    await wrapper.setProps({ ready: true })
    await wrapper.get('form').trigger('submit')
    expect(send).toHaveBeenCalledExactlyOnceWith('Hello')
  })

  it('offers Stop in place of Send while an answer runs', async () => {
    const { wrapper, send, input } = composer({ active: true })
    expect(wrapper.find('[data-testid="chat-send"]').exists()).toBe(false)
    await input.setValue('Next')
    await wrapper.get('form').trigger('submit')
    expect(send).not.toHaveBeenCalled()
    await wrapper.get('[data-testid="chat-stop"]').trigger('click')
    expect(wrapper.emitted('stop')).toHaveLength(1)
  })

  it('offers the agents next to the agent General, and names the owner of agents that share a name', async () => {
    const agents = [
      { id: 'a1', owner: 'tenant', name: 'Release manager', description: '' },
      { id: 'a2', owner: 'client', name: 'release manager', description: '' },
    ]
    const { wrapper } = composer({ agents })
    const select = wrapper.get('[data-testid="chat-agent"]')
    expect(select.findAll('option').map(option => option.text())).toEqual(['General', 'Release manager (tenant)', 'release manager (client)'])
    await select.setValue('a2')
    await select.setValue('')
    expect(wrapper.emitted('update:agentId')).toEqual([['a2'], [null]])
    expect(composer().wrapper.find('[data-testid="chat-agent"]').exists()).toBe(false)
  })

  it('selects a skill from the list and removes it again', async () => {
    const skill = { id: 's1', owner: 'client', name: 'Release notes', description: 'Writes release notes.' }
    const { wrapper } = composer({ skills: [skill] })
    await wrapper.get('[data-testid="chat-skills-toggle"]').trigger('click')
    await wrapper.get('[data-testid="chat-skill-option"]').trigger('click')
    expect(wrapper.find('[data-testid="chat-skills"]').exists()).toBe(false)
    await wrapper.setProps({ skill } as never)
    expect(wrapper.get('[data-testid="chat-skill"]').text()).toBe('Release notes')
    await wrapper.get('[data-testid="chat-skill-remove"]').trigger('click')
    expect(wrapper.emitted('update:skillId')).toEqual([['s1'], [null]])
  })

  it('names the owner of a selected skill that shares its name', () => {
    const skill = { id: 's1', owner: 'client', name: 'Release notes', description: '' }
    const { wrapper } = composer({ skill, skills: [skill, { ...skill, id: 's2', owner: 'tenant' }] })
    expect(wrapper.get('[data-testid="chat-skill"]').text()).toBe('Release notes (client)')
  })

  it('closes the list of the skills when the focus leaves it', async () => {
    const { wrapper } = composer({ skills: [{ id: 's1', owner: 'client', name: 'Release notes', description: '' }] })
    await wrapper.get('[data-testid="chat-skills-toggle"]').trigger('click')
    const option = wrapper.get('[data-testid="chat-skill-option"]')
    await option.trigger('focusout', { relatedTarget: wrapper.get('[data-testid="chat-skills-toggle"]').element })
    expect(wrapper.find('[data-testid="chat-skills"]').exists()).toBe(true)
    await option.trigger('focusout', { relatedTarget: wrapper.get('[data-testid="chat-send"]').element })
    expect(wrapper.find('[data-testid="chat-skills"]').exists()).toBe(false)
  })

  it('names the connection of models that share a name', () => {
    expect(composer().wrapper.findAll('option').map(option => option.text())).toEqual(['GPT (Azure)', 'GPT (OpenAI)', 'Opus'])
  })
})
