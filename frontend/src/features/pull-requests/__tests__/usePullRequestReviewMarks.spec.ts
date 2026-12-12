// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import {
  REVIEW_MARK_SAVE_DELAY_MS,
  REVIEW_MARKS_PER_REQUEST,
  usePullRequestReviewMarks,
} from '@/features/pull-requests/usePullRequestReviewMarks'
import type { PullRequestReviewMarks } from '@/services/pullRequestViewService'

const getMarks = vi.fn()
const setMarks = vi.fn()

vi.mock('@/services/pullRequestViewService', () => ({
  getPullRequestReviewMarks: (...args: unknown[]) => getMarks(...args),
  setPullRequestReviewMarks: (...args: unknown[]) => setMarks(...args),
}))

const HEAD = 'a'.repeat(40)
const EARLIER = 'b'.repeat(40)
const identity = { provider: 'github' as const, host: 'https://github.com', repository: 'acme/shop', number: 42 }

function markList(overrides: Partial<PullRequestReviewMarks> = {}): PullRequestReviewMarks {
  return {
    lastMarkedHeadSha: EARLIER,
    liveFailure: null,
    liveFailureMessage: null,
    marks: [
      { filePath: 'src/cart.ts', headSha: EARLIER, status: 'outdated' },
      { filePath: 'src/pricing.ts', headSha: EARLIER, status: 'valid' },
    ],
    ...overrides,
  }
}

function create(head = ref<string | null>(HEAD)) {
  return usePullRequestReviewMarks({ clientId: 'client-a', identity, shownHead: () => head.value })
}

// The files of the requests, as path and mark.
function sentFiles(call: number): [string, boolean][] {
  const files = setMarks.mock.calls[call]![3] as { path: string; reviewed: boolean }[]
  return files.map((file) => [file.path, file.reviewed])
}

