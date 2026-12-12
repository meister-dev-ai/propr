// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { effectScope, nextTick, ref, type EffectScope } from 'vue'
import type { JobStatus, PullRequestHubItem } from '@/services/pullRequestHubService'
import { ROW_MESSAGE_DURATION_MS, usePullRequestRowMessages } from '@/features/pull-requests/usePullRequestRowMessages'

const KEY = 'forgejo|https://git.example.com|7|42'

function item(status: JobStatus | null, key = KEY): PullRequestHubItem {
  const latestReview = status === null
    ? null
    : { jobId: 'job-1', clientId: 'client-a', status, submittedAt: '2026-12-04T10:05:00Z', headSha: 'a1' }
  return {
    key,
    clients: [{
      clientId: 'client-a',
      clientName: 'Alpha',
      role: null,
      providerScopePath: 'https://git.example.com',
      providerProjectKey: 'acme',
      repositoryId: '7',
      latestReview,
      automaticReviewsSuppressed: false,
    }],
    latestReview,
  } as unknown as PullRequestHubItem
}

describe('usePullRequestRowMessages', () => {
  let scope: EffectScope

  beforeEach(() => {
    vi.useFakeTimers()
    scope = effectScope()
  })

  afterEach(() => {
    scope.stop()
    vi.useRealTimers()
  })

  function setup(initial: PullRequestHubItem[]) {
    const items = ref(initial)
    const messages = scope.run(() => usePullRequestRowMessages(items))!
    return { items, messages }
  }

  it('removes the message of a successful action after the display time', async () => {
    const { messages } = setup([item(null)])
    messages.set(KEY, { text: 'Review queued.', isError: false, clientId: 'client-a' })

    vi.advanceTimersByTime(ROW_MESSAGE_DURATION_MS - 1)
    expect(messages.messageOf(KEY)?.text).toBe('Review queued.')
    vi.advanceTimersByTime(1)
    expect(messages.messageOf(KEY)).toBeNull()
  })

  // The read after the start reports the queued review, which the message describes. The message disappears when a
  // later read reports that the review runs.
  it('removes the message of a successful action when a later read reports another review status', async () => {
    const { items, messages } = setup([item(null)])
    messages.set(KEY, { text: 'Review queued.', isError: false, clientId: 'client-a' })

    items.value = [item('pending')]
    await nextTick()
    expect(messages.messageOf(KEY)?.text).toBe('Review queued.')
    items.value = [item('pending')]
    await nextTick()
    expect(messages.messageOf(KEY)?.text).toBe('Review queued.')

    items.value = [item('processing')]
    await nextTick()
    expect(messages.messageOf(KEY)).toBeNull()
  })

  it('keeps an error after the display time and after a change of the review status', async () => {
    const { items, messages } = setup([item(null)])
    messages.set(KEY, { text: 'This client may not review the pull request.', isError: true, clientId: 'client-a' })

    vi.advanceTimersByTime(ROW_MESSAGE_DURATION_MS * 3)
    items.value = [item('pending')]
    await nextTick()
    items.value = [item('processing')]
    await nextTick()

    expect(messages.messageOf(KEY)?.isError).toBe(true)
    messages.set(KEY, null)
    expect(messages.messageOf(KEY)).toBeNull()
  })

  it('removes the message of a row that the list no longer contains', async () => {
    const { items, messages } = setup([item(null)])
    messages.set(KEY, { text: 'This client may not review the pull request.', isError: true, clientId: 'client-a' })

    items.value = [item(null, 'forgejo|https://git.example.com|7|43')]
    await nextTick()

    expect(messages.messageOf(KEY)).toBeNull()
  })
})
