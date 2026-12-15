// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { effectScope, ref, watch, type EffectScope } from 'vue'
import { setChatPullRequestContext, type ChatPullRequestContext } from '@/features/chat/chatPullRequestContext'
import { useChatPanel } from '@/features/chat/useChatPanel'
import { ChatRequestError } from '@/services/chatService'
import type * as ChatService from '@/services/chatService'

const service = vi.hoisted(() => ({
  listChatClients: vi.fn(),
  getChatAvailability: vi.fn(),
  listChatConversations: vi.fn(),
  createChatConversation: vi.fn(),
  getChatConversation: vi.fn(),
  renameChatConversation: vi.fn(),
  deleteChatConversation: vi.fn(),
  sendChatMessage: vi.fn(),
  stopChatTurn: vi.fn(),
  openChatTurnEvents: vi.fn(),
}))
vi.mock('@/services/chatService', async importOriginal => ({ ...await importOriginal<typeof ChatService>(), ...service }))

const PULL_REQUEST = { provider: 'forgejo' as const, hostBaseUrl: 'https://git.example.com', repositoryId: '7', number: 42 }
const PLACE: ChatPullRequestContext = {
  clientId: 'c1', pullRequest: PULL_REQUEST, repositoryPath: 'acme/shop', view: { tab: 'changes', path: 'src/cart.ts', startLine: 10, endLine: 12 },
}

function conversation(id: string, pullRequest: typeof PULL_REQUEST | null = null, runningTurn: { id: string } | null = null) {
  return { id, kind: pullRequest ? 'pullRequest' : 'general', pullRequest, title: id, createdAt: '', lastMessageAt: '', lastModelId: null, lastAgentId: null as string | null, runningTurn }
}
const question = (text: string, turnId: string) => ({ id: `q-${turnId}`, turnId, role: 'user', status: 'completed', text, usage: null, agent: null as string | null, skill: null as string | null })
const answer = (text: string, turnId: string) => ({ id: `a-${turnId}`, turnId, role: 'assistant', status: 'completed', text, usage: null, agent: null, skill: null })

const DEFINITIONS = {
  instructions: [],
  skills: [
    { id: 's1', owner: 'client', name: 'Release notes', description: 'Writes release notes.' },
    { id: 's2', owner: 'builtIn', name: 'Prepare a review', description: 'Summarizes a pull request.' },
  ],
  agents: [{ id: 'a1', owner: 'tenant', name: 'Release manager', description: 'Plans releases.', modelId: 'm1', skillIds: ['s1'] }],
}

// A stream that the test writes to.
function openStream() {
  let controller!: ReadableStreamDefaultController<Uint8Array>
  const stream = new ReadableStream<Uint8Array>({ start: value => { controller = value } })
  return {
    stream,
    send: (sequence: number, type: string, data: object) =>
      controller.enqueue(new TextEncoder().encode(`id: ${sequence}\nevent: ${type}\ndata: ${JSON.stringify(data)}\n\n`)),
    close: () => controller.close(),
  }
}

