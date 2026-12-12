// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it } from 'vitest'
import { applyTurnEvent, endNote, newLiveTurn, turnsOf } from '@/features/chat/chatTurns'
import type { ChatMessage } from '@/services/chatService'

function message(fields: Partial<ChatMessage>): ChatMessage {
  return {
    id: 'm', turnId: 't1', role: 'assistant', status: 'completed', text: null, toolName: null, toolSummary: null, toolOutcome: null, agent: null, skill: null,
    createdAt: '2026-12-10T08:00:00Z', usage: null, ...fields,
  } as ChatMessage
}

describe('turnsOf', () => {
  it('keeps the prepared comment with its step', () => {
    const comment = { kind: 'comment', text: 'Use a constant.', state: 'open' } as ChatMessage['comment']
    const [turn] = turnsOf([
      message({ id: '1', role: 'user', text: 'Prepare a comment.' }),
      message({ id: '2', role: 'tool', toolName: 'draft_pull_request_comment', toolOutcome: 'ok', comment }),
    ])
    expect(turn?.steps).toEqual([{ id: '2', kind: 'tool', text: 'draft_pull_request_comment', outcome: 'ok', comment }])
  })

  it('groups the tool calls and the texts before them as steps and the last text as the answer', () => {
    const turns = turnsOf([
      message({ id: '1', role: 'user', text: 'Which pull requests are open?', agent: 'Release manager', skill: 'Release notes' }),
      message({ id: '2', text: 'I read the list first.' }),
      message({ id: '3', role: 'tool', toolName: 'list_pull_requests', toolSummary: '2 pull requests', toolOutcome: 'ok' }),
      message({ id: '4' }),
      message({ id: '5', role: 'tool', toolName: 'get_pull_request', toolOutcome: 'refused' }),
      message({ id: '6', text: 'Two.' }),
      message({ id: '7', role: 'user', turnId: 't2', text: 'And closed?' }),
    ])
    expect(turns).toEqual([
      {
        id: 't1',
        question: 'Which pull requests are open?',
        setup: { agent: 'Release manager', skill: 'Release notes' },
        steps: [
          { id: '2', kind: 'text', text: 'I read the list first.', outcome: null },
          { id: '3', kind: 'tool', text: '2 pull requests', outcome: 'ok' },
          { id: '5', kind: 'tool', text: 'get_pull_request', outcome: 'refused' },
        ],
        answer: { text: 'Two.', status: 'completed' },
      },
      { id: 't2', question: 'And closed?', setup: { agent: null, skill: null }, steps: [], answer: null },
    ])
  })
})

describe('applyTurnEvent', () => {
  const run = (...events: [string, Record<string, unknown>][]) => events.reduce(
    (turn, [type, data], index) => applyTurnEvent(turn, { sequence: index + 1, type, data }), newLiveTurn('t1', 'Question', { agent: null, skill: null }))

  it('moves the text before a tool call to the steps and starts the answer again', () => {
    const turn = run(
      ['turn.started', {}],
      ['text.delta', { messageId: 'a', text: 'I read ' }],
      ['text.delta', { messageId: 'a', text: 'the list.' }],
      ['tool.started', { callId: 'c', summary: 'Listing pull requests' }],
      ['tool.completed', { callId: 'c', outcome: 'ok', summary: '2 pull requests' }],
      ['text.delta', { messageId: 'b', text: 'Two.' }],
    )
    expect(turn).toMatchObject({
      status: 'running',
      text: 'Two.',
      steps: [
        { kind: 'text', text: 'I read the list.' },
        { kind: 'tool', text: '2 pull requests', outcome: 'ok' },
      ],
    })
  })

  it('starts the text again when the model writes another message', () => {
    expect(run(['text.delta', { messageId: 'a', text: 'Half' }], ['text.delta', { messageId: 'b', text: 'Whole' }]).text).toBe('Whole')
  })

  it('drops the unfinished text after an interruption and keeps the completed steps', () => {
    const turn = run(
      ['tool.started', { callId: 'c', summary: 'Reading' }],
      ['tool.completed', { callId: 'c', outcome: 'ok', summary: 'Read' }],
      ['text.delta', { messageId: 'a', text: 'Half' }],
      ['turn.resumed', { discardedMessageId: 'a', resumeCount: 1 }],
      ['text.delta', { messageId: 'b', text: 'Whole' }],
    )
    expect(turn).toMatchObject({ text: 'Whole', steps: [{ text: 'Read', outcome: 'ok' }], notices: ['ProPR continued this answer after an interruption.'] })
  })

  it('drops the tool calls of the message that the model writes again', () => {
    const turn = run(
      ['tool.started', { messageId: 'a', callId: 'c1', summary: 'Reading' }],
      ['tool.completed', { messageId: 'a', callId: 'c1', outcome: 'ok', summary: 'Read' }],
      ['text.delta', { messageId: 'b', text: 'Next' }],
      ['tool.started', { messageId: 'b', callId: 'c2', summary: 'Reading more' }],
      ['turn.resumed', { discardedMessageId: 'b', resumeCount: 1 }],
    )
    expect(turn.steps.map(step => step.text)).toEqual(['Read'])
  })

  it('shows a repeated notice once and ignores unknown events', () => {
    const notice: [string, Record<string, unknown>] = ['notice', { message: 'The budget is nearly used up.' }]
    expect(run(notice, notice, ['something.new', { text: 'x' }])).toMatchObject({ notices: ['The budget is nearly used up.'], text: '' })
  })
})

describe('endNote', () => {
  it.each([
    ['turn.completed', { limit: 'tool_calls' }, /limit of tool calls/],
    ['turn.stopped', { reason: 'time' }, /longest duration/],
    ['turn.failed', { code: 'model_refused', message: 'The provider answered with HTTP status 403.' }, /HTTP status 403/],
  ])('explains the end of a turn with %s', (type, data, expected) => {
    expect(endNote({ sequence: 9, type, data })).toMatch(expected)
  })

  it('adds nothing to a turn that ended without a limit', () => {
    expect(endNote({ sequence: 9, type: 'turn.completed', data: { limit: null } })).toBeNull()
    expect(endNote({ sequence: 9, type: 'turn.stopped', data: { reason: 'user' } })).toBeNull()
  })
})
