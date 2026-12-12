// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// The conversations and turns of the chat in the mock installation. A message starts a scripted turn, and the elapsed
// time since the message decides which of its events happened. The stream of a turn first sends the events that happened
// and then each further event at its time, so a page that is loaded again finds the running turn. The local storage of
// the browser holds the conversations, so a second tab shows them as well.
//
// The text of the message selects the script: "slow" writes a long answer for 20 seconds, "queue" waits 5 seconds for a
// free slot, "fail" ends with a failure of the model, "broken" closes its first stream during the answer, "resume" loses
// its instance during the answer, "draft" prepares three comments on the pull request of the conversation, and every other
// text runs two tool steps and answers with Markdown.

import { http, HttpResponse } from 'msw'
import { mockAvailableDefinitions, mockMessageDefinition } from '@/mocks/aiDefinitionMocks'
import { mockChatAvailability } from '@/mocks/chatSettingsMocks'
import { decideMockChatComment, mockChatCommentState } from '@/mocks/pullRequestReviewDraftMocks'
import { mockRevisionKey } from '@/mocks/pullRequestViewMocks'

interface ScriptedEvent {
  /** Milliseconds after the message. */
  at: number
  type: string
  data: Record<string, unknown>
  /** The comment that a tool step prepared. The stream does not contain it. */
  comment?: Record<string, unknown>
}

interface StoredTurn {
  id: string
  startedAt: number
  events: ScriptedEvent[]
  /** Whether the first stream of the turn closes before its end. */
  breaksOnce: boolean
}

interface StoredConversation {
  id: string
  clientId: string
  kind: 'general' | 'pullRequest'
  pullRequest: { provider: string; hostBaseUrl: string; repositoryId: string; number: number } | null
  title: string | null
  createdAt: string
  lastMessageAt: string
  lastModelId: string | null
  lastAgentId?: string | null
  messages: Record<string, unknown>[]
  turn: StoredTurn | null
  /** The turns that ended. A stream in another tab can still read their events. */
  endedTurns: StoredTurn[]
}

const STATE_KEY = 'propr.mock.chatConversations'
const DELTA_INTERVAL_MS = 120
let memory: StoredConversation[] = []

function readState(): StoredConversation[] {
  try {
    const raw = globalThis.localStorage?.getItem(STATE_KEY)
    return raw ? JSON.parse(raw) as StoredConversation[] : globalThis.localStorage ? [] : memory
  } catch {
    return memory
  }
}

function writeState(state: StoredConversation[]): void {
  memory = state
  try {
    globalThis.localStorage?.setItem(STATE_KEY, JSON.stringify(state))
  } catch {
    // The memory holds the state when the local storage refuses access.
  }
}

/** Forgets every conversation. */
export function resetChatConversationMocks(): void {
  writeState([])
}

const ANSWER = [
  'Pull request **#42** in `acme/shop` is open. It validates the cart before the checkout starts:',
  '',
  '```ts',
  "if (cart.total <= 0) throw new Error('The cart is empty.')",
  '```',
  '',
  '- The build succeeded.',
  '- [Pull request on GitHub](https://github.com/acme/shop/pull/42)',
  '- ![Diagram of the checkout](https://images.example.com/checkout.png)',
].join('\n')

const LONG_ANSWER = Array.from({ length: 40 }, (_, index) => `Sentence ${index + 1} of the long answer.`).join(' ')

function piecesOf(text: string, count: number): string[] {
  const size = Math.ceil(text.length / count)
  return Array.from({ length: Math.ceil(text.length / size) }, (_, index) => text.slice(index * size, (index + 1) * size))
}

