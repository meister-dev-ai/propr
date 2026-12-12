// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount, RouterLinkStub, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { chatCommentWrite } from '@/features/chat/chatPullRequestContext'
import ChatCommentCard from '@/features/chat/components/ChatCommentCard.vue'
import type * as ChatService from '@/services/chatService'
import type { ChatPreparedComment } from '@/services/chatService'

const chat = vi.hoisted(() => ({ discardChatComment: vi.fn() }))
const review = vi.hoisted(() => ({ addPullRequestReviewDraft: vi.fn(), postPullRequestReviewDraft: vi.fn() }))
vi.mock('@/services/chatService', async importOriginal => ({ ...await importOriginal<typeof ChatService>(), ...chat }))
vi.mock('@/services/pullRequestReviewDraftsService', () => review)

const PULL_REQUEST = { provider: 'forgejo' as const, hostBaseUrl: 'https://git.example.com', repositoryId: '7', number: 42 }
const IDENTITY = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: 42 }
const ANCHOR = { path: 'src/cart.ts', side: 'new' as const, line: 12, startLine: 10, revisionKey: 'r1' }

function prepared(fields: Partial<ChatPreparedComment> = {}): ChatPreparedComment {
  return {
    pullRequest: PULL_REQUEST, repositoryPath: 'acme/shop', kind: 'line', text: 'Use a **constant**.', threadKey: null, threadText: null, status: null, anchor: ANCHOR, state: 'open', ...fields,
  }
}

const DRAFT = { id: 'm1' }
const refusal = (code: string, message: string) => ({ written: false, code, message })

