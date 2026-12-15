// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import ChatComposer from '@/features/chat/components/ChatComposer.vue'

const MODELS = [
  { id: 'm1', name: 'GPT', connectionName: 'Azure', isDefault: true, contextTokens: 200_000 },
  { id: 'm2', name: 'GPT', connectionName: 'OpenAI', isDefault: false, contextTokens: 400_000 },
  { id: 'm3', name: 'Opus', connectionName: 'Claude', isDefault: false, contextTokens: 0 },
]

const USAGE = { calls: 3, lastCallInputTokens: 35_273, inputTokens: 90_000, outputTokens: 1_182, costUsd: 0.02 }

function composer(overrides: Record<string, unknown> = {}) {
  const send = vi.fn().mockResolvedValue(true)
  const wrapper = mount(ChatComposer, {
    props: { models: MODELS, modelId: 'm1', agents: [], agent: null, skills: [], skill: null, maxCharacters: 10, ready: true, active: false, sending: false, stopping: false, error: '', placeholder: '', send,
      text: '', 'onUpdate:text': (text: string) => wrapper.setProps({ text }), ...overrides } as never,
  })
  return { wrapper, send, input: wrapper.get<HTMLTextAreaElement>('[data-testid="chat-input"]') }
}

describe('ChatComposer', () => {
  it.each([
    ['Enter', {}],
    ['Ctrl+Enter', { ctrlKey: true }],
    ['Cmd+Enter', { metaKey: true }],
  ])('sends with %s and leaves the text to the panel', async (_name, modifiers) => {
    const { send, input } = composer()
    await input.setValue('Hello')
    await input.trigger('keydown', { key: 'Enter', ...modifiers })
    await flushPromises()
    expect(send).toHaveBeenCalledExactlyOnceWith('Hello')
    expect(input.element.value).toBe('Hello')
  })

  it('adds a line with Shift+Enter', async () => {
    const { send, input } = composer()
    await input.setValue('Hello')
    const event = new KeyboardEvent('keydown', { key: 'Enter', shiftKey: true, cancelable: true })
    input.element.dispatchEvent(event)
    expect(event.defaultPrevented).toBe(false)
    expect(send).not.toHaveBeenCalled()
  })

  it.each([
    ['isComposing', { isComposing: true }],
    ['key code 229', { keyCode: 229 }],
  ])('leaves the Enter of an input method composition to the input method (%s)', async (_name, composition) => {
    const { send, input } = composer()
    await input.setValue('こんにちは')
    const event = new KeyboardEvent('keydown', { key: 'Enter', cancelable: true, ...composition })
    input.element.dispatchEvent(event)
    expect(event.defaultPrevented).toBe(false)
    expect(send).not.toHaveBeenCalled()
  })

  it('neither sends nor adds a line with Enter while an answer runs', async () => {
    const { send, input } = composer({ active: true })
    await input.setValue('Next')
    const event = new KeyboardEvent('keydown', { key: 'Enter', cancelable: true })
    input.element.dispatchEvent(event)
    expect(event.defaultPrevented).toBe(true)
    expect(send).not.toHaveBeenCalled()
  })

  it('grows the message with its text', async () => {
    const { input } = composer()
    Object.defineProperty(input.element, 'scrollHeight', { configurable: true, get: () => 96 })
    await input.setValue('one\ntwo\nthree\nfour')
    await flushPromises()
    expect(input.element.style.height).toBe('96px')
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
    const chip = wrapper.get('[data-testid="chat-agent"]')
    expect(chip.text()).toBe('General')
    await chip.trigger('click')
    const options = () => wrapper.findAll('[data-testid="chat-agent-option"]')
    expect(options().map(option => option.find('.chat-choice-option').text())).toEqual(['General', 'Release manager (tenant)', 'release manager (client)'])
    await options()[2]!.trigger('click')
    expect(wrapper.find('[data-testid="chat-agent-list"]').exists()).toBe(false)
    await wrapper.setProps({ agent: agents[1] } as never)
    await chip.trigger('click')
    await options()[0]!.trigger('click')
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

  it('shows the selected model in a chip that opens the list of the models', async () => {
    const { wrapper } = composer()
    const chip = wrapper.get('[data-testid="chat-model"]')
    expect(chip.text()).toBe('GPT (Azure)')
    expect(chip.attributes('aria-label')).toBe('Chat model: GPT (Azure)')
    await chip.trigger('click')
    const options = wrapper.findAll('[data-testid="chat-model-option"]')
    expect(options.map(option => option.find('.chat-choice-option').text())).toEqual(['GPT (Azure)', 'GPT (OpenAI)', 'Opus'])
    expect(options[0]!.attributes('aria-pressed')).toBe('true')
    await options[0]!.trigger('click')
    expect(wrapper.emitted('update:modelId')).toBeUndefined()
    await chip.trigger('click')
    await wrapper.findAll('[data-testid="chat-model-option"]')[2]!.trigger('click')
    expect(wrapper.emitted('update:modelId')).toEqual([['m3']])
  })

  it('moves through the models with the arrow keys and closes the list with Escape', async () => {
    const { wrapper } = composer()
    document.body.appendChild(wrapper.element)
    const chip = wrapper.get('[data-testid="chat-model"]')
    await chip.trigger('keydown', { key: 'ArrowDown' })
    await flushPromises()
    const options = wrapper.findAll<HTMLButtonElement>('[data-testid="chat-model-option"]')
    expect(document.activeElement).toBe(options[0]!.element)
    await options[0]!.trigger('keydown', { key: 'ArrowUp' })
    expect(document.activeElement).toBe(options[2]!.element)
    await options[2]!.trigger('keydown', { key: 'ArrowDown' })
    expect(document.activeElement).toBe(options[0]!.element)
    await options[0]!.trigger('keydown', { key: 'Escape' })
    expect(wrapper.find('[data-testid="chat-model-list"]').exists()).toBe(false)
    expect(document.activeElement).toBe(chip.element)
    await chip.trigger('keydown', { key: 'ArrowUp' })
    await flushPromises()
    expect(document.activeElement).toBe(wrapper.findAll('[data-testid="chat-model-option"]')[2]!.element)
    document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await flushPromises()
    expect(wrapper.find('[data-testid="chat-model-list"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('shows how much of the context window of the selected model the last model call used', async () => {
    const { wrapper } = composer({ usage: USAGE })
    const meter = wrapper.get('[data-testid="chat-context-meter"]')
    expect(meter.find('[aria-hidden="true"]:not(svg)').text()).toBe('18 %')
    expect(meter.classes()).toContain('chat-meter--normal')
    expect(meter.attributes('title')).toBe([
      'Context: the last model call read 35,273 of the 200,000 input tokens that GPT accepts (18 %).',
      'Last answer: 90,000 input tokens and 1,182 output tokens in 3 model calls and cost $0.02.',
    ].join('\n'))
    await wrapper.setProps({ modelId: 'm2' } as never)
    expect(wrapper.get('[data-testid="chat-context-meter"]').attributes('title')).toContain('35,273 of the 400,000 input tokens')
  })

  it('shows no meter before the first answer', () => {
    expect(composer().wrapper.find('[data-testid="chat-context-meter"]').exists()).toBe(false)
  })

  // A model without a known context window has no share, so the meter shows the input tokens without the ring and keeps the
  // usage of the last answer.
  it('keeps the usage of the last answer for a model without a known context window', () => {
    const { wrapper } = composer({ usage: USAGE, modelId: 'm3' })
    const meter = wrapper.get('[data-testid="chat-context-meter"]')
    expect(meter.find('svg').exists()).toBe(false)
    expect(meter.find('[aria-hidden="true"]').text()).toBe('35.3K')
    expect(meter.attributes('title')).toContain('Last answer: 90,000 input tokens and 1,182 output tokens in 3 model calls and cost $0.02.')
  })

  // A touch screen has no hover for the title, so a tap on the meter shows its numbers. Escape closes them and stays in
  // the composer, and a click outside closes them as well.
  it('shows the numbers of the meter on a click and closes them with Escape or a click outside', async () => {
    const { wrapper } = composer({ usage: USAGE })
    const escapes = vi.fn()
    wrapper.element.parentElement?.addEventListener('keydown', escapes)
    const meter = wrapper.get('[data-testid="chat-context-meter"]')
    expect(meter.attributes('aria-expanded')).toBe('false')

    await meter.trigger('click')
    const details = wrapper.get('[data-testid="chat-context-meter-details"]')
    expect(meter.attributes('aria-controls')).toBe(details.attributes('id'))
    expect(details.findAll('p').map((line) => line.text())).toEqual([
      'Context: the last model call read 35,273 of the 200,000 input tokens that GPT accepts (18 %).',
      'Last answer: 90,000 input tokens and 1,182 output tokens in 3 model calls and cost $0.02.',
    ])

    await meter.trigger('keydown', { key: 'Escape' })
    expect(wrapper.find('[data-testid="chat-context-meter-details"]').exists()).toBe(false)
    expect(escapes).not.toHaveBeenCalled()

    await meter.trigger('click')
    document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await flushPromises()
    expect(wrapper.find('[data-testid="chat-context-meter-details"]').exists()).toBe(false)
  })

  it('closes the numbers of the meter when the focus leaves them', async () => {
    const { wrapper, input } = composer({ usage: USAGE })
    const meter = wrapper.get('[data-testid="chat-context-meter"]')
    await meter.trigger('click')

    await meter.trigger('focusout', { relatedTarget: input.element })
    expect(wrapper.find('[data-testid="chat-context-meter-details"]').exists()).toBe(false)
  })

  // The chip discloses a list of toggle buttons, so it announces the list that it controls and no menu popup.
  it('names the list of a choice as the element that its chip controls', async () => {
    const { wrapper } = composer()
    const chip = wrapper.get('[data-testid="chat-model"]')
    expect(chip.attributes('aria-haspopup')).toBeUndefined()

    await chip.trigger('click')
    expect(chip.attributes('aria-controls')).toBe(wrapper.get('[data-testid="chat-model-list"]').attributes('id'))
  })
})