// The comments that the script "draft" prepares: on a line of the changes, on the pull request and in a thread. They fit
// pull request 1187 of the mock installation.
function preparedComments(pullRequest: NonNullable<StoredConversation['pullRequest']>) {
  const { provider, hostBaseUrl, repositoryId, number } = pullRequest
  const common = { pullRequest, repositoryPath: 'Platform/propr', text: null, threadKey: null, threadText: null, status: null, anchor: null }
  const general = ['draft_pull_request_comment', 'Prepared a general comment', { ...common, kind: 'comment', text: 'The **discount** needs a test for an empty cart.' }] as const
  if (provider !== 'azureDevOps' || number !== 1187) return [general]
  return [
    ['draft_pull_request_comment', 'Prepared a comment on src/cart.ts, line 39', {
      ...common,
      kind: 'line',
      text: 'Compute the `subtotal` once and pass it to `applyDiscount`.\n\n```ts\nconst discount = applyDiscount(cart, subtotal)\n```',
      anchor: { path: 'src/cart.ts', side: 'new', line: 39, startLine: null, oldLine: null, revisionKey: mockRevisionKey(provider, hostBaseUrl, repositoryId, number) },
    }],
    general,
    ['draft_thread_reply', 'Prepared a reply', { ...common, kind: 'reply', threadKey: 'file:src/cart.ts:40:9003', threadText: 'Meister ProPR: An unknown code removes a discount that was applied before.', text: 'The last code wins.' }],
  ] as const
}

function scriptOf(text: string, pullRequest: StoredConversation['pullRequest']): ScriptedEvent[] {
  const events: ScriptedEvent[] = []
  let at = /queue/i.test(text) ? 5_000 : 300
  const add = (type: string, data: Record<string, unknown>, after = 0): void => {
    at += after
    events.push({ at, type, data })
  }

  add('turn.started', {})
  if (/fail/i.test(text)) {
    add('turn.failed', { code: 'model_unavailable', message: 'The provider of the model did not answer. Send the message again later.' }, 600)
    return events
  }

  const usage = { inputTokens: 2480, outputTokens: 164, costUsd: 0.0132, costIsApproximate: false }
  if (!/slow/i.test(text)) {
    const steps = [
      ['list_pull_requests', 'Listing pull requests in acme/shop', '4 of 4 pull requests in acme/shop'],
      ['get_pull_request', 'Reading pull request #42 in acme/shop', 'Pull request #42 in acme/shop'],
    ] as const
    for (const [tool, started, completed] of steps) {
      const call = { messageId: crypto.randomUUID(), callId: crypto.randomUUID(), tool }
      add('tool.started', { ...call, summary: started }, 300)
      add('tool.completed', { ...call, outcome: 'ok', summary: completed, durationMs: 400, characters: 2310 }, 600)
    }
  }

  if (/resume/i.test(text)) {
    const discarded = crypto.randomUUID()
    add('text.delta', { messageId: discarded, text: 'This half of the sentence is' }, 300)
    add('turn.resumed', { discardedMessageId: discarded, resumeCount: 1 }, 1_500)
  }

  const drafts = /draft/i.test(text) && pullRequest ? preparedComments(pullRequest) : []
  for (const [tool, summary, comment] of drafts) {
    const call = { messageId: crypto.randomUUID(), callId: crypto.randomUUID(), tool }
    add('tool.started', { ...call, summary: 'Preparing a comment' }, 100)
    add('tool.completed', { ...call, outcome: 'ok', summary, durationMs: 40, characters: 120 }, 200)
    events.at(-1)!.comment = comment
  }

  const messageId = crypto.randomUUID()
  const slow = /slow/i.test(text)
  const answer = drafts.length > 0 ? `I prepared ${drafts.length === 1 ? 'a comment' : 'three comments'}. Post each comment or add it to your review.` : slow ? LONG_ANSWER : ANSWER
  for (const piece of piecesOf(answer, slow ? 80 : 16)) {
    add('text.delta', { messageId, text: piece }, slow ? 250 : DELTA_INTERVAL_MS)
  }
  add('usage', usage, 50)
  add('turn.completed', { messageId, limit: null, usage }, 50)
  return events
}

const FINAL = new Set(['turn.completed', 'turn.stopped', 'turn.failed'])
const happened = (turn: StoredTurn): ScriptedEvent[] => turn.events.filter(event => Date.now() - turn.startedAt >= event.at)

function message(turn: StoredTurn | null, at: number, fields: Record<string, unknown>): Record<string, unknown> {
  return { id: crypto.randomUUID(), turnId: turn?.id ?? null, status: 'completed', text: null, createdAt: new Date(at).toISOString(), ...fields }
}

