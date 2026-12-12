// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h, type PropType } from 'vue'
import PullRequestConversationTab from '@/features/pull-requests/components/PullRequestConversationTab.vue'
import { usePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { PullRequestCommentAccess } from '@/services/pullRequestCommentsService'
import type { ScmProvider } from '@/services/pullRequestHubService'
import type {
  PullRequestViewComment,
  PullRequestViewConversation,
  PullRequestViewOverview,
  PullRequestViewThread,
} from '@/services/pullRequestViewService'

const getAccess = vi.fn()
const post = vi.fn()
const reply = vi.fn()
const setStatus = vi.fn()
const editOwn = vi.fn()
const deleteOwn = vi.fn()

vi.mock('@/services/pullRequestCommentsService', () => ({
  getPullRequestCommentAccess: (...args: unknown[]) => getAccess(...args),
  postPullRequestComment: (...args: unknown[]) => post(...args),
  replyToPullRequestThread: (...args: unknown[]) => reply(...args),
  setPullRequestThreadStatus: (...args: unknown[]) => setStatus(...args),
  editOwnPullRequestComment: (...args: unknown[]) => editOwn(...args),
  deleteOwnPullRequestComment: (...args: unknown[]) => deleteOwn(...args),
}))

const STATUSES: Record<ScmProvider, string[]> = {
  azureDevOps: ['active', 'pending', 'fixed', 'wontFix', 'closed', 'byDesign'],
  github: ['active', 'fixed'],
  gitLab: ['active', 'fixed'],
  forgejo: [],
}

function access(provider: ScmProvider, overrides: Partial<PullRequestCommentAccess> = {}): PullRequestCommentAccess {
  return {
    canComment: true,
    code: null,
    message: null,
    provider,
    token: { credentialId: 'c1', displayName: 'Work token', accountLogin: 'alice' },
    statuses: STATUSES[provider],
    statusNote: provider === 'forgejo' ? 'Forgejo has no API to resolve a conversation. Resolve it in Forgejo.' : null,
    editableThreadKinds: provider === 'github' ? ['general', 'file', 'reviewSummary'] : ['general', 'file'],
    deletableThreadKinds: ['general', 'file'],
    ...overrides,
  }
}

function comment(overrides: Partial<PullRequestViewComment> = {}): PullRequestViewComment {
  return {
    commentId: 'c', authorIdentity: 'bob', authorDisplayName: 'Bob Example', isAiAuthored: false, isSystem: false,
    publishedAt: '2026-12-04T09:00:00Z', editedAt: null, body: 'A comment.', originatingJobId: null, ...overrides,
  }
}

const threads: PullRequestViewThread[] = [
  {
    threadId: 'comment-1', kind: 'general', filePath: null, line: null, status: null, updatedAt: null, reviewState: null,
    comments: [comment({ commentId: '1', body: 'Do the codes stack?' })],
  },
  {
    threadId: 'file-open', kind: 'file', filePath: 'src/cart.ts', line: 40, status: 'Active', updatedAt: null, reviewState: null,
    comments: [
      comment({ commentId: '2', publishedAt: '2026-12-04T09:10:00Z', body: 'The total can be negative.' }),
      comment({ commentId: '3', authorIdentity: 'alice', authorDisplayName: 'Alice Example', publishedAt: '2026-12-04T09:20:00Z', body: 'Good catch.' }),
    ],
  },
  {
    threadId: 'file-fixed', kind: 'file', filePath: 'src/discounts.ts', line: 13, status: 'Fixed', updatedAt: null, reviewState: null,
    comments: [comment({ commentId: '4', publishedAt: '2026-12-04T09:30:00Z', body: 'Round the percentage.' })],
  },
  {
    threadId: 'activity', kind: 'activity', filePath: null, line: null, status: null, updatedAt: null, reviewState: null,
    comments: [comment({ commentId: '5', isSystem: true, publishedAt: '2026-12-04T09:50:00Z', body: 'Carol Example voted -5' })],
  },
]

const overview = {
  clientId: 'client-a', description: 'Adds discount codes.', linkedItems: [], contentSource: 'live', contentReadAt: null, liveFailure: null,
} as unknown as PullRequestViewOverview

function conversationOf(source: PullRequestViewConversation['source'] = 'live', list = threads): PullRequestViewConversation {
  return { source, readAt: '2026-12-04T10:00:00Z', liveFailure: source === 'retained' ? 'notCovered' : null, threads: list }
}

// Hosts the composable of the PR view and the tab, as the view wires them: the tab shows the conversation with the edits
// and deletions that wait for the provider.
const Host = defineComponent({
  props: {
    provider: { type: String as PropType<ScmProvider>, required: true },
    conversation: { type: Object as PropType<PullRequestViewConversation>, required: true },
    onWritten: { type: Function as PropType<() => Promise<void>>, required: true },
  },
  setup(props) {
    const comments = usePullRequestComments({
      target: () => ({ clientId: 'client-a', identity: { provider: props.provider, host: 'https://host.example', repository: 'shop', number: 42 } }),
      enabled: () => true,
      conversation: () => props.conversation,
      onWritten: props.onWritten,
    })
    return () => h(PullRequestConversationTab, {
      overview, conversation: comments.shownConversation.value, clientId: 'client-a', comments,
    })
  },
})

const mounted: VueWrapper[] = []

async function mountTab(provider: ScmProvider, conversation = conversationOf()): Promise<VueWrapper> {
  const wrapper = mount(Host, {
    props: { provider, conversation, onWritten: vi.fn(async () => {}) },
    attachTo: document.body,
    global: { stubs: { RouterLink: { props: ['to'], template: '<a class="router-link" :data-to="JSON.stringify(to)"><slot /></a>' } } },
  })
  mounted.push(wrapper)
  await flushPromises()
  return wrapper
}

function threadElement(wrapper: VueWrapper, threadId: string) {
  return wrapper.get(`[data-thread-id="${threadId}"]`)
}

describe('PullRequestConversationTab comments', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  afterEach(() => {
    mounted.splice(0).forEach((wrapper) => wrapper.unmount())
  })

  it('offers no status of a conversation on Forgejo', async () => {
    getAccess.mockResolvedValue(access('forgejo'))
    const wrapper = await mountTab('forgejo')

    expect(wrapper.find('[data-testid="conversation-add-comment"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="thread-status-menu"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="thread-status-toggle"]').exists()).toBe(false)
  })

  it.each(['no_covering_token', 'token_refused', 'same_account_as_connection', 'comment_role', 'personal_tokens_disabled', 'elevation_required', 'unlicensed'])(
    'shows no comment controls to a user who cannot comment because of %s', async (code) => {
      getAccess.mockResolvedValue(access('azureDevOps', { canComment: false, code, message: `Refused: ${code}.` }))
      const wrapper = await mountTab('azureDevOps')

      for (const testId of ['conversation-add-comment', 'thread-actions', 'thread-reply', 'thread-status-menu', 'thread-status-toggle', 'own-comment-edit', 'own-comment-delete']) {
        expect(wrapper.find(`[data-testid="${testId}"]`).exists()).toBe(false)
      }
      expect(wrapper.text()).not.toContain(`Refused: ${code}.`)
      expect(threadElement(wrapper, 'file-open').text()).toContain('The total can be negative.')
    },
  )

  it('shows no line and no controls for a retained conversation', async () => {
    getAccess.mockResolvedValue(access('github'))
    const wrapper = await mountTab('github', conversationOf('retained'))

    expect(wrapper.find('[data-testid="comment-access-line"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="conversation-add-comment"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="thread-reply"]').exists()).toBe(false)
  })

  it('opens the composer of a general comment above the description and posts it', async () => {
    getAccess.mockResolvedValue(access('azureDevOps'))
    post.mockResolvedValue({ written: true, commentId: '9', threadKey: '9' })
    const wrapper = await mountTab('azureDevOps')

    await wrapper.get('[data-testid="conversation-add-comment"]').trigger('click')
    const composer = wrapper.get('[data-testid="conversation-stream"] > [data-testid="comment-composer"]')
    expect(composer.element.nextElementSibling?.getAttribute('data-testid')).toBe('conversation-description')
    expect(wrapper.get('[data-testid="conversation-add-comment"]').attributes('disabled')).toBeDefined()

    await composer.get('textarea').setValue('Ready to merge.')
    await composer.trigger('submit')
    await flushPromises()

    expect(post).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'azureDevOps' }), 'Ready to merge.')
    expect(wrapper.find('[data-testid="comment-composer"]').exists()).toBe(false)
    const pending = wrapper.get('[data-testid="pending-comments"]')
    expect(pending.text()).toContain('Waiting for Azure DevOps to list the comment')
    expect(pending.text()).toContain('Ready to merge.')
  })

  it('keeps the composer with its draft and the refusal when the token is refused, with Post disabled', async () => {
    getAccess.mockResolvedValueOnce(access('azureDevOps'))
    getAccess.mockResolvedValue(access('azureDevOps', { canComment: false, code: 'token_refused', message: 'Azure DevOps refused your token Work token.', token: null }))
    post.mockResolvedValue({
      written: false, code: 'token_refused', message: 'Azure DevOps refused your token Work token. Check or replace it in your settings.',
      retryAfterSeconds: null, providerStatus: 401,
    })
    const wrapper = await mountTab('azureDevOps')

    await wrapper.get('[data-testid="conversation-add-comment"]').trigger('click')
    const composer = wrapper.get('[data-testid="conversation-stream"] > [data-testid="comment-composer"]')
    await composer.get('textarea').setValue('Ready to merge.')
    await composer.trigger('submit')
    await flushPromises()

    const kept = wrapper.get('[data-testid="conversation-stream"] > [data-testid="comment-composer"]')
    expect((kept.get('textarea').element as HTMLTextAreaElement).value).toBe('Ready to merge.')
    expect(kept.get('[data-testid="comment-composer-notice"]').text()).toContain('Azure DevOps refused your token Work token.')
    expect(kept.get('[data-testid="comment-composer-submit"]').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="conversation-add-comment"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="thread-reply"]').exists()).toBe(false)
  })

  it('keeps an open reply composer when the token is refused, with the settings in a new tab', async () => {
    getAccess.mockResolvedValueOnce(access('gitLab'))
    getAccess.mockResolvedValue(access('gitLab', { canComment: false, code: 'token_refused', message: 'GitLab refused your token Work token.', token: null }))
    reply.mockResolvedValue({
      written: false, code: 'token_refused', message: 'GitLab refused your token Work token. Check or replace it in your settings.',
      retryAfterSeconds: null, providerStatus: 401,
    })
    const wrapper = await mountTab('gitLab')

    await threadElement(wrapper, 'file-open').get('[data-testid="thread-reply"]').trigger('click')
    await threadElement(wrapper, 'file-open').get('textarea').setValue('Fixed in the next commit.')
    await threadElement(wrapper, 'file-open').get('[data-testid="comment-composer"]').trigger('submit')
    await flushPromises()

    const kept = threadElement(wrapper, 'file-open').get('[data-testid="comment-composer"]')
    expect((kept.get('textarea').element as HTMLTextAreaElement).value).toBe('Fixed in the next commit.')
    expect(kept.get('[data-testid="comment-composer-submit"]').attributes('disabled')).toBeDefined()
    expect(kept.get('[data-testid="comment-settings-link"]').attributes('target')).toBe('_blank')
    expect(wrapper.find('[data-testid="thread-reply"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="thread-status-toggle"]').exists()).toBe(false)
  })

  it('clears the filters that hide the written thread and highlights the thread', async () => {
    getAccess.mockResolvedValue(access('azureDevOps'))
    // Azure DevOps numbers the comments of every thread from 1, so the comment of the new thread has the identifier 1 as
    // well, and the pending entry waits for thread 18.
    post.mockResolvedValue({ written: true, commentId: '1', threadKey: '18' })
    const written: PullRequestViewThread = {
      threadId: '18', kind: 'general', filePath: null, line: null, status: 'Active', updatedAt: null, reviewState: null,
      comments: [comment({ commentId: '1', authorIdentity: 'alice', authorDisplayName: 'Alice Example', publishedAt: '2026-12-04T11:00:00Z', body: 'Ready to merge.' })],
    }
    const wrapper: VueWrapper = mount(Host, {
      props: {
        provider: 'azureDevOps',
        conversation: conversationOf(),
        onWritten: async () => {
          await wrapper.setProps({ conversation: conversationOf('live', [...threads, written]) })
        },
      },
      attachTo: document.body,
      global: { stubs: { RouterLink: { props: ['to'], template: '<a :data-to="JSON.stringify(to)"><slot /></a>' } } },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="conversation-search"]').setValue('stack')
    await wrapper.get('[data-testid="conversation-add-comment"]').trigger('click')
    const composer = wrapper.get('[data-testid="conversation-stream"] > [data-testid="comment-composer"]')
    await composer.get('textarea').setValue('Ready to merge.')
    await composer.trigger('submit')
    await flushPromises()

    expect((wrapper.get('[data-testid="conversation-search"]').element as HTMLInputElement).value).toBe('')
    expect(threadElement(wrapper, '18').classes()).toContain('retained-thread--highlighted')
    expect(wrapper.find('[data-testid="pending-comments"]').exists()).toBe(false)
  })

  it('offers every Azure DevOps status in a menu on the chip, with the names of the chip', async () => {
    getAccess.mockResolvedValue(access('azureDevOps'))
    setStatus.mockResolvedValue({ written: true, commentId: null, threadKey: 'file-open' })
    const wrapper = await mountTab('azureDevOps')

    const open = threadElement(wrapper, 'file-open')
    await open.get('[data-testid="thread-status-menu"]').trigger('click')
    const choices = open.findAll('[data-testid="thread-status-choice"]')
    expect(choices.map((choice) => choice.text())).toEqual(['Active', 'Pending', 'Fixed', 'Won\'t fix', 'Closed', 'By design'])
    expect(choices[0]!.attributes('aria-pressed')).toBe('true')

    await choices[3]!.trigger('click')
    await flushPromises()
    expect(setStatus).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'azureDevOps' }), 'file-open', 'wontFix')
    expect(threadElement(wrapper, 'comment-1').find('[data-testid="thread-status-menu"]').exists()).toBe(false)
  })

  it('offers Resolve and Reopen on GitHub review threads and a quote reply on general comments', async () => {
    getAccess.mockResolvedValue(access('github'))
    setStatus.mockResolvedValue({ written: true, commentId: null, threadKey: 'file-open' })
    const wrapper = await mountTab('github')

    expect(threadElement(wrapper, 'file-open').get('[data-testid="thread-status-toggle"]').text()).toBe('Resolve')
    expect(threadElement(wrapper, 'file-fixed').get('[data-testid="thread-status-toggle"]').text()).toBe('Reopen')
    expect(threadElement(wrapper, 'comment-1').find('[data-testid="thread-status-toggle"]').exists()).toBe(false)

    await threadElement(wrapper, 'file-open').get('[data-testid="thread-status-toggle"]').trigger('click')
    expect(setStatus).toHaveBeenCalledWith('client-a', expect.anything(), 'file-open', 'fixed')
    await flushPromises()

    await threadElement(wrapper, 'comment-1').get('[data-testid="thread-reply"]').trigger('click')
    expect(threadElement(wrapper, 'comment-1').get('[data-testid="comment-composer-note"]').text())
      .toBe('GitHub has no replies to this comment. ProPR posts your reply as a new comment that quotes it.')
  })

  it('shows a status refusal in the action row of the thread', async () => {
    getAccess.mockResolvedValue(access('gitLab'))
    setStatus.mockResolvedValue({ written: false, code: 'token_permission', message: 'GitLab refused to resolve the thread with your token (HTTP 403).', retryAfterSeconds: null, providerStatus: 403 })
    const wrapper = await mountTab('gitLab')

    await threadElement(wrapper, 'file-open').get('[data-testid="thread-status-toggle"]').trigger('click')
    await flushPromises()

    expect(threadElement(wrapper, 'file-open').get('[data-testid="thread-action-notice"]').text())
      .toBe('GitLab refused to resolve the thread with your token (HTTP 403).')
  })

  it('offers a reply on every thread and marks the comments of the token account', async () => {
    getAccess.mockResolvedValue(access('azureDevOps'))
    const wrapper = await mountTab('azureDevOps')

    expect(wrapper.findAll('[data-testid="thread-reply"]')).toHaveLength(3)
    const own = threadElement(wrapper, 'file-open').findAll('[data-testid="retained-comment-own"]')
    expect(own).toHaveLength(1)
    expect(own[0]!.text()).toBe('You')
  })

  it('asks before it discards a draft for another composer', async () => {
    getAccess.mockResolvedValue(access('azureDevOps'))
    const wrapper = await mountTab('azureDevOps')

    await wrapper.get('[data-testid="conversation-add-comment"]').trigger('click')
    await wrapper.get('[data-testid="comment-composer"] textarea').setValue('Draft')
    await threadElement(wrapper, 'file-open').get('[data-testid="thread-reply"]').trigger('click')

    const dialog = wrapper.get('.confirm-dialog')
    expect(dialog.text()).toContain('Discard the draft?')
    await dialog.findAll('button').find((button) => button.text() === 'Keep editing')!.trigger('click')
    expect(wrapper.find('.confirm-dialog').exists()).toBe(false)
    expect((wrapper.get('[data-testid="comment-composer"] textarea').element as HTMLTextAreaElement).value).toBe('Draft')

    await threadElement(wrapper, 'file-open').get('[data-testid="thread-reply"]').trigger('click')
    await wrapper.get('.confirm-dialog').findAll('button').find((button) => button.text() === 'Discard')!.trigger('click')
    expect(threadElement(wrapper, 'file-open').find('[data-testid="comment-composer"]').exists()).toBe(true)
    expect(wrapper.findAll('[data-testid="comment-composer"]')).toHaveLength(1)
  })

  describe('own comments', () => {
    const ownThreads: PullRequestViewThread[] = [
      {
        threadId: 'comment-6', kind: 'general', filePath: null, line: null, status: null, updatedAt: null, reviewState: null,
        comments: [comment({ commentId: '6', authorIdentity: 'Alice', authorDisplayName: 'Alice Example', body: 'Ready from my side.' })],
      },
      {
        threadId: 'review-7', kind: 'reviewSummary', filePath: null, line: null, status: null, updatedAt: null, reviewState: 'approved',
        comments: [comment({ commentId: '7', authorIdentity: 'alice', authorDisplayName: 'Alice Example', body: 'Approved.' })],
      },
      {
        threadId: 'system-8', kind: 'activity', filePath: null, line: null, status: null, updatedAt: null, reviewState: null,
        comments: [comment({ commentId: '8', authorIdentity: 'alice', isSystem: true, body: 'alice requested a review' })],
      },
    ]
    const withOwn = (source: PullRequestViewConversation['source'] = 'live') => conversationOf(source, [...threads, ...ownThreads])
    const ownActions = (wrapper: VueWrapper, threadId: string) => threadElement(wrapper, threadId).find('[data-testid="own-comment-actions"]')

    it('offers Edit and Delete on the comments of the token account in the kinds of thread of the comment access', async () => {
      getAccess.mockResolvedValue(access('azureDevOps'))
      const wrapper = await mountTab('azureDevOps', withOwn())

      expect(ownActions(wrapper, 'comment-6').exists()).toBe(true)
      const fileOpen = threadElement(wrapper, 'file-open').findAll('[data-testid="own-comment-actions"]')
      expect(fileOpen).toHaveLength(1)
      expect(fileOpen[0]!.get('[data-testid="own-comment-edit"]').attributes('aria-label')).toBe('Edit your comment')
      expect(fileOpen[0]!.get('[data-testid="own-comment-delete"]').attributes('aria-label')).toBe('Delete your comment')
      // The review summary is not in the kinds of thread for edits and deletions, and the activity entry is no comment.
      expect(ownActions(wrapper, 'review-7').exists()).toBe(false)
      expect(wrapper.text()).toContain('alice requested a review')
      expect(wrapper.findAll('[data-testid="own-comment-actions"]')).toHaveLength(2)
    })

    it('offers Edit on a GitHub review summary of the user, without Delete', async () => {
      getAccess.mockResolvedValue(access('github'))
      const wrapper = await mountTab('github', withOwn())

      const summary = ownActions(wrapper, 'review-7')
      expect(summary.find('[data-testid="own-comment-edit"]').exists()).toBe(true)
      expect(summary.find('[data-testid="own-comment-delete"]').exists()).toBe(false)
    })

    it('offers nothing on a retained conversation or to a user who cannot comment', async () => {
      getAccess.mockResolvedValue(access('azureDevOps'))
      const retained = await mountTab('azureDevOps', withOwn('retained'))
      expect(retained.find('[data-testid="own-comment-actions"]').exists()).toBe(false)

      getAccess.mockResolvedValue(access('azureDevOps', { canComment: false, code: 'comment_role', message: 'Viewers cannot comment.', token: null }))
      const viewer = await mountTab('azureDevOps', withOwn())
      expect(viewer.find('[data-testid="own-comment-actions"]').exists()).toBe(false)
    })

    it('edits a comment in place with its text, keeps the text with a refusal and saves it with Ctrl+Enter', async () => {
      getAccess.mockResolvedValue(access('forgejo'))
      editOwn.mockResolvedValueOnce({
        written: false, code: 'not_own_comment', message: 'You can edit and delete only comments of the account alice of your token Work token.',
        retryAfterSeconds: null, providerStatus: null,
      })
      editOwn.mockResolvedValueOnce({ written: true, commentId: '6', threadKey: 'comment-6' })
      const wrapper = await mountTab('forgejo', withOwn())

      await threadElement(wrapper, 'comment-6').get('[data-testid="own-comment-edit"]').trigger('click')
      const editor = threadElement(wrapper, 'comment-6').get('[data-testid="comment-composer"]')
      expect(editor.attributes('aria-label')).toBe('Edit your comment')
      expect(editor.get('[data-testid="comment-composer-submit"]').text()).toBe('Save')
      expect((editor.get('textarea').element as HTMLTextAreaElement).value).toBe('Ready from my side.')
      expect(threadElement(wrapper, 'comment-6').find('.retained-comment-body').exists()).toBe(false)
      expect(threadElement(wrapper, 'comment-6').find('[data-testid="own-comment-actions"]').exists()).toBe(false)
      // The edit composer replaces the body of the comment and does not count as the reply of the thread.
      expect(threadElement(wrapper, 'comment-6').find('[data-testid="thread-reply"]').exists()).toBe(true)

      await editor.get('textarea').setValue('Ready from my side, after the rebase.')
      await editor.trigger('submit')
      await flushPromises()
      const kept = threadElement(wrapper, 'comment-6').get('[data-testid="comment-composer"]')
      expect((kept.get('textarea').element as HTMLTextAreaElement).value).toBe('Ready from my side, after the rebase.')
      expect(kept.get('[data-testid="comment-composer-notice"]').text())
        .toContain('You can edit and delete only comments of the account alice of your token Work token.')

      await kept.get('textarea').trigger('keydown', { key: 'Enter', ctrlKey: true })
      await flushPromises()
      expect(editOwn).toHaveBeenLastCalledWith('client-a', expect.objectContaining({ provider: 'forgejo' }), 'comment-6', '6', 'Ready from my side, after the rebase.')
      expect(threadElement(wrapper, 'comment-6').find('[data-testid="comment-composer"]').exists()).toBe(false)
      expect(threadElement(wrapper, 'comment-6').text()).toContain('Ready from my side, after the rebase.')
      expect(threadElement(wrapper, 'comment-6').get('[data-testid="own-comment-pending"]').text()).toBe('Saved, waiting for Forgejo')
    })

    it('asks before a deletion, keeps the comment on Cancel and hides it after Delete', async () => {
      getAccess.mockResolvedValue(access('gitLab'))
      let finish!: (value: unknown) => void
      deleteOwn.mockReturnValue(new Promise((resolve) => { finish = resolve }))
      const wrapper = await mountTab('gitLab', withOwn())

      await threadElement(wrapper, 'file-open').get('[data-testid="own-comment-delete"]').trigger('click')
      let dialog = wrapper.get('.confirm-dialog')
      expect(dialog.text()).toContain('Delete your comment on GitLab? The comment cannot be restored.')
      await dialog.findAll('button').find((button) => button.text() === 'Cancel')!.trigger('click')
      expect(wrapper.find('.confirm-dialog').exists()).toBe(false)
      expect(deleteOwn).not.toHaveBeenCalled()

      await threadElement(wrapper, 'file-open').get('[data-testid="own-comment-delete"]').trigger('click')
      dialog = wrapper.get('.confirm-dialog')
      await dialog.findAll('button').find((button) => button.text() === 'Delete')!.trigger('click')
      await flushPromises()

      expect(deleteOwn).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'gitLab' }), 'file-open', '3')
      const running = threadElement(wrapper, 'file-open').get('[data-testid="own-comment-delete"]')
      expect(running.text()).toBe('Deleting…')
      expect(running.attributes('disabled')).toBeDefined()
      expect(threadElement(wrapper, 'comment-6').get('[data-testid="own-comment-edit"]').attributes('disabled')).toBeDefined()
      expect(wrapper.get('[data-testid="conversation-add-comment"]').attributes('disabled')).toBeDefined()

      finish({ written: true, commentId: '3', threadKey: 'file-open' })
      await flushPromises()
      expect(threadElement(wrapper, 'file-open').text()).not.toContain('Good catch.')
      expect(threadElement(wrapper, 'file-open').text()).toContain('The total can be negative.')
    })
  })
})
