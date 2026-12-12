// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { ChatMessage, ChatMessageStatus, ChatPreparedComment, ChatToolOutcome } from '@/services/chatService'
import type { ChatTurnEvent } from '@/features/chat/chatStream'

/** A step of a turn: a tool call, or a text that the model wrote before a tool call. */
export interface ChatStep {
  id: string
  /** The message of the model that holds the text or asked for the tool call. */
  messageId?: string
  kind: 'tool' | 'text'
  text: string
  /** How the tool call ended, or null while it runs and for a text. */
  outcome: ChatToolOutcome | null
  /** The comment that the step prepared. A running turn shows it after its end, when the stored messages replace the events. */
  comment?: ChatPreparedComment
}

/** The names of the agent and the skill that the user selected for a message. Null stands for the agent "General" and for no skill. */
export interface ChatTurnSetup {
  agent: string | null
  skill: string | null
}

/** A message of the user with the steps and the answer of its turn, as the panel shows it. */
export interface ChatTurnView {
  id: string
  question: string
  setup: ChatTurnSetup
  steps: ChatStep[]
  answer: { text: string; status: ChatMessageStatus | 'queued' | 'running'; errorCode?: string | null } | null
}

/** Groups the stored messages of a conversation into turns. */
export function turnsOf(messages: readonly ChatMessage[]): ChatTurnView[] {
  const turns: ChatTurnView[] = []
  messages.forEach((message, index) => {
    if (message.role === 'user') {
      turns.push({ id: message.turnId ?? message.id, question: message.text ?? '', setup: { agent: message.agent, skill: message.skill }, steps: [], answer: null })
      return
    }

    const turn = turns.at(-1)
    if (!turn) return
    if (message.role === 'tool') {
      turn.steps.push({ id: message.id, kind: 'tool', text: message.toolSummary ?? message.toolName ?? '', outcome: message.toolOutcome, ...(message.comment && { comment: message.comment }) })
    } else if (messages[index + 1]?.role === 'tool') {
      // The model can write a text before it calls tools. The text belongs to the steps, because the answer follows.
      if (message.text) turn.steps.push({ id: message.id, kind: 'text', text: message.text, outcome: null })
    } else {
      turn.answer = { text: message.text ?? '', status: message.status, errorCode: message.errorCode }
    }
  })
  return turns
}

/** The turn that the panel follows, as its events describe it until the stored messages replace it. */
export interface ChatLiveTurn {
  id: string
  question: string
  setup: ChatTurnSetup
  status: 'queued' | 'running' | 'ended'
  steps: ChatStep[]
  /** The message that the model writes, and its text so far. */
  messageId: string | null
  text: string
  /** The conditions that ProPR reported without ending the turn. */
  notices: string[]
}

export function newLiveTurn(id: string, question: string, setup: ChatTurnSetup): ChatLiveTurn {
  return { id, question, setup, status: 'queued', steps: [], messageId: null, text: '', notices: [] }
}

/** The events after which the stream of a turn holds nothing more. */
export const FINAL_EVENTS: ReadonlySet<string> = new Set(['turn.completed', 'turn.stopped', 'turn.failed'])

const stringOf = (value: unknown): string => (typeof value === 'string' ? value : '')

const RESUMED_NOTICE = 'ProPR continued this answer after an interruption.'

/** Returns the turn after the event. An event of an unknown type changes nothing. */
export function applyTurnEvent(turn: ChatLiveTurn, event: ChatTurnEvent): ChatLiveTurn {
  const { data } = event
  switch (event.type) {
    case 'turn.started':
      return { ...turn, status: 'running' }
    case 'text.delta': {
      const messageId = stringOf(data.messageId)
      return { ...turn, status: 'running', messageId, text: (messageId === turn.messageId ? turn.text : '') + stringOf(data.text) }
    }
    case 'tool.started': {
      const messageId = stringOf(data.messageId)
      const written: ChatStep[] = turn.text ? [{ id: messageId, messageId, kind: 'text', text: turn.text, outcome: null }] : []
      const step: ChatStep = { id: stringOf(data.callId), messageId, kind: 'tool', text: stringOf(data.summary), outcome: null }
      return { ...turn, status: 'running', steps: [...turn.steps, ...written, step], messageId: null, text: '' }
    }
    case 'tool.completed': {
      const outcome = data.outcome === 'ok' || data.outcome === 'refused' ? data.outcome : 'failed'
      return {
        ...turn,
        steps: turn.steps.map(step => (step.id === data.callId ? { ...step, text: stringOf(data.summary) || step.text, outcome } : step)),
      }
    }
    case 'turn.resumed': {
      // The model writes the discarded message again, so its text and its tool calls go. The stored steps stay.
      const discarded = data.discardedMessageId === turn.messageId ? { messageId: null, text: '' } : {}
      const steps = turn.steps.filter(step => step.messageId !== data.discardedMessageId)
      const notices = turn.notices.includes(RESUMED_NOTICE) ? turn.notices : [...turn.notices, RESUMED_NOTICE]
      return { ...turn, ...discarded, steps, status: 'running', notices }
    }
    case 'notice': {
      const message = stringOf(data.message)
      return message && !turn.notices.includes(message) ? { ...turn, notices: [...turn.notices, message] } : turn
    }
    default:
      return FINAL_EVENTS.has(event.type) ? { ...turn, status: 'ended' } : turn
  }
}

const LIMIT_NOTES: Record<string, string> = {
  output: 'The answer reached the most characters that ProPR stores, so its end is missing.',
  tool_calls: 'The turn reached the limit of tool calls, so the model answered from the results that it had.',
  model_calls: 'The turn reached the limit of model calls, so the model answered from the results that it had.',
  input_tokens: 'The turn reached the limit of input tokens, so the model answered from the results that it had.',
  time: 'The turn reached its longest duration, so ProPR stopped the answer.',
}

// The stored answer of a failed turn holds the code alone. The final event holds the complete message.
const FAILURES: Record<string, string> = {
  model_refused: 'The provider of the model refused the call.',
  model_unavailable: 'The provider of the model did not answer. Send the message again later.',
  model_not_allowed: 'The model of the message is not available for the chat any more.',
  budget_exhausted: 'The monthly budget of the client or the tenant is used up.',
  execution_stopped: 'The execution authority of this installation stopped the answer.',
  instance_lost: 'The answer was interrupted several times. Send the message again.',
  chat_role: 'Your role in the client does not allow the chat any more.',
}

/** Why the answer of a failed turn is missing. */
export function failureText(code: string | null | undefined): string {
  return FAILURES[code ?? ''] ?? 'ProPR could not answer the message.'
}

/** What the final event of a turn adds to the stored answer, or null. */
export function endNote(event: ChatTurnEvent): string | null {
  if (event.type === 'turn.failed') return stringOf(event.data.message) || null
  const limit = event.type === 'turn.completed' ? event.data.limit : event.type === 'turn.stopped' ? event.data.reason : null
  return typeof limit === 'string' ? LIMIT_NOTES[limit] ?? null : null
}