// Stores the messages of a turn that ended, as ProPR stores the answer with the end of its turn.
function settle(conversation: StoredConversation): void {
  const turn = conversation.turn
  const events = turn ? happened(turn) : []
  const final = events.find(event => FINAL.has(event.type))
  if (!turn || !final) return
  const at = turn.startedAt + final.at
  for (const step of events.filter(event => event.type === 'tool.completed')) {
    conversation.messages.push(message(turn, turn.startedAt + step.at, { role: 'assistant' }))
    conversation.messages.push(message(turn, turn.startedAt + step.at, {
      id: step.data.callId, role: 'tool', toolName: step.data.tool, toolSummary: step.data.summary, toolOutcome: step.data.outcome,
      toolDurationMs: step.data.durationMs, toolCharacters: step.data.characters, comment: step.comment ?? null,
    }))
  }

  // The text before a resumption belongs to a discarded message.
  const text = events.slice(events.findLastIndex(event => event.type === 'turn.resumed') + 1).filter(event => event.type === 'text.delta').map(event => event.data.text).join('')
  const status = final.type === 'turn.completed' ? 'completed' : final.type === 'turn.stopped' ? 'stopped' : 'failed'
  conversation.messages.push(message(turn, at, {
    role: 'assistant',
    status,
    text: status === 'failed' ? '' : text,
    errorCode: status === 'failed' ? final.data.code : null,
    usage: status === 'completed' ? { model: null, inputTokens: 2480, outputTokens: 164, estimatedCostUsd: 0.0132 } : null,
  }))
  conversation.lastMessageAt = new Date(at).toISOString()
  conversation.endedTurns.push(turn)
  conversation.turn = null
}

function load(): StoredConversation[] {
  const state = readState()
  state.forEach(settle)
  writeState(state)
  return state
}

function summaryOf(conversation: StoredConversation) {
  const { turn, endedTurns: _endedTurns, messages, lastModelId, lastAgentId, ...fields } = conversation
  const events = turn ? happened(turn) : []
  return {
    ...fields,
    messageCount: messages.length,
    inputTokens: 0,
    outputTokens: 0,
    estimatedCostUsd: null,
    lastModel: lastModelId ? { connectionId: 'ai-1', configuredModelId: lastModelId } : null,
    lastAgentId: lastAgentId ?? null,
    runningTurn: turn
      ? {
          id: turn.id, status: events.length > 0 ? 'running' : 'queued', createdAt: new Date(turn.startedAt).toISOString(), startedAt: null,
          lastEventSequence: events.length + 1,
        }
      : null,
  }
}

// The client reads what became of a prepared comment with its message.
function shownMessage(entry: Record<string, unknown>, index: number) {
  return { ...entry, sequence: index + 1, comment: entry.comment ? { ...entry.comment, state: mockChatCommentState(String(entry.id)) } : null }
}

const refused = (status: number, code: string | null, error: string) => HttpResponse.json({ error, code }, { status })
const missing = () => refused(404, 'conversation_not_found', 'The conversation does not exist.')

function find(state: StoredConversation[], params: Record<string, unknown>): StoredConversation | undefined {
  return state.find(entry => entry.id === String(params.conversationId) && entry.clientId === String(params.clientId))
}

const turnOf = (conversation: StoredConversation | undefined, turnId: string): StoredTurn | undefined =>
  [conversation?.turn, ...conversation?.endedTurns ?? []].find(turn => turn?.id === turnId) ?? undefined

function streamOf(clientId: string, conversationId: string, turnId: string, after: number): ReadableStream<Uint8Array> {
  const encoder = new TextEncoder()
  let sent = after
  let timer: ReturnType<typeof setInterval> | undefined
  return new ReadableStream<Uint8Array>({
    start(controller) {
      const send = (sequence: number, event: Pick<ScriptedEvent, 'type' | 'data'>): void => {
        if (sequence <= sent) return
        sent = sequence
        controller.enqueue(encoder.encode(`id: ${sequence}\nevent: ${event.type}\ndata: ${JSON.stringify(event.data)}\n\n`))
      }
      const step = (): void => {
        const turn = turnOf(readState().find(entry => entry.clientId === clientId && entry.id === conversationId), turnId)
        if (!turn) {
          clearInterval(timer)
          controller.close()
          return
        }

        send(1, { type: 'turn.queued', data: { turnId, conversationId } })
        const events = happened(turn)
        events.forEach((event, index) => send(index + 2, event))
        const breaks = turn.breaksOnce && events.some(event => event.type === 'text.delta')
        if (breaks || events.some(event => FINAL.has(event.type))) {
          clearInterval(timer)
          if (breaks) change(conversationId, entry => { if (entry.turn) entry.turn.breaksOnce = false })
          controller.close()
        }
      }
      timer = setInterval(step, 60)
      step()
    },
    cancel() {
      clearInterval(timer)
    },
  })
}

