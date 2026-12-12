// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ChatTurnEvent } from '@/features/chat/chatStream'
import { followChatTurn, type ChatTurnFollower } from '@/features/chat/useChatTurnEvents'
import { ChatRequestError } from '@/services/chatService'
import type * as ChatService from '@/services/chatService'

const openEvents = vi.hoisted(() => vi.fn())
vi.mock('@/services/chatService', async importOriginal => ({ ...await importOriginal<typeof ChatService>(), openChatTurnEvents: openEvents }))

// A connection that sends the events with these numbers and ends. The type of the last event is the given one.
function connection(numbers: number[], lastType = 'text.delta') {
  const text = numbers.map((number, index) => `id: ${number}\nevent: ${index === numbers.length - 1 ? lastType : 'text.delta'}\ndata: {}\n\n`).join('')
  return new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(new TextEncoder().encode(text))
      controller.close()
    },
  })
}

describe('followChatTurn', () => {
  const events: number[] = []
  const reconnecting: boolean[] = []
  const ends: (ChatTurnEvent | null)[] = []
  let follower: ChatTurnFollower

  function follow() {
    follower = followChatTurn('/events', {
      onEvent: event => events.push(event.sequence), onEnd: final => ends.push(final), onReconnecting: value => reconnecting.push(value),
    })
  }
  const connections = () => openEvents.mock.calls.map(call => call[1] as number)

  beforeEach(() => {
    vi.useFakeTimers()
    openEvents.mockReset()
    events.length = reconnecting.length = ends.length = 0
  })
  afterEach(() => {
    follower.close()
    vi.useRealTimers()
  })

  it('connects again after the last received event and passes each event on once', async () => {
    openEvents.mockResolvedValueOnce(connection([1, 2])).mockResolvedValueOnce(connection([2, 3], 'turn.completed'))
    follow()
    await vi.advanceTimersByTimeAsync(999)
    expect(connections()).toEqual([0])
    await vi.advanceTimersByTimeAsync(1)
    expect(connections()).toEqual([0, 2])
    expect(events).toEqual([1, 2, 3])
    expect(ends).toEqual([expect.objectContaining({ sequence: 3, type: 'turn.completed' })])
    expect(reconnecting).not.toContain(true)

    await vi.advanceTimersByTimeAsync(60_000)
    expect(openEvents).toHaveBeenCalledTimes(2)
  })

  // A proxy can keep the connection open after the last event.
  it('ends with the final event without waiting for the end of the connection', async () => {
    const cancelled = vi.fn()
    openEvents.mockResolvedValueOnce(new ReadableStream<Uint8Array>({
      start: controller => controller.enqueue(new TextEncoder().encode('id: 1\nevent: turn.completed\ndata: {}\n\nid: 2\nevent: text.delta\ndata: {}\n\n')),
      cancel: cancelled,
    }))
    follow()
    await vi.advanceTimersByTimeAsync(0)
    expect(ends).toEqual([expect.objectContaining({ type: 'turn.completed' })])
    expect(events).toEqual([1])
    expect(cancelled).toHaveBeenCalled()
  })

  it('waits 1, 2, 5 and then 10 seconds, and reports the reconnection from the second attempt', async () => {
    openEvents.mockRejectedValue(new TypeError('Failed to fetch'))
    follow()
    const attempts: number[] = []
    let count = 0
    for (let second = 0; second <= 40; second++) {
      await vi.advanceTimersByTimeAsync(second === 0 ? 0 : 1_000)
      if (openEvents.mock.calls.length > count) attempts.push(second)
      count = openEvents.mock.calls.length
      if (second === 0) expect(reconnecting).toEqual([])
      if (second === 1) expect(reconnecting).toEqual([true])
    }
    expect(attempts).toEqual([0, 1, 3, 8, 18, 28, 38])

    openEvents.mockResolvedValueOnce(connection([1], 'turn.completed'))
    await vi.advanceTimersByTimeAsync(10_000)
    expect(reconnecting.at(-1)).toBe(false)
    expect(ends).toHaveLength(1)
  })

  it('starts with the short waiting time again after a connection that brought an event', async () => {
    openEvents.mockRejectedValueOnce(new TypeError()).mockRejectedValueOnce(new TypeError()).mockResolvedValueOnce(connection([1]))
      .mockResolvedValue(connection([2], 'turn.completed'))
    follow()
    await vi.advanceTimersByTimeAsync(3_000)
    expect(events).toEqual([1])
    await vi.advanceTimersByTimeAsync(1_000)
    expect(events).toEqual([1, 2])
  })

  it.each([403, 404])('ends without a final event when ProPR refuses the stream with %i', async (status) => {
    openEvents.mockRejectedValue(new ChatRequestError('Refused.', status, null))
    follow()
    await vi.advanceTimersByTimeAsync(60_000)
    expect(openEvents).toHaveBeenCalledTimes(1)
    expect(ends).toEqual([null])
  })

  it('ends when the turn has no further event', async () => {
    openEvents.mockResolvedValue(null)
    follow()
    await vi.advanceTimersByTimeAsync(60_000)
    expect(openEvents).toHaveBeenCalledTimes(1)
    expect(ends).toEqual([null])
  })

  it('connects again after a server error', async () => {
    openEvents.mockRejectedValueOnce(new ChatRequestError('Unavailable.', 503, null)).mockResolvedValueOnce(connection([1], 'turn.completed'))
    follow()
    await vi.advanceTimersByTimeAsync(1_000)
    expect(events).toEqual([1])
    expect(ends).toHaveLength(1)
  })

  it('calls nothing after it was closed while it waits', async () => {
    openEvents.mockResolvedValueOnce(connection([1]))
    follow()
    await vi.advanceTimersByTimeAsync(500)
    follower.close()
    await vi.advanceTimersByTimeAsync(60_000)
    expect(openEvents).toHaveBeenCalledTimes(1)
    expect(ends).toEqual([])
  })
})
