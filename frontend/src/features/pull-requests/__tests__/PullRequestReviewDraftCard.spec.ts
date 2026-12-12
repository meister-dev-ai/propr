// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import PullRequestReviewDraftCard from '@/features/pull-requests/components/PullRequestReviewDraftCard.vue'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import type { PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'

const anchor = { path: 'src/cart.ts', side: 'new', line: 12, revisionKey: 'r1', quote: null } as unknown as PullRequestReviewDraft['anchor']

function mountCard(overrides: Partial<PullRequestReviewDraft> = {}, access: { canComment?: boolean; unlicensed?: string | null } = {}, edited: string[] = []) {
  const review = { running: ref(null), edited: ref(edited), setEditing: vi.fn(), save: vi.fn().mockResolvedValue(true), post: vi.fn(), remove: vi.fn(), makeGeneral: vi.fn() }
  const comments = {
    writing: ref(null),
    throttled: ref(false),
    canComment: ref(access.canComment ?? true),
    access: ref({ message: access.unlicensed ?? null }),
    unlicensedMessage: ref(access.unlicensed ?? null),
    provider: ref('forgejo'),
  }
  const wrapper = mount(PullRequestReviewDraftCard, {
    props: {
      draft: { id: 'd1', kind: 'line', state: 'in_review', text: 'Use **one** name.', threadKey: null, status: null, anchor, refusalCode: null, refusalMessage: null, ...overrides },
      review: review as unknown as UsePullRequestReviewDrafts,
      comments: comments as unknown as UsePullRequestComments,
    },
    global: { stubs: { RouterLink: true } },
  })
  return { wrapper, review, button: (name: string) => wrapper.find(`[data-testid="review-draft-${name}"]`) }
}

describe('PullRequestReviewDraftCard', () => {
  it('renders the text as the comment will appear and saves an edit', async () => {
    const { wrapper, review, button } = mountCard()
    expect(button('body').find('strong').text()).toBe('one')

    await button('edit').trigger('click')
    const text = wrapper.get('[data-testid="comment-composer-text"]')
    expect((text.element as HTMLTextAreaElement).value).toBe('Use **one** name.')
    await text.setValue('Use one name.')
    await wrapper.get('[data-testid="comment-composer-submit"]').trigger('submit')

    expect(review.save).toHaveBeenCalledExactlyOnceWith('d1', 'Use one name.')
  })

  it('reports an open editor, also when the card disappears, and blocks Post now while another card edits the draft', async () => {
    const { wrapper, review, button } = mountCard()
    await button('edit').trigger('click')
    expect(review.setEditing).toHaveBeenLastCalledWith('d1', true)
    wrapper.unmount()
    expect(review.setEditing).toHaveBeenLastCalledWith('d1', false)

    const other = mountCard({}, {}, ['d1'])
    expect(other.button('post').attributes('disabled')).toBeDefined()
    expect(other.button('post').attributes('title')).toBe('Save or cancel the open edit of a draft first.')
  })

  it('offers a general comment only for a refusal that concerns the lines', () => {
    expect(mountCard().button('general').exists()).toBe(false)
    expect(mountCard({ refusalCode: 'throttled', refusalMessage: 'Wait.' }).button('general').exists()).toBe(false)
    const { button } = mountCard({ refusalCode: 'revision_changed', refusalMessage: 'The lines changed.' })
    expect(button('general').exists()).toBe(true)
    expect(button('message').text()).toBe('The lines changed.')
  })

  it('asks to check the conversation before an unconfirmed draft is posted again', async () => {
    const { review, button } = mountCard({ kind: 'comment', anchor: null, state: 'unconfirmed' })
    expect(button('badge').text()).toBe('Not confirmed')
    expect(button('message').text()).toContain('Check the conversation first.')
    expect(button('post').text()).toBe('Post again')
    await button('post').trigger('click')
    expect(review.post).toHaveBeenCalledExactlyOnceWith('d1')
  })

  it('shows the new status of a thread without an edit and no action while another request posts the draft', () => {
    const status = mountCard({ kind: 'status', anchor: null, text: null, threadKey: '17', status: 'fixed' })
    expect(status.button('body').text()).toContain('Fixed')
    expect(status.button('edit').exists()).toBe(false)
    const posting = mountCard({ state: 'posting' })
    expect(posting.button('badge').text()).toBe('Posting')
    expect(posting.button('delete').exists()).toBe(false)
  })

  it('offers only Delete without the license', () => {
    const { wrapper } = mountCard({}, { canComment: false, unlicensed: 'A license is required.' })
    expect(['edit', 'general', 'post', 'delete'].filter((name) => wrapper.find(`[data-testid="review-draft-${name}"]`).exists())).toEqual(['delete'])
    expect(wrapper.get('[data-testid="review-draft-delete"]').attributes('disabled')).toBeUndefined()
  })
})
