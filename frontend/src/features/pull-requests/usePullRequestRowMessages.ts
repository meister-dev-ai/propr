// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { onScopeDispose, ref, watch, type Ref } from 'vue'
import type { PullRequestHubItem } from '@/services/pullRequestHubService'

/** The result of a start or a stop in one row of the pull request list. */
export interface PullRequestRowMessage {
  text: string
  isError: boolean
  /** The client whose review the action started or stopped, or null when the action reached no client. */
  clientId: string | null
}

interface StoredMessage extends PullRequestRowMessage {
  /**
   * The latest review of the client in the first list read after the action, or undefined until that read. The action
   * itself changes the review, so the review that the next read reports is the state the message describes.
   */
  review?: string
}

/** A message of a successful action disappears after this time, or earlier when the review of its client changes. */
export const ROW_MESSAGE_DURATION_MS = 8000

function reviewOf(item: PullRequestHubItem, clientId: string | null): string {
  const review = clientId === null
    ? item.latestReview
    : item.clients.find((client) => client.clientId === clientId)?.latestReview ?? null
  return review ? `${review.jobId}|${review.status}` : 'none'
}

/**
 * Keeps the messages of the row actions of the pull request list, by the key of the row. A message of a successful
 * action disappears after {@link ROW_MESSAGE_DURATION_MS}, or earlier when a later read of the list reports another
 * latest review for its client. An error stays until the next action in the row replaces it. A message of a row that
 * the list no longer contains is removed.
 */
export function usePullRequestRowMessages(items: Ref<PullRequestHubItem[]>) {
  const messages = ref(new Map<string, StoredMessage>())
  const timers = new Map<string, ReturnType<typeof setTimeout>>()

  function clear(key: string) {
    const timer = timers.get(key)
    if (timer) clearTimeout(timer)
    timers.delete(key)
    messages.value.delete(key)
  }

  function set(key: string, message: PullRequestRowMessage | null) {
    clear(key)
    if (message === null) return
    messages.value.set(key, { ...message })
    if (!message.isError) {
      timers.set(key, setTimeout(() => clear(key), ROW_MESSAGE_DURATION_MS))
    }
  }

  function messageOf(key: string): PullRequestRowMessage | null {
    return messages.value.get(key) ?? null
  }

  watch(items, (current) => {
    const byKey = new Map(current.map((item) => [item.key, item]))
    for (const [key, message] of [...messages.value]) {
      const item = byKey.get(key)
      if (!item) {
        clear(key)
        continue
      }
      if (message.isError) continue
      const review = reviewOf(item, message.clientId)
      if (message.review === undefined) {
        message.review = review
      } else if (message.review !== review) {
        clear(key)
      }
    }
  })

  onScopeDispose(() => {
    for (const timer of timers.values()) clearTimeout(timer)
    timers.clear()
  })

  return { messageOf, set }
}
