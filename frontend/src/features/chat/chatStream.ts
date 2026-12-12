// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/** An event of a turn as the stream carries it. The fields of `data` depend on the type. */
export interface ChatTurnEvent {
  sequence: number
  type: string
  data: Record<string, unknown>
}

/**
 * Reads server-sent events from text that arrives in pieces. A piece can end inside a line, so the parser keeps the
 * unfinished line until the next piece. A line that starts with a colon is a comment, such as the keep-alive of ProPR.
 */
export class ChatEventParser {
  private rest = ''
  private id = ''
  private type = ''
  private data: string[] = []

  /** Returns the events that the piece completes. */
  push(piece: string): ChatTurnEvent[] {
    const lines = (this.rest + piece).split('\n')
    this.rest = lines.pop() ?? ''
    return lines.flatMap(line => this.readLine(line.endsWith('\r') ? line.slice(0, -1) : line) ?? [])
  }

  private readLine(line: string): ChatTurnEvent | null {
    if (line === '') return this.finish()
    const colon = line.indexOf(':')
    const field = colon < 0 ? line : line.slice(0, colon)
    const value = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '')
    if (field === 'id') this.id = value
    if (field === 'event') this.type = value
    if (field === 'data') this.data.push(value)
    return null
  }

  private finish(): ChatTurnEvent | null {
    const event = this.data.length > 0 ? { sequence: Number(this.id), type: this.type, data: objectOf(this.data.join('\n')) } : null
    this.type = ''
    this.data = []
    return event
  }
}

function objectOf(json: string): Record<string, unknown> {
  try {
    const value: unknown = JSON.parse(json)
    return value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : {}
  } catch {
    return {}
  }
}

/**
 * Passes each event of a stream on until the stream ends or `onEvent` returns true. After the last event of a turn, the
 * connection can stay open without a further byte, so the reader does not wait for its end.
 */
export async function readChatTurnEvents(stream: ReadableStream<Uint8Array>, onEvent: (event: ChatTurnEvent) => boolean): Promise<void> {
  const parser = new ChatEventParser()
  const decoder = new TextDecoder()
  const reader = stream.getReader()
  for (;;) {
    const { done, value } = await reader.read()
    if (done) return
    if (parser.push(decoder.decode(value, { stream: true })).some(onEvent)) {
      reader.cancel().catch(() => undefined)
      return
    }
  }
}
