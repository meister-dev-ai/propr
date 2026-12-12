// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h, ref, type PropType } from 'vue'
import PullRequestOwnCommentActions from '@/features/pull-requests/components/PullRequestOwnCommentActions.vue'
import { usePullRequestComments, type UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { DisplayComment, DisplayThread } from '@/features/reviews/threadDisplay'
import type { PullRequestCommentAccess } from '@/services/pullRequestCommentsService'
import type { PullRequestViewConversation } from '@/services/pullRequestViewService'

const getAccess = vi.fn()
const editOwn = vi.fn()
const deleteOwn = vi.fn()

vi.mock('@/services/pullRequestCommentsService', () => ({
  getPullRequestCommentAccess: (...args: unknown[]) => getAccess(...args),
  postPullRequestComment: vi.fn(),
  replyToPullRequestThread: vi.fn(),
  setPullRequestThreadStatus: vi.fn(),
  editOwnPullRequestComment: (...args: unknown[]) => editOwn(...args),
  deleteOwnPullRequestComment: (...args: unknown[]) => deleteOwn(...args),
}))

const identity = { provider: 'gitLab' as const, host: 'https://gitlab.example.com', repository: 'acme/shop', number: 42 }

function access(overrides: Partial<PullRequestCommentAccess> = {}): PullRequestCommentAccess {
  return {
    canComment: true,
    code: null,
    message: null,
    provider: 'gitLab',
    token: { credentialId: 'c1', displayName: 'Work token', accountLogin: 'alice' },
    statuses: ['active', 'fixed'],
    statusNote: null,
    editableThreadKinds: ['general', 'file'],
    deletableThreadKinds: ['general', 'file'],
    ...overrides,
  }
}

const own: DisplayComment = { commentId: '3', authorIdentity: 'alice', authorDisplayName: 'Alice Example', body: 'Good catch.' }
const general: DisplayThread = { threadId: 'note-3', kind: 'general', comments: [own] }

const conversation = ref<PullRequestViewConversation | null>(null)
const mounted: VueWrapper[] = []

// Hosts the comments of the PR view and the controls of one comment.
async function mountActions(thread: DisplayThread, comment: DisplayComment) {
  let comments!: UsePullRequestComments
  const Host = defineComponent({
    props: { thread: { type: Object as PropType<DisplayThread>, required: true } },
    setup(props) {
      comments = usePullRequestComments({
        target: () => ({ clientId: 'client-a', identity }), enabled: () => true, conversation: () => conversation.value, onWritten: () => {},
      })
      return () => h(PullRequestOwnCommentActions, { thread: props.thread, comment, comments })
    },
  })
  const wrapper = mount(Host, { props: { thread } })
  mounted.push(wrapper)
  await flushPromises()
  return { wrapper, comments }
}

describe('PullRequestOwnCommentActions', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getAccess.mockResolvedValue(access())
    conversation.value = null
  })

  afterEach(() => {
    mounted.splice(0).forEach((wrapper) => wrapper.unmount())
  })

  it('opens the edit composer of the comment with its text and hides the controls while the user edits', async () => {
    const { wrapper, comments } = await mountActions(general, own)

    expect(wrapper.get('[data-testid="own-comment-edit"]').text()).toBe('Edit')
    expect(wrapper.get('[data-testid="own-comment-delete"]').text()).toBe('Delete')
    await wrapper.get('[data-testid="own-comment-edit"]').trigger('click')

    expect(comments.editingComment.value).toEqual({ threadId: 'note-3', commentId: '3' })
    expect(comments.draft.value).toBe('Good catch.')
    expect(wrapper.find('[data-testid="own-comment-actions"]').exists()).toBe(false)
  })

  it('asks before it deletes the comment', async () => {
    const { wrapper, comments } = await mountActions(general, own)

    await wrapper.get('[data-testid="own-comment-delete"]').trigger('click')

    expect(comments.deleteQuestion.value).toEqual({ threadId: 'note-3', commentId: '3' })
    expect(deleteOwn).not.toHaveBeenCalled()
  })

  it('offers only the actions of the comment access for the kind of the thread', async () => {
    getAccess.mockResolvedValue(access({ editableThreadKinds: ['general', 'file', 'reviewSummary'] }))
    const summary = await mountActions({ threadId: 'review-4', kind: 'reviewSummary', comments: [own] }, own)
    expect(summary.wrapper.find('[data-testid="own-comment-edit"]').exists()).toBe(true)
    expect(summary.wrapper.find('[data-testid="own-comment-delete"]').exists()).toBe(false)

    const other = await mountActions(general, { ...own, authorIdentity: 'bob' })
    expect(other.wrapper.find('[data-testid="own-comment-actions"]').exists()).toBe(false)
  })

  it('disables both controls while a write runs and names the running deletion', async () => {
    let finish!: (value: unknown) => void
    deleteOwn.mockReturnValue(new Promise((resolve) => { finish = resolve }))
    const { wrapper, comments } = await mountActions(general, own)

    const deleting = comments.deleteComment('note-3', '3')
    await flushPromises()
    expect(wrapper.get('[data-testid="own-comment-edit"]').attributes('disabled')).toBeDefined()
    const button = wrapper.get('[data-testid="own-comment-delete"]')
    expect(button.attributes('disabled')).toBeDefined()
    expect(button.text()).toBe('Deleting…')

    finish({ written: false, code: 'comment_not_found', message: 'The comment no longer exists.', retryAfterSeconds: null, providerStatus: null })
    await deleting
    await flushPromises()
    expect(wrapper.get('[data-testid="own-comment-delete"]').attributes('disabled')).toBeUndefined()
  })

  it('shows that the provider saved the edit until the conversation shows the new text', async () => {
    editOwn.mockResolvedValue({ written: true, commentId: '3', threadKey: 'note-3' })
    const { wrapper, comments } = await mountActions(general, own)

    comments.open({ threadId: 'note-3', edit: { commentId: '3', text: 'Good catch.' } })
    comments.setDraft('Good catch, fixed in the next commit.')
    await comments.submit()
    await flushPromises()

    expect(wrapper.get('[data-testid="own-comment-pending"]').text()).toBe('Saved, waiting for GitLab')
    expect(wrapper.find('[data-testid="own-comment-actions"]').exists()).toBe(false)
  })
})
