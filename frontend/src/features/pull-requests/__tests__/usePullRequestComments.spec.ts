// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, ref, shallowRef } from 'vue'
import {
  FOLLOW_UP_READS_MS,
  usePullRequestComments,
  type LineComposerTarget,
  type UsePullRequestComments,
} from '@/features/pull-requests/usePullRequestComments'
import type { PullRequestCommentAccess } from '@/services/pullRequestCommentsService'
import type { PullRequestViewConversation, PullRequestViewThread } from '@/services/pullRequestViewService'

const getAccess = vi.fn()
const post = vi.fn()
const reply = vi.fn()
const setStatus = vi.fn()
const editOwn = vi.fn()
const deleteOwn = vi.fn()
const addDraft = vi.fn()

vi.mock('@/services/pullRequestCommentsService', () => ({
  getPullRequestCommentAccess: (...args: unknown[]) => getAccess(...args),
  postPullRequestComment: (...args: unknown[]) => post(...args),
  replyToPullRequestThread: (...args: unknown[]) => reply(...args),
  setPullRequestThreadStatus: (...args: unknown[]) => setStatus(...args),
  editOwnPullRequestComment: (...args: unknown[]) => editOwn(...args),
  deleteOwnPullRequestComment: (...args: unknown[]) => deleteOwn(...args),
}))

vi.mock('@/services/pullRequestReviewDraftsService', () => ({
  addPullRequestReviewDraft: (...args: unknown[]) => addDraft(...args),
}))

const identity = { provider: 'azureDevOps' as const, host: 'https://dev.azure.com', repository: 'repo-propr', number: 1187 }

function access(overrides: Partial<PullRequestCommentAccess> = {}): PullRequestCommentAccess {
  return {
    canComment: true,
    code: null,
    message: null,
    provider: 'azureDevOps',
    token: { credentialId: 'c1', displayName: 'Azure DevOps work', accountLogin: 'alice' },
    statuses: ['active', 'pending', 'fixed', 'wontFix', 'closed', 'byDesign'],
    statusNote: null,
    editableThreadKinds: ['general', 'file'],
    deletableThreadKinds: ['general', 'file'],
    ...overrides,
  }
}

/** A comment as `{id}` of bob, `{id}:alice` of alice, or with a text as `{id}:{author}:{body}`. */
function thread(threadId: string, commentIds: string[]): PullRequestViewThread {
  return {
    threadId,
    kind: 'file',
    filePath: 'src/cart.ts',
    line: 40,
    status: 'Active',
    updatedAt: null,
    reviewState: null,
    comments: commentIds.map((entry) => {
      const [commentId, author = 'bob', body = 'Text'] = entry.split(':')
      return {
        commentId: commentId!, authorIdentity: author, authorDisplayName: author, isAiAuthored: false, isSystem: false,
        publishedAt: null, editedAt: null, body, originatingJobId: null,
      }
    }),
  }
}

function conversationOf(threads: PullRequestViewThread[]): PullRequestViewConversation {
  return { source: 'live', readAt: null, liveFailure: null, threads }
}

const refusal = (code: string, message: string, retryAfterSeconds: number | null = null) =>
  ({ written: false, code, message, retryAfterSeconds, providerStatus: null })

// Hosts the composable in a component, so its watchers and its unmount hook run as in the PR view.
function setup() {
  const clientId = ref('client-a')
  const enabled = ref(true)
  const conversation = shallowRef<PullRequestViewConversation | null>(conversationOf([thread('17', ['1'])]))
  const onWritten = vi.fn(async () => {})
  const added = vi.fn()
  let comments!: UsePullRequestComments
  const wrapper = mount(defineComponent({
    setup() {
      comments = usePullRequestComments({
        target: () => ({ clientId: clientId.value, identity }),
        enabled: () => enabled.value,
        conversation: () => conversation.value,
        onWritten,
        review: { active: () => false, added },
      })
      return () => null
    },
  }))
  return { wrapper, comments, clientId, enabled, conversation, onWritten, added }
}

