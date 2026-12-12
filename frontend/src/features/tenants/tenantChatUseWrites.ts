// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/**
 * The writes of the chat permission of tenant connections, kept outside the section that starts them. The tenant page
 * unmounts the Compliance section when the administrator opens another section, so a write can finish after a new
 * section has read the connections. The new section takes the result of the write from here.
 */

/** The result of a write: the permission that ProPR stores, or null when ProPR confirmed neither the write nor a read. */
export interface ChatUseWriteResult {
  allowed: boolean | null
  /** The error of the write, or null after a confirmed write. */
  error: unknown
}

export interface ChatUseWrite {
  done: Promise<ChatUseWriteResult>
  /** The result once the write has finished, or null while it runs. */
  result: ChatUseWriteResult | null
  /** The tick at which the write finished. A read that started before this tick does not contain the result. */
  finishedAt: number
}

let clock = 0
const writes = new Map<string, ChatUseWrite>()

function keyOf(tenantId: string, connectionId: string): string {
  return `${tenantId}\n${connectionId}`
}

/** The current tick. A section takes it before it reads the connections. */
export function chatUseTick(): number {
  return ++clock
}

/** Starts a write and keeps it until a later write of the same connection replaces it. */
export function startChatUseWrite(tenantId: string, connectionId: string, run: () => Promise<ChatUseWriteResult>): ChatUseWrite {
  const write: ChatUseWrite = {
    result: null,
    finishedAt: Number.MAX_SAFE_INTEGER,
    done: Promise.resolve({ allowed: null, error: null }),
  }
  write.done = run().then((result) => {
    write.result = result
    write.finishedAt = ++clock
    return result
  })
  writes.set(keyOf(tenantId, connectionId), write)
  return write
}

/** The last write of a connection, or undefined when no section of this page load has written it. */
export function chatUseWriteOf(tenantId: string, connectionId: string): ChatUseWrite | undefined {
  return writes.get(keyOf(tenantId, connectionId))
}

/** Forgets every write. The tests of the section call it between cases. */
export function resetChatUseWrites(): void {
  writes.clear()
}
