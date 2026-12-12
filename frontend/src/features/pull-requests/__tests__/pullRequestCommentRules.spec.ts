// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import {
  deleteQuestion,
  isOpenStatus,
  isOwnComment,
  lineCommentBody,
  lineCommentLabel,
  lineCommentNote,
  offersSettingsLink,
  ownCommentActions,
  replyNote,
  replyOpensThread,
  statusControl,
  takesReply,
} from '@/features/pull-requests/pullRequestCommentRules'
import { threadStatusLabel } from '@/features/reviews/threadDisplay'

const ALL = ['active', 'pending', 'fixed', 'wontFix', 'closed', 'byDesign']
const GENERAL_AND_FILE = ['general', 'file']
const RESOLVE_OR_REOPEN = ['active', 'fixed']

describe('pull request comment rules', () => {
  it('offers a reply on every thread with a key except the activity of the provider', () => {
    expect(takesReply({ threadId: 'comment-1', kind: 'general' })).toBe(true)
    expect(takesReply({ threadId: '17', kind: 'file' })).toBe(true)
    expect(takesReply({ threadId: 'review-3', kind: 'reviewSummary' })).toBe(true)
    expect(takesReply({ threadId: 'system-notes', kind: 'activity' })).toBe(false)
    expect(takesReply({ threadId: '', kind: 'general' })).toBe(false)
  })

  it('offers every status of Azure DevOps with the names of the chip', () => {
    const control = statusControl('azureDevOps', { threadId: '17', kind: 'file', status: 'Active' }, ALL)

    expect(control).toEqual({
      kind: 'menu',
      choices: [
        { status: 'active', label: 'Active' },
        { status: 'pending', label: 'Pending' },
        { status: 'fixed', label: 'Fixed' },
        { status: 'wontFix', label: 'Won\'t fix' },
        { status: 'closed', label: 'Closed' },
        { status: 'byDesign', label: 'By design' },
      ],
    })
  })

  it('offers Resolve on an open thread and Reopen on a resolved thread of GitHub and GitLab', () => {
    expect(statusControl('github', { threadId: 't', kind: 'file', status: 'Active' }, RESOLVE_OR_REOPEN))
      .toEqual({ kind: 'toggle', action: 'resolve', status: 'fixed', label: 'Resolve' })
    expect(statusControl('gitLab', { threadId: 't', kind: 'general', status: 'Fixed' }, RESOLVE_OR_REOPEN))
      .toEqual({ kind: 'toggle', action: 'reopen', status: 'active', label: 'Reopen' })
  })

  it('offers no status control on Forgejo, for threads without a status and for review summaries', () => {
    expect(statusControl('forgejo', { threadId: 't', kind: 'file', status: 'Active' }, [])).toBeNull()
    expect(statusControl('github', { threadId: 'comment-1', kind: 'general', status: null }, RESOLVE_OR_REOPEN)).toBeNull()
    expect(statusControl('azureDevOps', { threadId: 'r', kind: 'reviewSummary', status: 'Active' }, ALL)).toBeNull()
    expect(statusControl('azureDevOps', { threadId: 'a', kind: 'activity', status: 'Active' }, ALL)).toBeNull()
  })

  it('counts Active and Pending as open and every other status as resolved', () => {
    expect(isOpenStatus('Active')).toBe(true)
    expect(isOpenStatus('pending')).toBe(true)
    expect(isOpenStatus('Fixed')).toBe(false)
    expect(isOpenStatus('WontFix')).toBe(false)
  })

  it('names the statuses as the chip shows them', () => {
    expect(threadStatusLabel('WontFix')).toBe('Won\'t fix')
    expect(threadStatusLabel('byDesign')).toBe('By design')
    expect(threadStatusLabel('Unknown')).toBe('Unknown')
  })

  it('explains the quote reply where the provider has no reply to the thread', () => {
    expect(replyNote('github', { kind: 'general' })).toBe(
      'GitHub has no replies to this comment. ProPR posts your reply as a new comment that quotes it.')
    expect(replyNote('github', { kind: 'reviewSummary' })).toContain('review summary')
    expect(replyNote('github', { kind: 'file', line: 5 })).toBeNull()
    expect(replyNote('forgejo', { kind: 'general' })).toContain('as a new comment that quotes the last comment')
    expect(replyNote('forgejo', { kind: 'file', line: null, oldLine: null })).toContain('as a new comment that quotes the last comment')
    expect(replyNote('azureDevOps', { kind: 'general' })).toBeNull()
    expect(replyNote('gitLab', { kind: 'general' })).toBeNull()
    expect(replyOpensThread('forgejo', { kind: 'general' })).toBe(true)
    expect(replyOpensThread('github', { kind: 'reviewSummary' })).toBe(true)
    expect(replyOpensThread('gitLab', { kind: 'file', line: 5 })).toBe(false)
  })

  it('posts a reply to a Forgejo thread on a line as a review comment on the same line, in the same thread', () => {
    expect(replyNote('forgejo', { kind: 'file', line: 12 })).toBe(
      'Forgejo has no API for replies. ProPR posts your reply as a new review comment on the same line.')
    expect(replyNote('forgejo', { kind: 'file', line: null, oldLine: 7 })).toContain('on the same line')
    expect(replyOpensThread('forgejo', { kind: 'file', line: 12 })).toBe(false)
    expect(replyOpensThread('forgejo', { kind: 'file', line: null, oldLine: 7 })).toBe(false)
  })

  it('links to the source control accounts for the refusals that the settings resolve', () => {
    expect(offersSettingsLink('no_covering_token')).toBe(true)
    expect(offersSettingsLink('token_refused')).toBe(true)
    expect(offersSettingsLink('same_account_as_connection')).toBe(true)
    expect(offersSettingsLink('comment_role')).toBe(false)
    expect(offersSettingsLink('personal_tokens_disabled')).toBe(false)
    expect(offersSettingsLink(null)).toBe(false)
  })
})