describe('useChatPanel', () => {
  const offered = ref(true)
  let scope: EffectScope

  function start() {
    scope?.stop()
    scope = effectScope()
    return scope.run(() => useChatPanel(offered))!
  }

  beforeEach(() => {
    localStorage.clear()
    setChatPullRequestContext(null)
    offered.value = true
    Object.values(service).forEach(mock => mock.mockReset())
    service.listChatClients.mockResolvedValue([{ id: 'c1', name: 'Acme' }, { id: 'c2', name: 'Umbrella' }])
    service.getChatAvailability.mockResolvedValue({
      available: true, message: null, retentionDays: 30, maxMessageCharacters: 16_000,
      models: [{ id: 'm1', name: 'One', isDefault: false }, { id: 'm2', name: 'Two', isDefault: true }],
      definitions: DEFINITIONS,
    })
    service.listChatConversations.mockResolvedValue([])
    service.createChatConversation.mockImplementation((_client: string, pullRequest: typeof PULL_REQUEST | null) => Promise.resolve({ ...conversation('new', pullRequest), title: null }))
    service.sendChatMessage.mockResolvedValue({ turnId: 't1', userMessageId: 'q', eventsUrl: '/events' })
    service.openChatTurnEvents.mockImplementation(() => Promise.resolve(openStream().stream))
  })

  it('reads nothing while it is closed, and opens the first client without a conversation', async () => {
    const panel = start()
    await flushPromises()
    expect(service.listChatClients).not.toHaveBeenCalled()

    panel.setOpen(true)
    await flushPromises()
    expect(panel.clientName.value).toBe('Acme')
    expect(panel.contextLine.value).toBe('Pull requests and repositories of Acme')
    expect(panel.modelId.value).toBe('m2')
    expect(panel.chat.turns.value).toEqual([])
    expect(service.createChatConversation).not.toHaveBeenCalled()
  })

  it('opens the newest conversation about the pull request of the PR view', async () => {
    service.listChatConversations.mockResolvedValue([conversation('about-42', PULL_REQUEST)])
    service.getChatConversation.mockResolvedValue({ conversation: conversation('about-42', PULL_REQUEST), messages: [question('Why?', 't0'), answer('Because.', 't0')] })
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    await flushPromises()

    expect(service.listChatConversations).toHaveBeenCalledWith('c1', { pullRequest: PULL_REQUEST, limit: 1 })
    expect(panel.contextLine.value).toBe('Pull request #42 in acme/shop')
    expect(panel.chat.turns.value.map(turn => turn.answer?.text)).toEqual(['Because.'])

    // The conversation stays when the user returns to the list, and its repository path stays known.
    service.getChatConversation.mockClear()
    setChatPullRequestContext(null)
    await flushPromises()
    expect(service.getChatConversation).not.toHaveBeenCalled()
    expect(panel.contextLine.value).toBe('Pull request #42 in acme/shop')
  })

  it('creates the conversation with the first message and sends the place in the view with it', async () => {
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    await flushPromises()
    expect(await panel.send('What is this?')).toBe(true)

    expect(service.createChatConversation).toHaveBeenCalledWith('c1', PULL_REQUEST)
    expect(service.sendChatMessage).toHaveBeenCalledWith('c1', 'new', { text: 'What is this?', modelId: 'm2', viewContext: PLACE.view, agentId: null, skillId: null })
    expect(panel.chat.active.value).toBe(true)
  })

  it('sends nothing before the newest conversation is read, and then sends to that conversation', async () => {
    setChatPullRequestContext(PLACE)
    let resolveList!: (value: unknown[]) => void
    let resolveDetail!: (value: unknown) => void
    service.listChatConversations.mockReturnValue(new Promise(resolve => { resolveList = resolve }))
    service.getChatConversation.mockReturnValue(new Promise(resolve => { resolveDetail = resolve }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    expect(await panel.send('Too early')).toBe(false)

    resolveList([conversation('k1', PULL_REQUEST)])
    await flushPromises()
    expect(await panel.send('Too early')).toBe(false)

    resolveDetail({ conversation: conversation('k1', PULL_REQUEST), messages: [] })
    await flushPromises()
    expect(await panel.send('Now')).toBe(true)
    expect(service.createChatConversation).not.toHaveBeenCalled()
    expect(service.sendChatMessage.mock.calls.map(call => [call[1], call[2].text])).toEqual([['k1', 'Now']])
  })

  it('shows what the user did with a prepared comment, also in the PR view', async () => {
    const tool = (state: string) => ({ ...answer('', 't0'), id: 'm1', role: 'tool', toolName: 'draft_thread_reply', comment: { kind: 'reply', text: 'Fixed.', state } })
    const detail = (state: string) => ({ conversation: conversation('about-42', PULL_REQUEST), messages: [question('Why?', 't0'), tool(state)] })
    service.listChatConversations.mockResolvedValue([conversation('about-42', PULL_REQUEST)])
    service.getChatConversation.mockResolvedValue(detail('open'))
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    await flushPromises()
    const state = () => panel.chat.turns.value[0]?.steps[0]?.comment?.state
    expect(state()).toBe('open')

    panel.chat.setCommentState('m1', 'inReview')
    expect(state()).toBe('inReview')

    service.getChatConversation.mockRejectedValueOnce(new Error('offline'))
    await panel.chat.refreshComments()
    expect(state()).toBe('inReview')

    service.getChatConversation.mockResolvedValue(detail('posted'))
    await panel.chat.refreshComments()
    expect(state()).toBe('posted')
  })

  it('keeps a decision that the user made while the states were read', async () => {
    const tool = (state: string) => ({ ...answer('', 't0'), id: 'm1', role: 'tool', toolName: 'draft_thread_reply', comment: { kind: 'reply', text: 'Fixed.', state } })
    const detail = (state: string) => ({ conversation: conversation('about-42', PULL_REQUEST), messages: [question('Why?', 't0'), tool(state)] })
    service.listChatConversations.mockResolvedValue([conversation('about-42', PULL_REQUEST)])
    service.getChatConversation.mockResolvedValue(detail('open'))
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    await flushPromises()

    let answerRead!: (value: unknown) => void
    service.getChatConversation.mockReturnValueOnce(new Promise(resolve => { answerRead = resolve })).mockResolvedValue(detail('posted'))
    const reading = panel.chat.refreshComments()
    panel.chat.setCommentState('m1', 'posted')
    const shown: (string | undefined)[] = []
    scope.run(() => watch(panel.chat.turns, turns => shown.push(turns[0]?.steps[0]?.comment?.state), { flush: 'sync' }))
    answerRead(detail('open'))
    await reading
    expect(shown).not.toContain('open')
    expect(panel.chat.turns.value[0]?.steps[0]?.comment?.state).toBe('posted')
  })

  it('keeps the place out of a general chat', async () => {
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    panel.subject.value = 'general'
    await flushPromises()
    await panel.send('Which pull requests are open?')

    expect(service.createChatConversation).toHaveBeenCalledWith('c1', null)
    expect(service.sendChatMessage).toHaveBeenCalledWith('c1', 'new', expect.objectContaining({ viewContext: null }))
  })

  it('builds the answer from the events and replaces it with the stored messages at the end', async () => {
    const events = openStream()
    service.openChatTurnEvents.mockResolvedValue(events.stream)
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.send('Hello')
    events.send(1, 'turn.queued', {})
    events.send(2, 'turn.started', {})
    events.send(3, 'text.delta', { messageId: 'a', text: 'Par' })
    // ProPR can send an event twice, for example after a reconnection.
    events.send(3, 'text.delta', { messageId: 'a', text: 'Par' })
    await flushPromises()
    expect(panel.chat.turns.value).toEqual([{ id: 't1', question: 'Hello', setup: { agent: null, skill: null }, steps: [], answer: { text: 'Par', status: 'running' } }])

    service.getChatConversation.mockResolvedValue({ conversation: conversation('new'), messages: [question('Hello', 't1'), answer('Partial no more.', 't1')] })
    events.send(4, 'turn.completed', { limit: 'output' })
    events.close()
    await flushPromises()
    expect(panel.chat.active.value).toBe(false)
    expect(panel.chat.interrupted.value).toBe(false)
    expect(panel.chat.turns.value.map(turn => turn.answer)).toEqual([{ text: 'Partial no more.', status: 'completed' }])
    expect(panel.chat.endNotes.value.t1).toMatch(/end is missing/)
  })

  it('shows the running turn of an opened conversation from its first event', async () => {
    const events = openStream()
    service.openChatTurnEvents.mockResolvedValue(events.stream)
    service.listChatConversations.mockResolvedValue([conversation('running')])
    service.getChatConversation.mockResolvedValue({
      conversation: conversation('running', null, { id: 't9' }),
      messages: [{ ...question('Hello', 't9'), agent: 'Release manager', skill: 'Release notes' }, { ...answer('', 't9'), id: 'stored' }],
    })
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    expect(service.openChatTurnEvents).toHaveBeenCalledWith('/clients/c1/chat/conversations/running/turns/t9/events', 0, expect.anything())

    events.send(1, 'turn.queued', {})
    events.send(2, 'tool.started', { messageId: 'm', callId: 'c', summary: 'Reading' })
    events.send(3, 'text.delta', { messageId: 'a', text: 'So far' })
    await flushPromises()
    expect(panel.chat.turns.value).toEqual([
      { id: 't9', question: 'Hello', setup: { agent: 'Release manager', skill: 'Release notes' }, steps: [{ id: 'c', messageId: 'm', kind: 'tool', text: 'Reading', outcome: null }], answer: { text: 'So far', status: 'running' } },
    ])
  })

  it('offers another attempt when ProPR refuses the events of a turn that still runs', async () => {
    service.openChatTurnEvents.mockRejectedValueOnce(new ChatRequestError('No access.', 403, null))
    service.getChatConversation.mockResolvedValue({ conversation: conversation('new', null, { id: 't1' }), messages: [question('Hello', 't1')] })
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.send('Hello')
    await flushPromises()
    expect(panel.chat.interrupted.value).toBe(true)
    expect(panel.chat.turns.value).toHaveLength(1)

    await panel.chat.retry()
    expect(panel.chat.interrupted.value).toBe(false)
    expect(panel.chat.active.value).toBe(true)
  })

  it('shows the turn that another tab started when ProPR refuses the message because of it', async () => {
    service.sendChatMessage.mockRejectedValue(new ChatRequestError('The conversation has a running answer.', 409, 'turn_running'))
    service.getChatConversation.mockResolvedValue({ conversation: conversation('new', null, { id: 't5' }), messages: [question('From the other tab', 't5')] })
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    expect(await panel.send('Hello')).toBe(false)
    expect(panel.chat.sendError.value).toBe('The conversation has a running answer.')
    expect(panel.chat.turns.value.map(turn => turn.question)).toEqual(['From the other tab'])
    expect(panel.chat.active.value).toBe(true)
  })

  describe('with a turn that ends while the panel does not show it', () => {
    async function startTurn() {
      const events = openStream()
      service.openChatTurnEvents.mockResolvedValue(events.stream)
      const panel = start()
      panel.setOpen(true)
      await flushPromises()
      await panel.send('Where are the  discount codes?')
      service.getChatConversation.mockResolvedValue({ conversation: conversation('new'), messages: [question('Where?', 't1'), answer('In cart.ts.', 't1')] })
      return { panel, events }
    }

    it('reads the events on while the panel is closed and opens the conversation from the notice', async () => {
      const { panel, events } = await startTurn()
      panel.setOpen(false)
      events.send(1, 'turn.completed', { limit: null })
      events.close()
      await flushPromises()
      expect(panel.finished.value?.message).toBe('ProPR finished the answer in "Where are the discount codes?".')

      await panel.openFinished()
      expect(panel.visible.value).toBe(true)
      expect(panel.finished.value).toBeNull()
      expect(panel.chat.turns.value.map(turn => turn.answer?.text)).toEqual(['In cart.ts.'])
    })

    it.each([
      ['turn.failed', { code: 'x' }, /^ProPR could not finish the answer in/],
      ['turn.stopped', { reason: 'time' }, /^ProPR stopped the answer in/],
    ])('names the outcome of %s after a change of the conversation', async (type, data, expected) => {
      const { panel, events } = await startTurn()
      panel.newChat()
      expect(panel.chat.active.value).toBe(false)
      events.send(1, type, data)
      events.close()
      await flushPromises()
      expect(panel.finished.value?.message).toMatch(expected)
    })

    it('gives no notice after the stop of the user, and none for a deleted conversation', async () => {
      const stopped = await startTurn()
      stopped.panel.newChat()
      stopped.events.send(1, 'turn.stopped', { reason: 'user' })
      stopped.events.close()
      await flushPromises()
      expect(stopped.panel.finished.value).toBeNull()

      const deleted = await startTurn()
      const signal = service.openChatTurnEvents.mock.lastCall![2] as AbortSignal
      await deleted.panel.remove('new')
      expect(signal.aborted).toBe(true)
      expect(deleted.panel.finished.value).toBeNull()
    })

    it('withdraws the notice when the user opens the conversation in another way', async () => {
      const { panel, events } = await startTurn()
      panel.newChat()
      events.send(1, 'turn.completed', { limit: null })
      events.close()
      await flushPromises()
      expect(panel.finished.value).not.toBeNull()
      await panel.openConversation('new')
      await flushPromises()
      expect(panel.finished.value).toBeNull()
    })
  })

  it('refreshes every conversation that the user listed', async () => {
    const entry = (id: string, minute: number, runningTurn: { id: string } | null = null) =>
      ({ ...conversation(id, null, runningTurn), lastMessageAt: `2026-12-10T08:${String(minute).padStart(2, '0')}:00Z` })
    const first = Array.from({ length: 50 }, (_, index) => entry(`n${index}`, 59 - index, index === 0 ? { id: 't' } : null))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    service.listChatConversations.mockResolvedValueOnce(first).mockResolvedValueOnce([entry('old', 1, { id: 'u' })])
    await panel.listConversations()
    await panel.listConversations(true)
    expect(panel.conversations.value).toHaveLength(51)

    service.listChatConversations.mockResolvedValueOnce(first.map(listed => ({ ...listed, runningTurn: null }))).mockResolvedValueOnce([entry('old', 1)])
    await panel.refreshConversations()
    expect(panel.conversations.value.map(listed => listed.id)).toEqual([...first.map(listed => listed.id), 'old'])
    expect(panel.conversations.value.map(listed => listed.runningTurn)).toEqual(Array(51).fill(null))
  })

  it('keeps the unsent text with the conversation that it was written for', async () => {
    service.getChatConversation.mockImplementation((_client: string, id: string) => Promise.resolve({ conversation: conversation(id), messages: [] }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.openConversation('k1')
    panel.chat.draft.value = 'For the first one'
    await panel.openConversation('k2')
    expect(panel.chat.draft.value).toBe('')
    panel.chat.draft.value = 'For the second one'
    panel.clientId.value = 'c2'
    await flushPromises()
    expect(panel.chat.draft.value).toBe('')
    panel.clientId.value = 'c1'
    await flushPromises()
    await panel.openConversation('k1')
    expect(panel.chat.draft.value).toBe('For the first one')
  })

  it('empties the field after the message, and only the field of its conversation', async () => {
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    panel.chat.draft.value = 'Hello'
    expect(await panel.send('Hello')).toBe(true)
    expect(panel.chat.draft.value).toBe('')

    let accept!: (value: unknown) => void
    service.sendChatMessage.mockImplementationOnce(() => new Promise(resolve => { accept = resolve }))
    panel.chat.draft.value = 'Again'
    const sending = panel.send('Again')
    await flushPromises()
    panel.newChat()
    panel.chat.draft.value = 'Another question'
    accept({ turnId: 't2', userMessageId: 'q', eventsUrl: '/events' })
    await sending
    expect(panel.chat.draft.value).toBe('Another question')
  })

  it('forgets the saved copy of a new text after the text was sent', async () => {
    service.getChatConversation.mockImplementation((_client: string, id: string) => Promise.resolve({ conversation: conversation(id), messages: [] }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    panel.chat.draft.value = 'Hello'
    await panel.openConversation('k1')
    panel.newChat()
    expect(panel.chat.draft.value).toBe('Hello')
    await panel.send('Hello')
    panel.newChat()
    expect(panel.chat.draft.value).toBe('')
  })

  it('keeps the unsent text of a new chat about a pull request out of the general chat', async () => {
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    await flushPromises()
    panel.chat.draft.value = 'Why this change?'
    setChatPullRequestContext(null)
    await flushPromises()
    expect(panel.chat.draft.value).toBe('')
    setChatPullRequestContext(PLACE)
    await flushPromises()
    expect(panel.chat.draft.value).toBe('Why this change?')
  })

  it('reads the client of a pull request that the user visited while the panel was closed', async () => {
    service.listChatConversations.mockImplementation((client: string) => Promise.resolve([conversation(`of-${client}`)]))
    service.getChatConversation.mockImplementation((_client: string, id: string) => Promise.resolve({ conversation: conversation(id), messages: [] }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    expect(panel.chat.conversation.value?.id).toBe('of-c1')
    panel.setOpen(false)
    setChatPullRequestContext({ ...PLACE, clientId: 'c2' })
    await flushPromises()
    setChatPullRequestContext(null)
    panel.setOpen(true)
    await flushPromises()
    expect([panel.clientId.value, panel.chat.clientId.value, panel.chat.conversation.value?.id]).toEqual(['c2', 'c2', 'of-c2'])
  })

  it('moves the switch of the PR view to the subject of the opened conversation', async () => {
    const about = conversation('about-42', PULL_REQUEST)
    service.listChatConversations.mockResolvedValue([about])
    service.getChatConversation.mockImplementation((_client: string, id: string) => Promise.resolve({ conversation: id === 'about-42' ? about : conversation(id), messages: [] }))
    const panel = start()
    setChatPullRequestContext(PLACE)
    panel.setOpen(true)
    await flushPromises()
    await panel.openConversation('k1')
    await flushPromises()
    expect([panel.subject.value, panel.chat.conversation.value?.id]).toEqual(['general', 'k1'])
    panel.subject.value = 'pullRequest'
    await flushPromises()
    expect(panel.chat.conversation.value?.id).toBe('about-42')
  })

  it('offers the stop again after a failed stop of a conversation that the user left', async () => {
    let refuse!: (error: Error) => void
    service.stopChatTurn.mockReturnValue(new Promise((_, reject) => { refuse = reject }))
    service.getChatConversation.mockImplementation((_client: string, id: string) => Promise.resolve({
      conversation: conversation(id, null, id === 'new' ? { id: 't1' } : null), messages: [],
    }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.send('Hello')
    const stopping = panel.chat.stop()
    await panel.openConversation('k1')
    refuse(new Error('Unavailable.'))
    await stopping
    expect(panel.chat.sendError.value).toBe('')
    await panel.openConversation('new')
    expect([panel.chat.active.value, panel.chat.stopping.value]).toEqual([true, false])
  })

  it('lets the next session write while a message of the former one is on its way', async () => {
    let accept!: (value: unknown) => void
    service.sendChatMessage.mockImplementationOnce(() => new Promise(resolve => { accept = resolve }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    const former = panel.send('Hello')
    await flushPromises()
    panel.reset()
    expect(panel.chat.sending.value).toBe(false)
    service.getChatConversation.mockResolvedValue({ conversation: conversation('new'), messages: [] })
    await panel.load()
    accept({ turnId: 't0', userMessageId: 'q', eventsUrl: '/former' })
    await former
    expect(panel.chat.active.value).toBe(false)
    expect(await panel.send('Again')).toBe(true)
  })

  it('shows no cost of an answer when one of its model calls has no price', async () => {
    const usage = (costUsd: number | null) => ({ inputTokens: 10, outputTokens: 5, costUsd })
    const messages = (second: number | null) => [question('Hello', 't1'), { ...answer('', 't1'), usage: usage(0.01) }, { ...answer('Done.', 't1'), id: 'b', usage: usage(second) }]
    service.getChatConversation.mockResolvedValueOnce({ conversation: conversation('k1'), messages: messages(0.02) })
      .mockResolvedValueOnce({ conversation: conversation('k2'), messages: messages(null) })
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.openConversation('k1')
    expect(panel.chat.lastUsage.value?.costUsd).toBeCloseTo(0.03)
    await panel.openConversation('k2')
    expect(panel.chat.lastUsage.value).toEqual({ calls: 2, lastCallInputTokens: 10, inputTokens: 20, outputTokens: 10, costUsd: null })
  })

  it('opens the conversation that the user chose while the panel loads the newest one', async () => {
    let finish!: (value: unknown) => void
    service.getChatConversation.mockImplementation((_client: string, id: string) => Promise.resolve({ conversation: conversation(id), messages: [] }))
    const panel = start()
    service.listChatConversations.mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
    panel.setOpen(true)
    await flushPromises()
    await panel.openConversation('chosen')
    finish([conversation('newest')])
    await flushPromises()
    expect(panel.chat.conversation.value?.id).toBe('chosen')
    expect(panel.ready.value).toBe(true)
  })

  it('drops a list of conversations that arrives after the end of the session', async () => {
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    let finish!: (value: unknown) => void
    service.listChatConversations.mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
    const listing = panel.listConversations()
    panel.setOpen(false)
    panel.reset()
    finish([conversation('of the former user')])
    await listing
    expect(panel.conversations.value).toEqual([])
    expect(panel.conversationsLoading.value).toBe(false)
  })

  it('shows no error of a client that the user left in the list of the next one', async () => {
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    let refuse!: (error: Error) => void
    service.listChatConversations.mockImplementationOnce(() => new Promise((_, reject) => { refuse = reject }))
    const listing = panel.listConversations()
    panel.clientId.value = 'c2'
    refuse(new Error('Unavailable.'))
    await listing
    expect(panel.conversationsError.value).toBe('')
  })

  it('reads a conversation again after its first reading failed', async () => {
    service.getChatConversation.mockRejectedValueOnce(new Error('Unavailable.'))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.openConversation('k1')
    expect(panel.chat.loadError.value).toBe('Unavailable.')
    service.getChatConversation.mockResolvedValue({ conversation: conversation('k1'), messages: [question('Hello', 't1')] })
    await panel.chat.retry()
    expect(panel.chat.loadError.value).toBe('')
    expect(panel.chat.turns.value).toHaveLength(1)
  })

  it('reads the conversation after the stop of a turn whose events ProPR refused', async () => {
    service.openChatTurnEvents.mockRejectedValueOnce(new ChatRequestError('No access.', 403, null))
    service.getChatConversation.mockResolvedValue({ conversation: conversation('new', null, { id: 't1' }), messages: [question('Hello', 't1')] })
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.send('Hello')
    await flushPromises()
    expect(panel.chat.interrupted.value).toBe(true)

    service.getChatConversation.mockResolvedValue({ conversation: conversation('new'), messages: [question('Hello', 't1'), { ...answer('', 't1'), status: 'stopped' }] })
    await panel.chat.stop()
    expect([panel.chat.interrupted.value, panel.chat.stopping.value]).toEqual([false, false])
    expect(panel.chat.turns.value[0]!.answer?.status).toBe('stopped')
  })

  describe('with an agent and a skill', () => {
    async function open() {
      const panel = start()
      panel.setOpen(true)
      await flushPromises()
      return panel
    }

    it('proposes the preferred model of the agent and offers only the skills of the agent', async () => {
      const panel = await open()
      expect(panel.skills.value.map(skill => skill.id)).toEqual(['s1', 's2'])
      panel.chooseSkill('s2')
      panel.chooseAgent('a1')
      expect(panel.modelId.value).toBe('m1')
      expect(panel.skills.value.map(skill => skill.id)).toEqual(['s1'])
      panel.chooseAgent(null)
      expect(panel.skill.value).toBeNull()
    })

    it('sends both, shows them at the message, and keeps only the agent for the next message', async () => {
      const panel = await open()
      panel.chooseAgent('a1')
      panel.chooseSkill('s1')
      expect(await panel.send('Write the notes')).toBe(true)
      expect(service.sendChatMessage).toHaveBeenCalledWith('c1', 'new', expect.objectContaining({ agentId: 'a1', skillId: 's1' }))
      expect(panel.chat.turns.value[0]!.setup).toEqual({ agent: 'Release manager', skill: 'Release notes' })
      expect(panel.agent.value?.id).toBe('a1')
      expect(panel.skill.value).toBeNull()
    })

    it('continues an opened conversation with the agent of its last message', async () => {
      const panel = await open()
      const stored = { ...conversation('k1'), lastAgentId: 'a1' }
      service.getChatConversation.mockResolvedValue({ conversation: stored, messages: [{ ...question('Hello', 't0'), agent: 'Former name' }] })
      await panel.openConversation('k1')
      await flushPromises()
      expect(panel.agent.value?.id).toBe('a1')
      expect(panel.chat.turns.value[0]!.setup.agent).toBe('Former name')
    })

    it('reads the agents and skills again when ProPR refuses one of them', async () => {
      const panel = await open()
      panel.chooseAgent('a1')
      const available = await service.getChatAvailability()
      service.getChatAvailability.mockResolvedValue({ ...available, definitions: { ...DEFINITIONS, agents: [] } })
      service.sendChatMessage.mockRejectedValue(new ChatRequestError('The selected agent is not available.', 409, 'agent_not_available'))
      expect(await panel.send('Hello')).toBe(false)
      expect(panel.chat.sendError.value).toBe('The selected agent is not available.')
      expect(panel.agents.value).toEqual([])
      expect(panel.agent.value).toBeNull()
    })
  })

  describe('with a selection that changes while ProPR answers', () => {
    async function opened() {
      const available = { ...await service.getChatAvailability(), definitions: DEFINITIONS }
      service.getChatAvailability.mockResolvedValue(available)
      const panel = start()
      panel.setOpen(true)
      await flushPromises()
      return { panel, available }
    }

    it('keeps a skill that the user chose while the previous message was sent', async () => {
      const { panel } = await opened()
      let accept = (_: unknown): void => undefined
      service.sendChatMessage.mockReturnValue(new Promise(resolve => { accept = resolve }))
      panel.chooseSkill('s1')
      const sending = panel.send('Hello')
      await flushPromises()
      panel.chooseSkill('s2')
      accept({ turnId: 't1', userMessageId: 'q', eventsUrl: '/events' })
      await sending
      expect(panel.skill.value?.id).toBe('s2')
    })

    it('reads the skills again when ProPR refuses the selected one', async () => {
      const { panel, available } = await opened()
      panel.chooseSkill('s1')
      service.getChatAvailability.mockResolvedValue({ ...available, definitions: { ...DEFINITIONS, skills: [DEFINITIONS.skills[1]] } })
      service.sendChatMessage.mockRejectedValue(new ChatRequestError('The selected skill is not available.', 409, 'skill_not_available'))
      expect(await panel.send('Hello')).toBe(false)
      expect(panel.skills.value.map(skill => skill.id)).toEqual(['s2'])
      expect([panel.skill.value, panel.selectionNote.value]).toEqual([null, ''])
    })

    it('tells the user that the selected agent and skill are gone', async () => {
      const { panel, available } = await opened()
      panel.chooseAgent('a1')
      panel.chooseSkill('s1')
      service.getChatAvailability.mockResolvedValue({ ...available, definitions: { instructions: [], skills: [], agents: [] } })
      await panel.refreshAvailability()
      expect(panel.selectionNote.value).toBe('The agent "Release manager" is not available any more. The next message goes to the agent General. '
        + 'The skill "Release notes" is not available any more. The next message has no skill.')
      panel.chooseAgent(null)
      expect(panel.selectionNote.value).toBe('')
    })

    it('ignores an older answer that arrives after a newer one', async () => {
      const { panel, available } = await opened()
      let finish = (_: unknown): void => undefined
      service.getChatAvailability.mockReturnValueOnce(new Promise(resolve => { finish = resolve }))
      const older = panel.refreshAvailability()
      service.getChatAvailability.mockResolvedValue({ ...available, definitions: { ...DEFINITIONS, agents: [] } })
      await panel.refreshAvailability()
      finish(available)
      await older
      expect(panel.agents.value).toEqual([])
    })
  })

  it('keeps the text in the field when ProPR refuses the message', async () => {
    service.sendChatMessage.mockRejectedValue(new Error('The conversation has a running answer.'))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    expect(await panel.send('Hello')).toBe(false)
    expect(panel.chat.sendError.value).toBe('The conversation has a running answer.')
    expect(panel.chat.active.value).toBe(false)
  })

  it('ignores the answer for a client that the user left', async () => {
    let finish!: (value: unknown) => void
    const available = service.getChatAvailability.getMockImplementation()!
    service.getChatAvailability.mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    panel.clientId.value = 'c2'
    await flushPromises()
    finish({ ...await available(), available: false, message: 'Off in Acme' })
    await flushPromises()
    expect(panel.clientName.value).toBe('Umbrella')
    expect(panel.availability.value?.available).toBe(true)
  })

  it('drops the conversation and stops reading at the end of the session', async () => {
    const panel = start()
    panel.setOpen(true)
    await flushPromises()
    await panel.send('Hello')
    const signal = service.openChatTurnEvents.mock.calls[0]![2] as AbortSignal
    panel.reset()
    expect(signal.aborted).toBe(true)
    expect(panel.chat.turns.value).toEqual([])
    expect(panel.clients.value).toEqual([])
  })

  it('keeps the width within its limits for the next visit', () => {
    const panel = start()
    panel.setWidth(5_000)
    expect(panel.width.value).toBe(720)
    panel.setWidth(10)
    expect(start().width.value).toBe(320)
  })
})
