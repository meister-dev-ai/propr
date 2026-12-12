// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, ref } from 'vue'
import { POSTING_READ_MS, usePullRequestReviewDrafts, type UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import type { PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'

const api = vi.hoisted(() => ({ list: vi.fn(), change: vi.fn(), remove: vi.fn(), discard: vi.fn(), post: vi.fn(), submit: vi.fn() }))

vi.mock('@/services/pullRequestReviewDraftsService', () => ({
  listPullRequestReviewDrafts: api.list,
  changePullRequestReviewDraft: api.change,
  deletePullRequestReviewDraft: api.remove,
  discardPullRequestReview: api.discard,
  postPullRequestReviewDraft: api.post,
  submitPullRequestReview: api.submit,
}))

const identity = { provider: 'azureDevOps' as const, host: 'https://dev.azure.com', repository: 'repo-propr', number: 1187 }

function draft(id: string, overrides: Partial<PullRequestReviewDraft> = {}): PullRequestReviewDraft {
  return { id, kind: 'comment', state: 'in_review', text: `Text ${id}`, threadKey: null, status: null, anchor: null, refusalCode: null, refusalMessage: null, ...overrides }
}

const written = { written: true as const, commentId: '9', threadKey: '17' }
const refusal = (code: string) => ({ written: false as const, code, message: `Refused: ${code}`, retryAfterSeconds: null, providerStatus: null })

function setup() {
  const clientId = ref('client-a')
  const enabled = ref(true)
  const onPosted = vi.fn()
  const onRefused = vi.fn()
  let review!: UsePullRequestReviewDrafts
  const wrapper = mount(defineComponent({
    setup() {
      review = usePullRequestReviewDrafts({ target: () => ({ clientId: clientId.value, identity }), enabled: () => enabled.value, onPosted, onRefused })
      return () => null
    },
  }))
  return { wrapper, review, clientId, enabled, onPosted, onRefused }
}

describe('usePullRequestReviewDrafts', () => {
  beforeEach(() => {
    vi.resetAllMocks()
    api.list.mockResolvedValue([draft('a'), draft('b', { kind: 'reply', threadKey: '17' })])
  })

  afterEach(() => vi.useRealTimers())

  it('reads the drafts per client and shows none of the earlier client', async () => {
    const { review, clientId } = setup()
    await flushPromises()
    expect(review.active.value).toBe(true)
    expect(review.ofThread('17').map(({ id }) => id)).toEqual(['b'])
    expect(review.ofThread(null)).toEqual([])

    api.list.mockResolvedValue([])
    clientId.value = 'client-b'
    await flushPromises()
    expect(api.list).toHaveBeenLastCalledWith('client-b', identity)
    expect(review.active.value).toBe(false)
  })

  it('submits the drafts, reports the posted ones and returns true for an empty review', async () => {
    const { review, onPosted, onRefused } = setup()
    await flushPromises()
    api.submit.mockResolvedValue({ results: [{ draftId: 'a', result: written }, { draftId: 'b', result: written }], drafts: [] })
    review.openSubmit()

    expect(await review.submit()).toBe(true)

    expect(api.submit).toHaveBeenCalledExactlyOnceWith('client-a', identity, ['a', 'b'])
    expect(onPosted).toHaveBeenCalledExactlyOnceWith([
      { draft: expect.objectContaining({ id: 'a' }), written },
      { draft: expect.objectContaining({ id: 'b' }), written },
    ])
    expect(onRefused).not.toHaveBeenCalled()
    expect(review.submitOpen.value).toBe(false)
    expect(review.active.value).toBe(false)
  })

  it('keeps the dialog open with the refused drafts and returns false', async () => {
    const { review, onPosted, onRefused } = setup()
    await flushPromises()
    const left = draft('b', { refusalCode: 'throttled', refusalMessage: 'Wait.' })
    api.submit.mockResolvedValue({ results: [{ draftId: 'a', result: written }, { draftId: 'b', result: refusal('throttled') }], drafts: [left] })
    review.openSubmit()

    expect(await review.submit()).toBe(false)

    expect(review.submitOpen.value).toBe(true)
    expect(review.drafts.value).toEqual([left])
    expect(review.notice.value).toBe('ProPR posted 1 comment. 1 comment stays in your review.')
    expect(onPosted).toHaveBeenCalledOnce()
    expect(onRefused).toHaveBeenCalledExactlyOnceWith(refusal('throttled'))
  })

  it('keeps every draft when ProPR refuses the whole review', async () => {
    const { review, onPosted } = setup()
    await flushPromises()
    api.submit.mockResolvedValue(refusal('license_required'))

    expect(await review.submit()).toBe(false)

    expect(review.drafts.value).toHaveLength(2)
    expect(review.notice.value).toBe('Refused: license_required')
    expect(onPosted).not.toHaveBeenCalled()
  })

  it('runs one request at a time and drops the answer for an earlier client', async () => {
    const { review, clientId, onPosted } = setup()
    await flushPromises()
    let answer!: (value: unknown) => void
    api.post.mockReturnValue(new Promise((resolve) => { answer = resolve }))
    const posting = review.post('a')
    await review.remove('b')
    expect(api.remove).not.toHaveBeenCalled()

    api.list.mockResolvedValue([draft('c')])
    clientId.value = 'client-b'
    await flushPromises()
    answer(written)
    await posting

    expect(onPosted).not.toHaveBeenCalled()
    expect(review.drafts.value.map(({ id }) => id)).toEqual(['c'])
    expect(review.running.value).toBeNull()
  })

  it.each([
    ['remove', (review: UsePullRequestReviewDrafts) => review.remove('a')],
    ['discard', (review: UsePullRequestReviewDrafts) => review.confirmDiscard()],
  ] as const)('keeps the review of the new client when a %s of the earlier one ends late', async (name, start) => {
    const { review, clientId } = setup()
    await flushPromises()
    let answer!: () => void
    api[name].mockReturnValue(new Promise<void>((resolve) => { answer = resolve }))
    const changing = start(review)

    let list!: (value: unknown) => void
    api.list.mockReturnValue(new Promise((resolve) => { list = resolve }))
    clientId.value = 'client-b'
    await flushPromises()
    answer()
    await changing
    list([draft('c')])
    await flushPromises()

    expect(review.drafts.value.map(({ id }) => id)).toEqual(['c'])
  })

  it('casts no vote when the view shows another client after the conversation was read', async () => {
    const { review, clientId, onPosted } = setup()
    await flushPromises()
    api.submit.mockResolvedValue({ results: [{ draftId: 'a', result: written }], drafts: [] })
    onPosted.mockImplementation(() => { clientId.value = 'client-b' })
    expect(await review.submit()).toBe(false)
  })

  it('reads the conversation again when a submission fails, because some drafts can be posted', async () => {
    const { review, onPosted } = setup()
    await flushPromises()
    api.submit.mockRejectedValue(new Error('No answer.'))
    expect(await review.submit()).toBe(false)
    expect(onPosted).toHaveBeenCalledExactlyOnceWith([])
    expect(review.notice.value).toBe('No answer.')
    expect(api.list).toHaveBeenCalledTimes(2)
  })

  it('reads the stored drafts when the user adds one before the first list arrived', async () => {
    api.list.mockReturnValueOnce(new Promise(() => {})).mockResolvedValueOnce([draft('a'), draft('new')])
    const { review } = setup()
    review.added(draft('new'))
    await flushPromises()
    expect(review.drafts.value.map(({ id }) => id)).toEqual(['a', 'new'])
  })

  it('shows a draft that was added while the review was submitted', async () => {
    const { review } = setup()
    await flushPromises()
    let answer!: (value: unknown) => void
    api.submit.mockReturnValue(new Promise((resolve) => { answer = resolve }))
    api.list.mockResolvedValue([draft('new')])
    const submitting = review.submit()
    review.added(draft('new'))
    answer({ results: [{ draftId: 'a', result: written }, { draftId: 'b', result: written }], drafts: [] })
    await submitting
    await flushPromises()
    expect(review.drafts.value.map(({ id }) => id)).toEqual(['new'])
  })

  it('shows a draft of the chat that arrives while the view saves another one', async () => {
    const { review } = setup()
    await flushPromises()
    let answer!: (value: unknown) => void
    api.change.mockReturnValue(new Promise((resolve) => { answer = resolve }))
    const saving = review.save('a', 'Changed.')
    api.list.mockResolvedValue([draft('a'), draft('b'), draft('chat')])
    review.refresh()
    expect(api.list).toHaveBeenCalledTimes(1)
    answer(draft('a'))
    await saving
    await flushPromises()
    expect(review.drafts.value.map(({ id }) => id)).toEqual(['a', 'b', 'chat'])
  })

  it('submits nothing and posts no draft while its text is open in an editor', async () => {
    const { review } = setup()
    await flushPromises()
    review.setEditing('a', true)
    review.setEditing('a', true)
    review.setEditing('a', false)
    expect(await review.submit()).toBe(false)
    await review.post('a')
    expect(api.submit).not.toHaveBeenCalled()
    expect(api.post).not.toHaveBeenCalled()

    review.setEditing('a', false)
    api.submit.mockResolvedValue({ results: [], drafts: [] })
    expect(await review.submit()).toBe(true)
  })

  it('reads the drafts again after a refused post, which carries the reason', async () => {
    const { review, onRefused } = setup()
    await flushPromises()
    api.post.mockResolvedValue(refusal('write_unconfirmed'))
    api.list.mockResolvedValue([draft('a', { state: 'unconfirmed' }), draft('b')])

    await review.post('a')

    expect(onRefused).toHaveBeenCalledOnce()
    expect(review.submittable.value.map(({ id }) => id)).toEqual(['b'])
  })

  it('reads the drafts again while another window posts one of them', async () => {
    vi.useFakeTimers()
    api.list.mockResolvedValueOnce([draft('a', { state: 'posting' })]).mockResolvedValueOnce([])
    const { review, wrapper } = setup()
    await flushPromises()
    expect(review.active.value).toBe(true)

    await vi.advanceTimersByTimeAsync(POSTING_READ_MS)
    expect(review.active.value).toBe(false)
    await vi.advanceTimersByTimeAsync(POSTING_READ_MS * 3)
    expect(api.list).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })

  it('goes on reading the drafts after a failed read while one of them is being posted', async () => {
    vi.useFakeTimers()
    api.list.mockResolvedValueOnce([draft('a', { state: 'posting' })]).mockRejectedValueOnce(new Error('Not reachable.')).mockResolvedValueOnce([])
    const { review, wrapper } = setup()
    await flushPromises()
    await vi.advanceTimersByTimeAsync(POSTING_READ_MS)
    expect(review.loadError.value).toBe('Not reachable.')
    await vi.advanceTimersByTimeAsync(POSTING_READ_MS)
    expect(review.active.value).toBe(false)
    expect(review.loadError.value).toBe('')
    wrapper.unmount()
  })

  it('discards the review only after the question is confirmed', async () => {
    const { review } = setup()
    await flushPromises()
    review.askDiscard()
    review.keep()
    expect(api.discard).not.toHaveBeenCalled()
    review.askDiscard()
    expect(review.discardQuestion.value).toBe(true)
    await review.confirmDiscard()
    expect(api.discard).toHaveBeenCalledExactlyOnceWith('client-a', identity)
    expect(review.active.value).toBe(false)
  })

  it('keeps a draft whose change failed and reports the failure', async () => {
    const { review } = setup()
    await flushPromises()
    api.change.mockRejectedValue(new Error('ProPR cannot use this draft.'))
    expect(await review.save('a', 'New text')).toBe(false)
    await flushPromises()
    expect(review.notice.value).toBe('ProPR cannot use this draft.')
    expect(api.list).toHaveBeenCalledTimes(2)

    api.change.mockResolvedValue(draft('a', { text: 'New text' }))
    expect(await review.save('a', 'New text')).toBe(true)
    expect(review.drafts.value[0]!.text).toBe('New text')
  })
})
