// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it } from 'vitest'
import { ChatEventParser, readChatTurnEvents, type ChatTurnEvent } from '@/features/chat/chatStream'

const STREAM = 'id: 1\nevent: turn.queued\ndata: {}\n\n: keep-alive\n\nid: 2\nevent: text.delta\ndata: {"messageId":"m","text":"Größe ✓"}\n\n'
const EVENTS = [
  { sequence: 1, type: 'turn.queued', data: {} },
  { sequence: 2, type: 'text.delta', data: { messageId: 'm', text: 'Größe ✓' } },
]

describe('ChatEventParser', () => {
  it('returns each event with the piece that completes it', () => {
    const parser = new ChatEventParser()
    expect([...STREAM].flatMap(letter => parser.push(letter))).toEqual(EVENTS)
  })

  it('reads lines that end with a carriage return and skips an event without data', () => {
    expect(new ChatEventParser().push('event: ping\r\n\r\nid: 2\r\nevent: turn.started\r\ndata: {}\r\n\r\n'))
      .toEqual([{ sequence: 2, type: 'turn.started', data: {} }])
  })

  it('passes an event with unreadable data on without fields', () => {
    expect(new ChatEventParser().push('id: 3\nevent: notice\ndata: {broken\n\n')).toEqual([{ sequence: 3, type: 'notice', data: {} }])
  })
})

describe('readChatTurnEvents', () => {
  it('joins characters whose bytes arrive in two pieces', async () => {
    const bytes = new TextEncoder().encode(STREAM)
    const events: ChatTurnEvent[] = []
    await readChatTurnEvents(new ReadableStream({
      start(controller) {
        bytes.forEach(byte => controller.enqueue(Uint8Array.of(byte)))
        controller.close()
      },
    }), event => {
      events.push(event)
      return false
    })
    expect(events).toEqual(EVENTS)
  })
})