describe('ChatCommentCard', () => {
  let wrapper: VueWrapper

  function show(comment: ChatPreparedComment) {
    wrapper = mount(ChatCommentCard, {
      props: { clientId: 'c1', conversationId: 'k1', messageId: 'm1', comment },
      global: { stubs: { RouterLink: RouterLinkStub } },
    })
  }

  const part = (name: string) => wrapper.find(`[data-testid="chat-comment-${name}"]`)
  async function press(name: string) {
    await part(name).trigger('click')
    await flushPromises()
  }

  beforeEach(() => {
    for (const request of [...Object.values(chat), ...Object.values(review)]) request.mockReset()
    review.addPullRequestReviewDraft.mockResolvedValue(DRAFT)
    chat.discardChatComment.mockResolvedValue('discarded')
    review.postPullRequestReviewDraft.mockResolvedValue({ written: true })
  })
  afterEach(() => wrapper.unmount())

  it('shows the place, the pull request and the formatted text', () => {
    show(prepared())
    expect(part('state').text()).toBe('Not posted')
    expect(part('place').text()).toBe('src/cart.ts, lines 10 to 12')
    expect(part('body').find('strong').text()).toBe('constant')
    expect(wrapper.getComponent(RouterLinkStub).text()).toBe('#42 in acme/shop')
    expect(wrapper.getComponent(RouterLinkStub).props('to')).toMatchObject({ query: { number: '42', clientId: 'c1', tab: 'changes' } })
  })

  it('adds the edited text to the review with the id of the message', async () => {
    show(prepared())
    await press('edit')
    await part('text').setValue('Use an enum.')
    await press('review')
    expect(review.addPullRequestReviewDraft).toHaveBeenCalledWith('c1', IDENTITY, { chatMessageId: 'm1', text: 'Use an enum.', anchor: ANCHOR })
    expect(review.postPullRequestReviewDraft).not.toHaveBeenCalled()
    expect(wrapper.emitted('changed')).toEqual([['inReview']])
    expect(chatCommentWrite.value).toEqual({ clientId: 'c1', pullRequest: PULL_REQUEST, posted: null })
  })

  it.each([
    [prepared({ kind: 'comment', anchor: null }), { text: 'Use a **constant**.' }],
    [prepared({ kind: 'reply', anchor: null, threadKey: 't1' }), { text: 'Use a **constant**.', threadKey: 't1' }],
    [prepared({ kind: 'status', anchor: null, text: null, threadKey: 't1', status: 'fixed' }), { threadKey: 't1', status: 'fixed' }],
  ])('posts a comment through the review', async (comment, input) => {
    show(comment)
    await press('post')
    expect(review.addPullRequestReviewDraft).toHaveBeenCalledWith('c1', IDENTITY, { chatMessageId: 'm1', ...input })
    expect(review.postPullRequestReviewDraft).toHaveBeenCalledWith('c1', IDENTITY, 'm1')
    expect(wrapper.emitted('changed')).toEqual([['posted']])
    expect(chatCommentWrite.value?.posted).toEqual({ draft: DRAFT, written: { written: true } })
    expect(wrapper.emitted('stale')).toBeUndefined()
  })

  it('keeps a comment that the provider refused in the review and states the reason', async () => {
    review.postPullRequestReviewDraft.mockResolvedValue(refusal('no_covering_token', 'Add a personal token.'))
    show(prepared())
    await press('post')
    expect(wrapper.emitted('changed')).toEqual([['inReview']])
    await wrapper.setProps({ comment: prepared({ state: 'inReview' }) })
    expect(part('message').text()).toBe('Add a personal token. The comment is in your review of the pull request.')
    expect(part('post').exists()).toBe(false)
    expect(wrapper.emitted('stale')).toHaveLength(1)
  })

  it('reads the state again without an answer, because the comment can exist already', async () => {
    review.postPullRequestReviewDraft.mockResolvedValue(refusal('write_unconfirmed', 'ProPR received no answer to the comment.'))
    show(prepared())
    await press('post')
    await wrapper.setProps({ comment: prepared({ state: 'posted' }) })
    expect(wrapper.emitted('stale')).toHaveLength(1)
    expect(part('message').text()).toBe('ProPR received no answer to the comment.')
  })

  it('shows the quote that ProPR adds to the text, also while the user edits it', async () => {
    show(prepared({ anchor: { ...ANCHOR, quote: 'const a = 1\nconst b = 2' } }))
    expect(part('body').find('blockquote').text()).toContain('const b = 2')
    await press('edit')
    expect(part('quote').text()).toContain('const a = 1')
    await press('review')
    expect(review.addPullRequestReviewDraft).toHaveBeenCalledWith('c1', IDENTITY, expect.objectContaining({ text: 'Use a **constant**.' }))
  })

  it('shows the thread of a reply and of a status', () => {
    show(prepared({ kind: 'status', anchor: null, text: null, threadKey: 't1', threadText: 'Bob: Is this ready?', status: 'fixed' }))
    expect(part('thread').text()).toBe('Thread: Bob: Is this ready?')
  })

  it('offers a general comment when the lines changed', async () => {
    review.addPullRequestReviewDraft.mockResolvedValueOnce(refusal('revision_changed', 'The pull request has new commits.'))
    show(prepared())
    expect(part('general').exists()).toBe(false)
    await press('review')
    expect(part('message').text()).toBe('The pull request has new commits.')
    expect(wrapper.emitted('changed')).toBeUndefined()
    await press('general')
    expect(part('place').text()).toBe('General comment')
    await press('review')
    expect(review.addPullRequestReviewDraft).toHaveBeenLastCalledWith('c1', IDENTITY, { chatMessageId: 'm1', text: 'Use a **constant**.' })
  })

  it('asks for the state again when another tab decided about the comment', async () => {
    review.addPullRequestReviewDraft.mockResolvedValue(refusal('draft_unavailable', 'ProPR cannot use this draft.'))
    show(prepared())
    await press('review')
    expect(wrapper.emitted('stale')).toHaveLength(1)
  })

  it('sends no empty text and restores the prepared text', async () => {
    show(prepared())
    await press('edit')
    await part('text').setValue('  ')
    expect(part('post').attributes('disabled')).toBeDefined()
    expect(part('review').attributes('disabled')).toBeDefined()
    await press('cancel')
    expect(part('body').text()).toBe('Use a constant.')
  })

  it('discards the comment', async () => {
    show(prepared())
    await press('discard')
    expect(chat.discardChatComment).toHaveBeenCalledWith('c1', 'k1', 'm1')
    expect(wrapper.emitted('changed')).toEqual([['discarded']])
    await wrapper.setProps({ comment: prepared({ state: 'discarded' }) })
    expect(part('state').text()).toBe('Discarded')
    expect(wrapper.findAll('button')).toHaveLength(0)
  })

  it('shows the decision of another tab in place of the discard', async () => {
    chat.discardChatComment.mockResolvedValue('posted')
    show(prepared())
    await press('discard')
    expect(wrapper.emitted('changed')).toEqual([['posted']])
  })
})