function change(conversationId: string, update: (conversation: StoredConversation) => void): void {
  const state = readState()
  const conversation = state.find(entry => entry.id === conversationId)
  if (!conversation) return
  update(conversation)
  writeState(state)
}

/** The handlers of the conversations, the messages and the events of the chat. */
export function chatConversationHandlers(base: string) {
  const root = `${base}/clients/:clientId/chat/conversations`
  return [
    http.get(`${base}/clients/:clientId/chat/availability`, ({ params, request }) => {
      const availability = mockChatAvailability(request, String(params.clientId))
      // These two checks come after the check of the role, so ProPR lists the definitions also when one of them fails.
      const listed = availability.available || availability.code === 'no_chat_model' || availability.code === 'scope_empty'
      const definitions = listed ? mockAvailableDefinitions(String(params.clientId)) : { instructions: [], skills: [], agents: [] }
      return HttpResponse.json({ ...availability, definitions })
    }),

    http.get(root, ({ params, request }) => {
      const query = new URL(request.url).searchParams
      const number = query.get('number')
      const before = query.get('before')
      const beforeId = query.get('beforeId') ?? ''
      const listed = load()
        .filter(entry => entry.clientId === String(params.clientId))
        .filter(entry => !query.get('kind') || entry.kind === query.get('kind'))
        .filter(entry => !number || (entry.pullRequest?.number === Number(number)
          && entry.pullRequest.repositoryId === query.get('repository')
          && entry.pullRequest.hostBaseUrl === query.get('host')
          && entry.pullRequest.provider === query.get('provider')))
        .filter(entry => !before || entry.lastMessageAt < before || (entry.lastMessageAt === before && entry.id < beforeId))
        .sort((left, right) => right.lastMessageAt.localeCompare(left.lastMessageAt) || right.id.localeCompare(left.id))
        .slice(0, Number(query.get('limit') ?? 50))
      return HttpResponse.json(listed.map(summaryOf))
    }),

    http.post(root, async ({ params, request }) => {
      const clientId = String(params.clientId)
      const availability = mockChatAvailability(request, clientId)
      if (!availability.available) return refused(availability.code === 'no_chat_model' || availability.code === 'scope_empty' ? 409 : 403, availability.code, availability.message ?? '')
      const body = await request.json() as { kind: 'general' | 'pullRequest'; pullRequest?: { provider: string; host: string; repository: string; number: number } }
      const now = new Date().toISOString()
      const conversation: StoredConversation = {
        id: crypto.randomUUID(),
        clientId,
        kind: body.kind,
        pullRequest: body.pullRequest
          ? { provider: body.pullRequest.provider, hostBaseUrl: body.pullRequest.host, repositoryId: body.pullRequest.repository, number: body.pullRequest.number }
          : null,
        title: null,
        createdAt: now,
        lastMessageAt: now,
        lastModelId: null,
        messages: [],
        turn: null,
        endedTurns: [],
      }
      writeState([...load(), conversation])
      return HttpResponse.json(summaryOf(conversation), { status: 201 })
    }),

    http.get(`${root}/:conversationId`, ({ params }) => {
      const conversation = find(load(), params)
      if (!conversation) return missing()
      return HttpResponse.json({ conversation: summaryOf(conversation), messages: conversation.messages.map(shownMessage) })
    }),

    http.patch(`${root}/:conversationId`, async ({ params, request }) => {
      const state = load()
      const conversation = find(state, params)
      if (!conversation) return missing()
      conversation.title = String((await request.json() as { title?: unknown }).title ?? '').replace(/\s+/g, ' ').trim()
      writeState(state)
      return HttpResponse.json(summaryOf(conversation))
    }),

    http.delete(`${root}/:conversationId`, ({ params }) => {
      const state = load()
      if (!find(state, params)) return missing()
      writeState(state.filter(entry => entry.id !== String(params.conversationId)))
      return new HttpResponse(null, { status: 204 })
    }),

    http.delete(`${root}/:conversationId/comments/:messageId`, ({ params }) => {
      const conversation = find(load(), params)
      if (!conversation) return missing()
      const messageId = String(params.messageId)
      if (!conversation.messages.some(entry => entry.id === messageId && entry.comment)) return missing()
      if (mockChatCommentState(messageId) === 'open') decideMockChatComment(messageId, 'discarded')
      return HttpResponse.json({ state: mockChatCommentState(messageId) })
    }),

    http.post(`${root}/:conversationId/messages`, async ({ params, request }) => {
      const availability = mockChatAvailability(request, String(params.clientId))
      if (!availability.available) return refused(409, availability.code, availability.message ?? '')
      const state = load()
      const conversation = find(state, params)
      if (!conversation) return missing()
      if (conversation.turn) {
        return refused(409, 'turn_running', 'The conversation has a running answer. Wait for the answer or stop it before you send the next message.')
      }

      const body = await request.json() as { text: string; modelId?: string | null; viewContext?: unknown; agentId?: string | null; skillId?: string | null }
      const agent = body.agentId ? mockMessageDefinition(conversation.clientId, 'agent', body.agentId) : null
      if (body.agentId && !agent) {
        return refused(409, 'agent_not_available', 'The selected agent is not available in this client any more. Select another agent and send the message again.')
      }
      const skill = body.skillId ? mockMessageDefinition(conversation.clientId, 'skill', body.skillId, body.agentId) : null
      if (body.skillId && !skill) {
        return refused(409, 'skill_not_available', 'The selected skill is not available in this client or not offered by the selected agent. Select another skill and send the message again.')
      }
      const turn: StoredTurn = { id: crypto.randomUUID(), startedAt: Date.now(), events: scriptOf(body.text, conversation.pullRequest), breaksOnce: /broken/i.test(body.text) }
      const question = message(turn, turn.startedAt, { role: 'user', text: body.text, viewContext: body.viewContext ?? null, agent, skill })
      conversation.messages.push(question)
      conversation.title ??= body.text.replace(/\s+/g, ' ').trim().slice(0, 60)
      conversation.lastMessageAt = new Date(turn.startedAt).toISOString()
      conversation.lastModelId = body.modelId ?? null
      conversation.lastAgentId = body.agentId ?? null
      conversation.turn = turn
      writeState(state)
      return HttpResponse.json(
        {
          turnId: turn.id,
          userMessageId: question.id,
          eventsUrl: `/clients/${conversation.clientId}/chat/conversations/${conversation.id}/turns/${turn.id}/events`,
        },
        { status: 202 },
      )
    }),

    http.post(`${root}/:conversationId/stop`, ({ params }) => {
      const state = load()
      const conversation = find(state, params)
      if (!conversation) return missing()
      const turn = conversation.turn
      if (!turn) return new HttpResponse(null, { status: 204 })
      const events = happened(turn)
      const written = events.findLast(event => event.type === 'text.delta')
      turn.events = [...events, {
        at: Date.now() - turn.startedAt, type: 'turn.stopped', data: { messageId: written?.data.messageId ?? crypto.randomUUID(), reason: 'user' },
      }]
      writeState(state)
      return HttpResponse.json({ turnId: turn.id }, { status: 202 })
    }),

    http.get(`${root}/:conversationId/turns/:turnId/events`, ({ params, request }) => {
      const conversation = find(readState(), params)
      const turnId = String(params.turnId)
      if (!conversation) return missing()
      if (!turnOf(conversation, turnId)) return refused(404, 'turn_not_found', 'The turn does not exist in this conversation.')
      const after = Number(request.headers.get('Last-Event-ID') ?? new URL(request.url).searchParams.get('after') ?? 0)
      return new HttpResponse(streamOf(conversation.clientId, conversation.id, turnId, after), {
        headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
      })
    }),
  ]
}