describe('usePullRequestComments', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getAccess.mockResolvedValue(access())
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('adds the text of the composer to the review without a post, and keeps it when ProPR refuses the draft', async () => {
    const { comments, added, onWritten } = setup()
    await flushPromises()
    comments.open({ threadId: '17' })
    comments.setDraft('Agreed.')
    addDraft.mockResolvedValueOnce(refusal('thread_not_found', 'The thread no longer exists.'))
    await comments.addToReview()
    expect(comments.composer.value).toMatchObject({ threadId: '17' })
    expect(comments.draft.value).toBe('Agreed.')
    expect(comments.composerNotice.value).toMatchObject({ code: 'thread_not_found' })
    expect(added).not.toHaveBeenCalled()

    const stored = { id: 'd1', kind: 'reply' }
    addDraft.mockResolvedValueOnce(stored)
    await comments.addToReview()
    expect(addDraft).toHaveBeenLastCalledWith('client-a', identity, { text: 'Agreed.', threadKey: '17' })
    expect(added).toHaveBeenCalledExactlyOnceWith(stored)
    expect(comments.composer.value).toBeNull()
    expect(reply).not.toHaveBeenCalled()
    expect(onWritten).not.toHaveBeenCalled()
  })

  it('reads the access once enabled, and again for another client', async () => {
    const { comments, clientId, enabled } = setup()
    await flushPromises()
    expect(getAccess).toHaveBeenCalledTimes(1)
    expect(comments.canComment.value).toBe(true)
    expect(comments.ownLogin.value).toBe('alice')

    enabled.value = false
    clientId.value = 'client-b'
    await flushPromises()
    expect(getAccess).toHaveBeenCalledTimes(1)
    expect(comments.access.value).toBeNull()

    enabled.value = true
    await flushPromises()
    expect(getAccess).toHaveBeenCalledTimes(2)
    expect(getAccess.mock.calls[1]![0]).toBe('client-b')
  })

  it('reports a failed access read', async () => {
    getAccess.mockRejectedValueOnce(new Error('The request failed.'))
    const { comments } = setup()
    await flushPromises()

    expect(comments.accessError.value).toBe('The request failed.')
    expect(comments.canComment.value).toBe(false)
  })

  it('closes the composer after a confirmed post, reads the conversation again and waits for the comment', async () => {
    post.mockResolvedValue({ written: true, commentId: '501', threadKey: '501' })
    const { comments, conversation, onWritten } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('Looks good.')
    await comments.submit()

    expect(post).toHaveBeenCalledWith('client-a', identity, 'Looks good.')
    expect(onWritten).toHaveBeenCalledTimes(1)
    expect(comments.composer.value).toBeNull()
    expect(comments.draft.value).toBe('')
    expect(comments.written.value?.threadKey).toBe('501')
    expect(comments.pending.value).toMatchObject([{ text: 'Looks good.', commentId: '501', inThread: null, provider: 'azureDevOps' }])

    conversation.value = conversationOf([thread('17', ['1']), thread('501', ['501'])])
    await flushPromises()
    expect(comments.pending.value).toEqual([])
  })

  it('waits for the thread of the key when another thread holds a comment with the same identifier', async () => {
    post.mockResolvedValue({ written: true, commentId: '1', threadKey: '18' })
    const { comments, conversation } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('Looks good.')
    await comments.submit()

    // Azure DevOps numbers the comments of every thread from 1, so comment 1 of thread 17 is another comment.
    conversation.value = conversationOf([thread('17', ['1'])])
    await flushPromises()
    expect(comments.pending.value).toMatchObject([{ commentId: '1', threadKey: '18' }])

    conversation.value = conversationOf([thread('17', ['1']), thread('18', ['1'])])
    await flushPromises()
    expect(comments.pending.value).toEqual([])
  })

  it('keeps a reply inside its thread until the thread lists it', async () => {
    reply.mockResolvedValue({ written: true, commentId: '2', threadKey: '17' })
    const { comments, conversation } = setup()
    await flushPromises()

    comments.open({ threadId: '17' })
    comments.setDraft('Done.')
    await comments.submit()

    expect(reply).toHaveBeenCalledWith('client-a', identity, '17', 'Done.')
    expect(comments.pending.value).toMatchObject([{ inThread: '17', threadKey: '17', commentId: '2' }])
    conversation.value = conversationOf([thread('17', ['1', '2'])])
    await flushPromises()
    expect(comments.pending.value).toEqual([])
  })

  it('runs one write at a time', async () => {
    let finish!: (value: unknown) => void
    post.mockReturnValue(new Promise((resolve) => { finish = resolve }))
    const { comments } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('First')
    const first = comments.submit()
    expect(comments.writing.value).toEqual({ action: 'post', threadId: null })
    expect(comments.canPost.value).toBe(false)
    comments.setDraft('Changed while posting')
    await comments.setStatus('17', 'fixed')
    comments.open({ threadId: '17' })

    expect(comments.draft.value).toBe('First')
    expect(setStatus).not.toHaveBeenCalled()
    expect(comments.composer.value).toEqual({ threadId: null })
    finish({ written: true, commentId: '501', threadKey: '501' })
    await first
    expect(comments.writing.value).toBeNull()
  })

  it('keeps the text and shows the refusal with the settings link, and reads the access again after a refused token', async () => {
    post.mockResolvedValue(refusal('token_refused', 'Azure DevOps refused your token Azure DevOps work.'))
    const { comments } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('Looks good.')
    await comments.submit()
    await flushPromises()

    expect(comments.draft.value).toBe('Looks good.')
    expect(comments.composer.value).toEqual({ threadId: null })
    expect(comments.composerNotice.value).toEqual({
      code: 'token_refused', message: 'Azure DevOps refused your token Azure DevOps work.', tone: 'error', settingsLink: true,
    })
    expect(getAccess).toHaveBeenCalledTimes(2)
  })

  it('blocks posting and status changes for the wait of a throttled account', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    post.mockResolvedValue(refusal('throttled', 'Azure DevOps limits the requests of your account. Try again in 40 seconds.', 40))
    const { comments } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('Looks good.')
    await comments.submit()

    expect(comments.throttled.value).toBe(true)
    expect(comments.canPost.value).toBe(false)
    await comments.setStatus('17', 'fixed')
    expect(setStatus).not.toHaveBeenCalled()
    vi.advanceTimersByTime(39_000)
    expect(comments.canPost.value).toBe(false)
    vi.advanceTimersByTime(1_000)
    expect(comments.canPost.value).toBe(true)
    expect(comments.composerNotice.value).toBeNull()
  })

  it('clears the throttled notice of a thread when the wait has passed', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    setStatus.mockResolvedValue(refusal('throttled', 'Azure DevOps limits the requests of your account. Try again in 30 seconds.', 30))
    const { comments } = setup()
    await flushPromises()

    await comments.setStatus('17', 'fixed')
    expect(comments.threadNotices.value['17']?.code).toBe('throttled')

    vi.advanceTimersByTime(30_000)
    expect(comments.threadNotices.value).toEqual({})
  })

  it('keeps the text of an unconfirmed write and reads the conversation again', async () => {
    post.mockResolvedValue(refusal('write_unconfirmed', 'Azure DevOps did not confirm the comment. Check whether it appears before you post it again.'))
    const { comments, onWritten } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('Looks good.')
    await comments.submit()

    expect(comments.draft.value).toBe('Looks good.')
    expect(comments.composerNotice.value?.tone).toBe('notice')
    expect(onWritten).toHaveBeenCalledTimes(1)
    expect(comments.pending.value).toEqual([])
  })

  it('asks before it discards a draft, and drops the draft without a question for another client', async () => {
    const { comments, clientId } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    comments.setDraft('Draft')
    comments.open({ threadId: '17' })
    expect(comments.discardQuestion.value).toBe(true)
    comments.keepDraft()
    expect(comments.composer.value).toEqual({ threadId: null })
    expect(comments.draft.value).toBe('Draft')

    comments.cancel()
    expect(comments.discardQuestion.value).toBe(true)
    comments.confirmDiscard()
    expect(comments.composer.value).toBeNull()
    expect(comments.draft.value).toBe('')

    comments.open({ threadId: '17' })
    comments.setDraft('Reply draft')
    clientId.value = 'client-b'
    await flushPromises()
    expect(comments.composer.value).toBeNull()
    expect(comments.draft.value).toBe('')
    expect(comments.discardQuestion.value).toBe(false)
  })

  it('shows a status refusal in the thread and reads the conversation after a confirmed status', async () => {
    setStatus.mockResolvedValueOnce(refusal('token_permission', 'Azure DevOps refused to change the status with your token (HTTP 403).'))
    setStatus.mockResolvedValueOnce({ written: true, commentId: null, threadKey: '17' })
    const { comments, onWritten } = setup()
    await flushPromises()

    await comments.setStatus('17', 'wontFix')
    expect(comments.threadNotices.value['17']).toMatchObject({ code: 'token_permission', tone: 'error', settingsLink: false })
    expect(onWritten).not.toHaveBeenCalled()

    await comments.setStatus('17', 'wontFix')
    expect(setStatus).toHaveBeenLastCalledWith('client-a', identity, '17', 'wontFix')
    expect(comments.threadNotices.value['17']).toBeUndefined()
    expect(onWritten).toHaveBeenCalledTimes(1)
  })

  it('offers no writes without the right to comment', async () => {
    getAccess.mockResolvedValue(access({ canComment: false, code: 'comment_role', message: 'Your role allows reading.', token: null }))
    const { comments } = setup()
    await flushPromises()

    comments.open({ threadId: null })
    await comments.setStatus('17', 'fixed')

    expect(comments.composer.value).toBeNull()
    expect(setStatus).not.toHaveBeenCalled()
  })

  describe('comments on lines', () => {
    function lineTarget(overrides: Partial<LineComposerTarget> = {}): LineComposerTarget {
      return {
        path: 'src/cart.ts', revisionKey: 'rev-1', side: 'new', line: 40, startLine: null, oldLine: null,
        startColumn: null, endColumn: null, quote: null, quoteNote: null, selectedLines: 0, text: '  return subtotal - discount',
        placed: true, ...overrides,
      }
    }

    it('posts the text with the anchor and waits at the line until the conversation lists the thread', async () => {
      post.mockResolvedValue({ written: true, commentId: '9', threadKey: 'file:src/cart.ts:40:9' })
      const { comments, onWritten } = setup()
      await flushPromises()

      comments.open({ threadId: null, line: lineTarget({ startLine: 38, oldLine: 39, startColumn: 3, endColumn: 9, quote: 'return' }) })
      expect(comments.generalComposerOpen.value).toBe(false)
      comments.setDraft('Round the discount.')
      await comments.submit()

      expect(post).toHaveBeenCalledWith('client-a', identity, 'Round the discount.', {
        revisionKey: 'rev-1', path: 'src/cart.ts', side: 'new', line: 40, startLine: 38, oldLine: 39, startColumn: 3, endColumn: 9, quote: 'return',
      })
      expect(onWritten).toHaveBeenCalledTimes(1)
      expect(comments.composer.value).toBeNull()
      expect(comments.pending.value).toEqual([
        expect.objectContaining({
          text: 'Round the discount.\n\n> ~~~\n> return\n> ~~~',
          commentId: '9',
          inThread: null,
          anchor: { path: 'src/cart.ts', side: 'new', line: 40 },
        }),
      ])
    })

    it('counts the quote against the limit of the text', async () => {
      const { comments } = setup()
      await flushPromises()

      comments.open({ threadId: null, line: lineTarget({ quote: 'x'.repeat(1500) }) })
      expect(comments.quoteLength.value).toBe('\n\n> ~~~\n> '.length + 1500 + '\n> ~~~'.length)
      comments.setDraft('y'.repeat(8000 - comments.quoteLength.value))
      expect(comments.textTooLong.value).toBe(false)
      comments.setDraft(comments.draft.value + 'y')
      expect(comments.textTooLong.value).toBe(true)
      expect(comments.canPost.value).toBe(false)
    })

    it('keeps the draft after new commits and keeps the line when the new diff still holds it', async () => {
      post.mockResolvedValueOnce(refusal('revision_changed', 'The pull request has a new revision. Load its changes again and choose the line.'))
      post.mockResolvedValueOnce({ written: true, commentId: '9', threadKey: '9' })
      const { comments } = setup()
      await flushPromises()

      comments.open({ threadId: null, line: lineTarget() })
      comments.setDraft('Round the discount.')
      await comments.submit()

      expect(comments.draft.value).toBe('Round the discount.')
      expect(comments.composerNotice.value).toMatchObject({
        code: 'revision_changed', message: 'The pull request has new commits. Load them, check the line and post again.', tone: 'notice',
      })

      comments.placeLine('rev-2', true)
      expect(comments.composer.value?.line).toMatchObject({ revisionKey: 'rev-2', placed: true })
      expect(comments.composerNotice.value).toBeNull()
      await comments.submit()
      expect(post).toHaveBeenLastCalledWith('client-a', identity, 'Round the discount.', expect.objectContaining({ revisionKey: 'rev-2', line: 40 }))
    })

    it('waits for a new line when new commits removed the line, and moves the draft there without a question', async () => {
      const { comments } = setup()
      await flushPromises()

      comments.open({ threadId: null, line: lineTarget() })
      comments.setDraft('Round the discount.')
      comments.placeLine('rev-2', false)

      expect(comments.composer.value?.line?.placed).toBe(false)
      expect(comments.composerNotice.value).toMatchObject({ message: 'The line is no longer part of the diff. Choose a line and post again.', tone: 'notice' })
      expect(comments.canPost.value).toBe(false)

      comments.open({ threadId: null, line: lineTarget({ revisionKey: 'rev-2', line: 41 }) })
      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.composer.value?.line).toMatchObject({ line: 41, revisionKey: 'rev-2', placed: true })
      expect(comments.draft.value).toBe('Round the discount.')
      expect(comments.canPost.value).toBe(true)
    })

    it('takes the line with the same number again after new commits changed its text, so the comment can be posted', async () => {
      const { comments } = setup()
      await flushPromises()

      comments.open({ threadId: null, line: lineTarget() })
      comments.setDraft('Round the discount.')
      comments.placeLine('rev-2', false)
      comments.open({ threadId: null, line: lineTarget({ revisionKey: 'rev-2', text: '  return Math.round(subtotal - discount)' }) })

      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.composer.value?.line).toMatchObject({ line: 40, revisionKey: 'rev-2', text: '  return Math.round(subtotal - discount)', placed: true })
      expect(comments.composerNotice.value).toBeNull()
      expect(comments.canPost.value).toBe(true)
    })

    it('moves the draft of a line composer that the Changes tab shows outside its line without a question', async () => {
      const { comments } = setup()
      await flushPromises()

      comments.open({ threadId: null, line: lineTarget() })
      comments.setDraft('Round the discount.')
      comments.open({ threadId: null, line: lineTarget({ line: 38 }) })
      expect(comments.discardQuestion.value).toBe(true)
      comments.keepDraft()

      comments.setOutsideLine(true)
      comments.open({ threadId: null, line: lineTarget({ line: 38 }) })
      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.composer.value?.line).toMatchObject({ line: 38, placed: true })
      expect(comments.draft.value).toBe('Round the discount.')
      expect(comments.outsideLine.value).toBe(false)

      // A reply is another composer, so the draft goes only after the question.
      comments.setOutsideLine(true)
      comments.open({ threadId: '17' })
      expect(comments.discardQuestion.value).toBe(true)
    })

    it('asks before a line composer replaces a draft of another composer', async () => {
      const { comments } = setup()
      await flushPromises()

      comments.open({ threadId: '17' })
      comments.setDraft('A reply.')
      comments.open({ threadId: null, line: lineTarget() })
      expect(comments.discardQuestion.value).toBe(true)
      comments.confirmDiscard()
      expect(comments.composer.value?.line?.line).toBe(40)
      expect(comments.draft.value).toBe('')

      // The same line opens no second composer.
      comments.setDraft('On the line.')
      comments.open({ threadId: null, line: lineTarget() })
      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.draft.value).toBe('On the line.')
    })
  })

  describe('edits and deletions of own comments', () => {
    const shownComments = (comments: UsePullRequestComments, threadId: string) =>
      comments.shownConversation.value?.threads.find((candidate) => candidate.threadId === threadId)?.comments.map((comment) => `${comment.commentId}:${comment.body}`)

    it('opens the edit composer with the text of the comment and asks before it discards a changed text only', async () => {
      const { comments, conversation } = setup()
      conversation.value = conversationOf([thread('17', ['1', '2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: '17', edit: { commentId: '2', text: 'Mine.' } })
      expect(comments.draft.value).toBe('Mine.')
      expect(comments.editingComment.value).toEqual({ threadId: '17', commentId: '2' })
      expect(comments.generalComposerOpen.value).toBe(false)

      // An unchanged text closes without a question.
      comments.cancel()
      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.composer.value).toBeNull()

      comments.open({ threadId: '17', edit: { commentId: '2', text: 'Mine.' } })
      comments.setDraft('Mine, edited.')
      comments.open({ threadId: '17' })
      expect(comments.discardQuestion.value).toBe(true)
      comments.keepDraft()
      expect(comments.editingComment.value).toEqual({ threadId: '17', commentId: '2' })
      expect(comments.draft.value).toBe('Mine, edited.')
    })

    it('saves an edit and shows the sent text until the conversation shows it', async () => {
      editOwn.mockResolvedValue({ written: true, commentId: '2', threadKey: '17' })
      const { comments, conversation, onWritten } = setup()
      conversation.value = conversationOf([thread('17', ['1', '2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: '17', edit: { commentId: '2', text: 'Mine.' } })
      comments.setDraft('Mine, edited.')
      await comments.submit()

      expect(editOwn).toHaveBeenCalledWith('client-a', identity, '17', '2', 'Mine, edited.')
      expect(onWritten).toHaveBeenCalledTimes(1)
      expect(comments.composer.value).toBeNull()
      expect(comments.written.value?.threadKey).toBe('17')
      expect(comments.pendingChangeOf('17', '2')).toMatchObject({ action: 'edit', text: 'Mine, edited.', provider: 'azureDevOps' })
      expect(shownComments(comments, '17')).toEqual(['1:Text', '2:Mine, edited.'])
      // The comment identifiers of Azure DevOps start again in every thread, so comment 2 of thread 18 stays unchanged.
      expect(comments.pendingChangeOf('18', '2')).toBeNull()

      conversation.value = conversationOf([thread('17', ['1', '2:alice:Mine, edited.'])])
      await flushPromises()
      expect(comments.pendingChanges.value).toEqual([])
    })

    it('keeps an edit that indents the text pending while the conversation shows the old text', async () => {
      editOwn.mockResolvedValue({ written: true, commentId: '2', threadKey: '17' })
      const { comments, conversation } = setup()
      conversation.value = conversationOf([thread('17', ['2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: '17', edit: { commentId: '2', text: 'Mine.' } })
      comments.setDraft('    Mine.')
      await comments.submit()
      conversation.value = conversationOf([thread('17', ['2:alice:Mine.'])])
      await flushPromises()
      expect(comments.pendingChangeOf('17', '2')).toMatchObject({ action: 'edit', text: '    Mine.' })

      conversation.value = conversationOf([thread('17', ['2:alice:    Mine.\r\n'])])
      await flushPromises()
      expect(comments.pendingChanges.value).toEqual([])
    })

    it('keeps the text in the composer and shows the refusal of an edit', async () => {
      editOwn.mockResolvedValue(refusal('not_own_comment', 'You can edit and delete only comments of the account alice of your token Azure DevOps work.'))
      const { comments, conversation, onWritten } = setup()
      conversation.value = conversationOf([thread('17', ['2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: '17', edit: { commentId: '2', text: 'Mine.' } })
      comments.setDraft('Mine, edited.')
      await comments.submit()

      expect(comments.editingComment.value).toEqual({ threadId: '17', commentId: '2' })
      expect(comments.draft.value).toBe('Mine, edited.')
      expect(comments.composerNotice.value).toMatchObject({ code: 'not_own_comment', tone: 'error' })
      expect(comments.pendingChanges.value).toEqual([])
      expect(onWritten).not.toHaveBeenCalled()
    })

    it('asks before a deletion and hides the comment until the conversation no longer lists it', async () => {
      let finish!: (value: unknown) => void
      deleteOwn.mockReturnValue(new Promise((resolve) => { finish = resolve }))
      const { comments, conversation, onWritten } = setup()
      conversation.value = conversationOf([thread('17', ['1', '2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: null })
      comments.setDraft('A general comment.')
      comments.askDelete('17', '2')
      expect(comments.deleteQuestion.value).toEqual({ threadId: '17', commentId: '2' })
      comments.keepComment()
      expect(comments.deleteQuestion.value).toBeNull()
      expect(deleteOwn).not.toHaveBeenCalled()

      comments.askDelete('17', '2')
      const deleting = comments.confirmDelete()
      expect(comments.deleteQuestion.value).toBeNull()
      expect(comments.writing.value).toEqual({ action: 'delete', threadId: '17', commentId: '2' })
      // The draft of the open composer stays editable while the deletion runs, and no other write starts.
      comments.setDraft('A general comment, longer.')
      expect(comments.draft.value).toBe('A general comment, longer.')
      expect(comments.canPost.value).toBe(false)
      finish({ written: true, commentId: '2', threadKey: '17' })
      await deleting

      expect(deleteOwn).toHaveBeenCalledWith('client-a', identity, '17', '2')
      expect(onWritten).toHaveBeenCalledTimes(1)
      expect(comments.pendingChangeOf('17', '2')).toMatchObject({ action: 'delete' })
      expect(shownComments(comments, '17')).toEqual(['1:Text'])

      conversation.value = conversationOf([thread('17', ['1'])])
      await flushPromises()
      expect(comments.pendingChanges.value).toEqual([])
    })

    it('leaves out a thread whose only comment the user deleted until the conversation is read again', async () => {
      deleteOwn.mockResolvedValue({ written: true, commentId: '2', threadKey: null })
      const { comments, conversation } = setup()
      conversation.value = conversationOf([thread('17', ['1']), thread('18', ['2:alice:Mine.'])])
      await flushPromises()

      await comments.deleteComment('18', '2')
      expect(comments.shownConversation.value?.threads.map((candidate) => candidate.threadId)).toEqual(['17'])
    })

    it('moves an open reply and the entries of a Forgejo thread to its new key after its first comment was deleted', async () => {
      deleteOwn.mockResolvedValue({ written: true, commentId: '158', threadKey: 'file:src/cart.ts:40:160' })
      reply.mockResolvedValue({ written: true, commentId: '161', threadKey: 'file:src/cart.ts:40:160' })
      const { comments, conversation } = setup()
      conversation.value = conversationOf([thread('file:src/cart.ts:40:158', ['158:alice:First.', '160'])])
      await flushPromises()

      comments.open({ threadId: 'file:src/cart.ts:40:158' })
      comments.setDraft('A reply.')
      await comments.deleteComment('file:src/cart.ts:40:158', '158')

      expect(comments.composer.value).toEqual({ threadId: 'file:src/cart.ts:40:160' })
      expect(comments.draft.value).toBe('A reply.')
      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.pendingChangeOf('file:src/cart.ts:40:160', '158')).toMatchObject({ action: 'delete' })

      // Until the conversation is read again, the thread can stand under its old key, without the deleted comment.
      expect(shownComments(comments, 'file:src/cart.ts:40:158')).toEqual(['160:Text'])
      await comments.submit()
      expect(reply).toHaveBeenCalledWith('client-a', identity, 'file:src/cart.ts:40:160', 'A reply.')
    })

    it('closes the reply of a thread that the deletion removed without a question', async () => {
      deleteOwn.mockResolvedValue({ written: true, commentId: '2', threadKey: null })
      const { comments, conversation } = setup()
      conversation.value = conversationOf([thread('18', ['2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: '18' })
      comments.setDraft('A reply.')
      await comments.deleteComment('18', '2')

      expect(comments.composer.value).toBeNull()
      expect(comments.draft.value).toBe('')
      expect(comments.discardQuestion.value).toBe(false)
    })

    it('shows a refused deletion in the thread, and reads the conversation again for a comment that no longer exists', async () => {
      deleteOwn.mockResolvedValueOnce(refusal('not_own_comment', 'You can edit and delete only comments of the account alice of your token Azure DevOps work.'))
      deleteOwn.mockResolvedValueOnce(refusal('comment_not_found', 'The comment no longer exists.'))
      const { comments, conversation, onWritten } = setup()
      conversation.value = conversationOf([thread('17', ['2:alice:Mine.'])])
      await flushPromises()

      await comments.deleteComment('17', '2')
      expect(comments.threadNotices.value['17']).toMatchObject({ code: 'not_own_comment', tone: 'error' })
      expect(onWritten).not.toHaveBeenCalled()
      expect(shownComments(comments, '17')).toEqual(['2:Mine.'])

      await comments.deleteComment('17', '2')
      expect(comments.threadNotices.value['17']).toMatchObject({ code: 'comment_not_found', message: 'The comment no longer exists.' })
      expect(onWritten).toHaveBeenCalledTimes(1)
    })

    it('reads the conversation again after 5 and 15 seconds while an edit waits, and then shows the text of the provider', async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
      editOwn.mockResolvedValue({ written: true, commentId: '2', threadKey: '17' })
      const { comments, conversation, onWritten } = setup()
      conversation.value = conversationOf([thread('17', ['2:alice:Mine.'])])
      await flushPromises()

      comments.open({ threadId: '17', edit: { commentId: '2', text: 'Mine.' } })
      comments.setDraft('Mine, edited.')
      await comments.submit()
      expect(onWritten).toHaveBeenCalledTimes(1)

      expect(FOLLOW_UP_READS_MS).toEqual([5_000, 15_000])
      await vi.advanceTimersByTimeAsync(5_000)
      expect(onWritten).toHaveBeenCalledTimes(2)
      expect(shownComments(comments, '17')).toEqual(['2:Mine, edited.'])

      await vi.advanceTimersByTimeAsync(10_000)
      expect(onWritten).toHaveBeenCalledTimes(3)
      expect(comments.pendingChanges.value).toEqual([])
      expect(shownComments(comments, '17')).toEqual(['2:Mine.'])
    })

    it('reads nothing more once the conversation shows every entry', async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
      post.mockResolvedValue({ written: true, commentId: '501', threadKey: '501' })
      const { comments, conversation, onWritten } = setup()
      await flushPromises()
      onWritten.mockImplementation(async () => {
        conversation.value = conversationOf([thread('17', ['1']), thread('501', ['501'])])
      })

      comments.open({ threadId: null })
      comments.setDraft('Looks good.')
      await comments.submit()
      expect(comments.pending.value).toEqual([])

      await vi.advanceTimersByTimeAsync(15_000)
      expect(onWritten).toHaveBeenCalledTimes(1)
    })
  })
})
