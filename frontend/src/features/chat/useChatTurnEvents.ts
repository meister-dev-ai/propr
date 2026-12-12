// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { FINAL_EVENTS } from '@/features/chat/chatTurns'
import { readChatTurnEvents, type ChatTurnEvent } from '@/features/chat/chatStream'
import { ChatRequestError, openChatTurnEvents } from '@/services/chatService'

/** The reading of the events of one turn. */
export interface ChatTurnFollower {
  /** Ends the reading. The turn continues on the server. */
  close: () => void
}

export interface ChatTurnHandlers {
  onEvent: (event: ChatTurnEvent) => void
  /** Called once with the final event, or with null when ProPR refused the stream, for example after its deletion. */
  onEnd: (final: ChatTurnEvent | null) => void
  /** Called with true when the first new connection failed as well, and with false when a later one succeeds. */
  onReconnecting: (reconnecting: boolean) => void
}

/** The waiting times before the first new connections. Every further one waits as long as the last of them. */
const RECONNECT_DELAYS_MS = [1_000, 2_000, 5_000, 10_000]

/**
 * Reads the events of a turn from the first one, so the caller builds the steps and the text of a turn that already
 * runs. When the stream ends before the final event, it connects again and continues after the last received event.
 * Nothing is called after `close`.
 */
export function followChatTurn(eventsUrl: string, handlers: ChatTurnHandlers): ChatTurnFollower {
  const abort = new AbortController()
  const { signal } = abort
  let last = 0
  let attempts = 0
  let final: ChatTurnEvent | null = null

  /** Reads one connection to its end. Returns false when ProPR refused the stream or has no further event. */
  async function read(): Promise<boolean> {
    try {
      const stream = await openChatTurnEvents(eventsUrl, last, signal)
      if (signal.aborted) return true
      handlers.onReconnecting(false)
      if (!stream) return false
      await readChatTurnEvents(stream, event => {
        if (signal.aborted) return true
        if (event.sequence <= last) return false
        last = event.sequence
        attempts = 0
        if (FINAL_EVENTS.has(event.type)) final = event
        handlers.onEvent(event)
        return final !== null
      })
    } catch (error) {
      // A server error and a broken connection can pass. The other refusals stay the same for each new request.
      if (error instanceof ChatRequestError && error.status >= 400 && error.status < 500 && error.status !== 429) return false
    }
    return true
  }

  function wait(milliseconds: number): Promise<void> {
    return new Promise(resolve => {
      const timer = setTimeout(resolve, milliseconds)
      signal.addEventListener('abort', () => {
        clearTimeout(timer)
        resolve()
      }, { once: true })
    })
  }

  async function follow(): Promise<void> {
    while (!signal.aborted) {
      const accepted = await read()
      if (signal.aborted) return
      if (final || !accepted) {
        handlers.onEnd(final)
        return
      }

      if (attempts > 0) handlers.onReconnecting(true)
      await wait(RECONNECT_DELAYS_MS[Math.min(attempts, RECONNECT_DELAYS_MS.length - 1)]!)
      attempts += 1
    }
  }

  void follow()
  return { close: () => abort.abort() }
}