describe('usePullRequestReviewMarks', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    vi.useFakeTimers()
    getMarks.mockResolvedValue(markList())
    setMarks.mockResolvedValue(true)
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('reads the marks of the user and tells valid marks from outdated ones', async () => {
    const marks = create()
    expect(marks.canMark()).toBe(false)

    await marks.load()

    expect(getMarks).toHaveBeenCalledWith('client-a', identity)
    expect(marks.loaded.value).toBe(true)
    expect(marks.canMark()).toBe(true)
    expect(marks.isReviewed('src/pricing.ts')).toBe(true)
    expect(marks.isOutdated('src/pricing.ts')).toBe(false)
    expect(marks.isReviewed('src/cart.ts')).toBe(false)
    expect(marks.isOutdated('src/cart.ts')).toBe(true)
    expect(marks.isReviewed('src/discounts.ts')).toBe(false)
    expect(marks.lastMarkedHeadSha.value).toBe(EARLIER)
    expect(marks.compareError.value).toBe('')
  })

  it('reads no marks while the view shows no live files', async () => {
    const marks = create(ref<string | null>(null))

    await marks.load()
    marks.toggle(['src/cart.ts'], true)
    await vi.runAllTimersAsync()

    expect(getMarks).not.toHaveBeenCalled()
    expect(setMarks).not.toHaveBeenCalled()
    expect(marks.canMark()).toBe(false)
  })

  it('shows a mark at once and stores the marks of one moment in one request with the shown head commit', async () => {
    const marks = create()
    await marks.load()

    marks.toggle(['src/discounts.ts'], true)
    expect(marks.isReviewed('src/discounts.ts')).toBe(true)
    marks.toggle(['src/cart.ts'], true)
    marks.toggle(['src/pricing.ts'], false)
    expect(marks.isOutdated('src/cart.ts')).toBe(false)
    expect(marks.isReviewed('src/pricing.ts')).toBe(false)
    await vi.advanceTimersByTimeAsync(REVIEW_MARK_SAVE_DELAY_MS - 1)
    expect(setMarks).not.toHaveBeenCalled()

    await vi.advanceTimersByTimeAsync(1)

    expect(setMarks).toHaveBeenCalledTimes(1)
    expect(setMarks.mock.calls[0]!.slice(0, 3)).toEqual(['client-a', identity, HEAD])
    expect(sentFiles(0)).toEqual([['src/discounts.ts', true], ['src/cart.ts', true], ['src/pricing.ts', false]])
  })

  it('sends the marks made during a request with the next request', async () => {
    const marks = create()
    await marks.load()
    let finish: (value: boolean) => void = () => {}
    setMarks.mockImplementationOnce(() => new Promise<boolean>((resolve) => { finish = resolve }))

    marks.toggle(['src/discounts.ts'], true)
    await vi.advanceTimersByTimeAsync(REVIEW_MARK_SAVE_DELAY_MS)
    marks.toggle(['src/cart.ts'], true)
    await vi.advanceTimersByTimeAsync(REVIEW_MARK_SAVE_DELAY_MS)
    expect(setMarks).toHaveBeenCalledTimes(1)

    finish(true)
    await vi.runAllTimersAsync()

    expect(setMarks).toHaveBeenCalledTimes(2)
    expect(sentFiles(1)).toEqual([['src/cart.ts', true]])
  })

  it('stores more files than one request holds in requests one after the other', async () => {
    const marks = create()
    await marks.load()
    const paths = Array.from({ length: REVIEW_MARKS_PER_REQUEST + 1 }, (_, index) => `src/file-${index}.ts`)

    marks.toggle(paths, true)
    await marks.flush()

    expect(setMarks).toHaveBeenCalledTimes(2)
    expect(sentFiles(0)).toHaveLength(REVIEW_MARKS_PER_REQUEST)
    expect(sentFiles(1)).toEqual([[`src/file-${REVIEW_MARKS_PER_REQUEST}.ts`, true]])
  })

  it('returns the files of a failed request to their stored marks and stores them again on retry', async () => {
    const marks = create()
    await marks.load()
    setMarks.mockRejectedValueOnce(new Error('ProPR could not save your reviewed marks.'))

    marks.toggle(['src/discounts.ts', 'src/cart.ts'], true)
    marks.toggle(['src/pricing.ts'], false)
    await marks.flush()

    expect(marks.saveError.value).toBe('ProPR could not save your reviewed marks.')
    expect(marks.isReviewed('src/discounts.ts')).toBe(false)
    expect(marks.isOutdated('src/cart.ts')).toBe(true)
    expect(marks.isReviewed('src/pricing.ts')).toBe(true)

    marks.retrySave()
    expect(marks.saveError.value).toBe('')
    expect(marks.isReviewed('src/discounts.ts')).toBe(true)
    await marks.flush()

    expect(setMarks).toHaveBeenCalledTimes(2)
    expect(sentFiles(1)).toEqual(sentFiles(0))
    expect(marks.isReviewed('src/discounts.ts')).toBe(true)
    expect(marks.isReviewed('src/pricing.ts')).toBe(false)
  })

  it('keeps marking off after a failed read until a read succeeds', async () => {
    getMarks.mockRejectedValueOnce(new Error('ProPR could not load your reviewed marks.'))
    const marks = create()

    await marks.load()
    marks.toggle(['src/discounts.ts'], true)
    await vi.runAllTimersAsync()

    expect(marks.error.value).toBe('ProPR could not load your reviewed marks.')
    expect(marks.canMark()).toBe(false)
    expect(marks.isReviewed('src/discounts.ts')).toBe(false)
    expect(setMarks).not.toHaveBeenCalled()

    await marks.load()
    expect(marks.error.value).toBe('')
    expect(marks.canMark()).toBe(true)
  })

  it('keeps a mark that waits for its request when the marks are read again', async () => {
    const marks = create()
    await marks.load()

    marks.toggle(['src/discounts.ts'], true)
    await marks.load()

    expect(marks.isReviewed('src/discounts.ts')).toBe(true)
    await marks.flush()
    expect(sentFiles(0)).toEqual([['src/discounts.ts', true]])
  })

  it('gives the reason when ProPR could not compare marks at earlier head commits', async () => {
    getMarks.mockResolvedValue(markList({ liveFailure: 'throttled', liveFailureMessage: 'GitHub answered 429.' }))
    const marks = create()

    await marks.load()

    expect(marks.compareError.value).toBe('The provider limited the rate of requests. ProPR reads the pull request again on the next refresh. GitHub answered 429.')
  })
})