describe('comments on lines', () => {
  it('appends the quote as a quoted fence of tildes that the quote cannot end', () => {
    expect(lineCommentBody('Check this.', null)).toBe('Check this.')
    expect(lineCommentBody('Check this.', 'const a = 1\r\nconst b = 2\n\n')).toBe('Check this.\n\n> ~~~\n> const a = 1\n> const b = 2\n> ~~~')
    expect(lineCommentBody('Fence.', 'a ~~~~ b')).toBe('Fence.\n\n> ~~~~~\n> a ~~~~ b\n> ~~~~~')
  })

  it('names the lines of a new thread', () => {
    expect(lineCommentLabel({ side: 'new', line: 12, startLine: null })).toBe('line 12')
    expect(lineCommentLabel({ side: 'new', line: 12, startLine: 10 })).toBe('lines 10 to 12')
    expect(lineCommentLabel({ side: 'old', line: 7, startLine: null })).toBe('old line 7')
  })

  it('notes where GitLab and Forgejo place a range and where a selection without a range goes', () => {
    const range = { side: 'new' as const, line: 12, startLine: 10, quote: 'a\nb\nc', selectedLines: 3 }
    expect(lineCommentNote('gitLab', range)).toBe('GitLab anchors the comment on the last selected line and quotes the selection.')
    expect(lineCommentNote('forgejo', range)).toBe('Forgejo anchors the comment on the last selected line and quotes the selection.')
    expect(lineCommentNote('github', range)).toBeNull()
    expect(lineCommentNote('azureDevOps', range)).toBeNull()
    expect(lineCommentNote('github', { ...range, startLine: null })).toBe(
      'The selection is not one range of lines on one side, so ProPR posts the comment on its last line and quotes the selection.')
    expect(lineCommentNote('gitLab', { side: 'new', line: 12, startLine: null, quote: null, selectedLines: 0 })).toBeNull()
  })
})

describe('rules of own comments', () => {
  const own = { commentId: '9', authorIdentity: ' Alice ', isAiAuthored: false, isSystem: false }
  const access = (overrides = {}) => ({
    canComment: true,
    token: { credentialId: 'c1', displayName: 'Work token', accountLogin: 'alice' },
    editableThreadKinds: GENERAL_AND_FILE,
    deletableThreadKinds: GENERAL_AND_FILE,
    ...overrides,
  })

  it('takes a comment of the account of the token as own, compared without case and after trimming', () => {
    expect(isOwnComment(own, 'ALICE')).toBe(true)
    expect(isOwnComment({ ...own, authorIdentity: 'bob' }, 'alice')).toBe(false)
    expect(isOwnComment({ ...own, isAiAuthored: true }, 'alice')).toBe(false)
    expect(isOwnComment({ ...own, isSystem: true }, 'alice')).toBe(false)
    expect(isOwnComment(own, null)).toBe(false)
    expect(isOwnComment({ ...own, authorIdentity: null }, ' ')).toBe(false)
  })

  it('offers Edit and Delete on an own comment in the kinds of thread of the comment access', () => {
    expect(ownCommentActions(access(), { threadId: 'comment-9', kind: 'general' }, own)).toEqual({ edit: true, delete: true })
    expect(ownCommentActions(access(), { threadId: 'file:src/cart.ts:40:9', kind: 'file' }, own)).toEqual({ edit: true, delete: true })
    expect(ownCommentActions(access(), { threadId: 'review-9', kind: 'reviewSummary' }, own)).toEqual({ edit: false, delete: false })
    expect(ownCommentActions(access({ editableThreadKinds: [...GENERAL_AND_FILE, 'reviewSummary'] }), { threadId: 'review-9', kind: 'reviewSummary' }, own))
      .toEqual({ edit: true, delete: false })
  })

  it('offers nothing on another comment, an activity entry, a thread without a key or without the right to comment', () => {
    const none = { edit: false, delete: false }
    expect(ownCommentActions(access(), { threadId: 'comment-9', kind: 'general' }, { ...own, authorIdentity: 'bob' })).toEqual(none)
    expect(ownCommentActions(access({ editableThreadKinds: ['activity'], deletableThreadKinds: ['activity'] }), { threadId: 'system-notes', kind: 'activity' }, own))
      .toEqual(none)
    expect(ownCommentActions(access(), { threadId: null, kind: 'general' }, own)).toEqual(none)
    expect(ownCommentActions(access(), { threadId: 'comment-9', kind: 'general' }, { ...own, commentId: null })).toEqual(none)
    expect(ownCommentActions(access({ canComment: false }), { threadId: 'comment-9', kind: 'general' }, own)).toEqual(none)
    expect(ownCommentActions(null, { threadId: 'comment-9', kind: 'general' }, own)).toEqual(none)
  })

  it('asks before the deletion with the name of the provider', () => {
    expect(deleteQuestion('forgejo')).toBe('Delete your comment on Forgejo? The comment cannot be restored.')
    expect(deleteQuestion('azureDevOps')).toBe('Delete your comment on Azure DevOps? The comment cannot be restored.')
  })
})
