// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { DiffSide } from '@/features/job-protocol/components/diffLineAnchor'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { threadStatusLabel } from '@/features/reviews/threadDisplay'
import type { PullRequestCommentAccess, PullRequestThreadStatusName } from '@/services/pullRequestCommentsService'
import type { ScmProvider } from '@/services/pullRequestHubService'
import type { PullRequestViewThread } from '@/services/pullRequestViewService'

/** ProPR posts a comment or a reply of 1 to 8,000 characters. */
export const COMMENT_TEXT_LIMIT = 8_000

/** The refusals that a change in the Source control accounts of the user's settings resolves. */
const SETTINGS_CODES = new Set(['no_covering_token', 'token_refused', 'same_account_as_connection'])

/** The status names of the API in lower case. */
const STATUS_NAMES = new Set(['active', 'pending', 'fixed', 'wontfix', 'closed', 'bydesign'])

/** The threads that the provider counts as open. The other statuses resolve a thread. */
const OPEN_STATUSES = new Set(['active', 'pending'])

/** A status that the user can choose for a thread, with the name of the chip. */
export interface StatusChoice {
    status: PullRequestThreadStatusName
    label: string
}

/**
 * The status control of a thread: a menu of every status on Azure DevOps, a single Resolve or Reopen button on GitHub
 * and GitLab, and no control where the provider or the thread has no status.
 */
export type StatusControl =
    | { kind: 'menu'; choices: StatusChoice[] }
    | { kind: 'toggle'; action: 'resolve' | 'reopen'; status: PullRequestThreadStatusName; label: string }

/** Whether a thread status counts as open: Active and Pending do, every other status resolves the thread. */
export function isOpenStatus(status: string): boolean {
    return OPEN_STATUSES.has(status.trim().toLowerCase())
}

/** Whether a thread takes a reply: every thread with a key, except the entries that the provider wrote itself. */
export function takesReply(thread: Pick<PullRequestViewThread, 'threadId' | 'kind'>): boolean {
    return !!thread.threadId && thread.kind !== 'activity'
}

/**
 * The status control of a thread. The provider offers the statuses of the comment access, and a thread takes a status
 * when it is a general or a file thread with a status, as GitHub resolves only review threads and GitLab only
 * resolvable discussions.
 */
export function statusControl(
    provider: ScmProvider,
    thread: Pick<PullRequestViewThread, 'threadId' | 'kind' | 'status'>,
    statuses: readonly string[],
): StatusControl | null {
    if (!thread.threadId || !thread.status || (thread.kind !== 'general' && thread.kind !== 'file')) return null
    const offered = statuses.filter((status): status is PullRequestThreadStatusName => STATUS_NAMES.has(status.toLowerCase()))
    if (offered.length === 0) return null
    if (provider === 'azureDevOps') {
        return { kind: 'menu', choices: offered.map((status) => ({ status, label: threadStatusLabel(status) })) }
    }
    if (provider !== 'github' && provider !== 'gitLab') return null
    const open = isOpenStatus(thread.status)
    const wanted = open ? 'fixed' : 'active'
    const status = offered.find((candidate) => candidate.toLowerCase() === wanted)
    if (!status) return null
    return open
        ? { kind: 'toggle', action: 'resolve', status, label: 'Resolve' }
        : { kind: 'toggle', action: 'reopen', status, label: 'Reopen' }
}

/** The parts of a thread that decide how ProPR posts a reply to it. */
export type ReplyThread = Pick<PullRequestViewThread, 'kind'> & Partial<Pick<PullRequestViewThread, 'line' | 'oldLine'>>

/**
 * The note above the reply box where the provider has no reply to the thread. GitHub has no replies to an issue
 * comment or a review summary, so ProPR posts a new comment that quotes the comment, and the reply appears as a thread
 * of its own. Forgejo has no API for replies: on a thread on a line, ProPR posts a review comment on the same line,
 * which Forgejo shows in the same thread, and on every other comment a new comment that quotes it.
 */
export function replyNote(provider: ScmProvider, thread: ReplyThread): string | null {
    if (provider === 'github' && thread.kind === 'general') {
        return 'GitHub has no replies to this comment. ProPR posts your reply as a new comment that quotes it.'
    }
    if (provider === 'github' && thread.kind === 'reviewSummary') {
        return 'GitHub has no replies to a review summary. ProPR posts your reply as a new comment that quotes it.'
    }
    if (provider === 'forgejo' && isLineThread(thread)) {
        return 'Forgejo has no API for replies. ProPR posts your reply as a new review comment on the same line.'
    }
    if (provider === 'forgejo') {
        return 'Forgejo has no API for replies. ProPR posts your reply as a new comment that quotes the last comment of this thread.'
    }
    return null
}

/**
 * Whether a reply to the thread creates a thread of its own, which is the case for every quote reply. A reply to a
 * Forgejo thread on a line is a review comment on the same line, which the conversation lists in the same thread.
 */
export function replyOpensThread(provider: ScmProvider, thread: ReplyThread): boolean {
    if (provider === 'forgejo' && isLineThread(thread)) return false
    return replyNote(provider, thread) !== null
}

/** Whether the thread is a file thread on a line of the new or the old side. */
function isLineThread(thread: ReplyThread): boolean {
    return thread.kind === 'file' && ((thread.line ?? 0) > 0 || (thread.oldLine ?? 0) > 0)
}

/** The parts of a comment that decide whether it belongs to the user. */
export interface OwnCommentCandidate {
    commentId?: string | null
    authorIdentity?: string | null
    isAiAuthored?: boolean
    isSystem?: boolean
}

/**
 * Whether the comment belongs to the user: its author is the account of the user's token, compared without case and
 * after trimming, as the mark You compares them. A comment of ProPR and an entry that the provider wrote belong to no
 * user.
 */
export function isOwnComment(comment: OwnCommentCandidate, ownLogin: string | null | undefined): boolean {
    const own = ownLogin?.trim().toLowerCase()
    return !!own && !comment.isAiAuthored && !comment.isSystem && comment.authorIdentity?.trim().toLowerCase() === own
}

/** The changes that the user can make to a comment. */
export interface OwnCommentActions {
    edit: boolean
    delete: boolean
}

/**
 * Whether the user can edit and delete a comment: the user can comment, the comment belongs to the account of the
 * user's token, and the comment access lists the kind of its thread for the action. GitHub edits review summaries, and
 * no provider deletes one.
 */
export function ownCommentActions(
    access: Pick<PullRequestCommentAccess, 'canComment' | 'token' | 'editableThreadKinds' | 'deletableThreadKinds'> | null,
    thread: { threadId?: string | null; kind?: string | null },
    comment: OwnCommentCandidate,
): OwnCommentActions {
    if (!access?.canComment || !thread.threadId || !comment.commentId || !thread.kind || thread.kind === 'activity'
        || !isOwnComment(comment, access.token?.accountLogin)) {
        return { edit: false, delete: false }
    }
    return {
        edit: access.editableThreadKinds.includes(thread.kind),
        delete: access.deletableThreadKinds.includes(thread.kind),
    }
}

/** The question before ProPR deletes a comment of the user at the provider. */
export function deleteQuestion(provider: ScmProvider): string {
    return `Delete your comment on ${providerLabel(provider)}? The comment cannot be restored.`
}

/** Whether the refusal comes with the link to the Source control accounts of the settings. */
export function offersSettingsLink(code: string | null | undefined): boolean {
    return !!code && SETTINGS_CODES.has(code)
}

/** The lines of a new thread on a file, as the line composer shows and the rules below read them. */
export interface LineCommentLines {
    side: DiffSide
    line: number
    startLine: number | null
    quote: string | null
    selectedLines: number
}

/**
 * The text that ProPR posts for a comment on lines: the text of the user, followed by the selected text as a quoted
 * fence of tildes, one tilde longer than the longest run of three or more tildes in the quote. ProPR builds the same text
 * on the server and counts it against the limit of 8,000 characters.
 */
export function lineCommentBody(text: string, quote: string | null): string {
    if (!quote?.trim()) return text
    const longest = Math.max(2, ...(quote.match(/~{3,}/g) ?? []).map((run) => run.length))
    const fence = '~'.repeat(Math.max(3, longest + 1))
    const lines = quote.replace(/\r\n|[\r\u0085\u2028\u2029\f]/g, '\n').replace(/\n+$/, '').split('\n').map((line) => `> ${line}`)
    return `${text}\n\n> ${fence}\n${lines.join('\n')}\n> ${fence}`
}

/** The lines of a new thread as the composer names them, such as "line 12", "lines 10 to 12" or "old line 7". */
export function lineCommentLabel(lines: Pick<LineCommentLines, 'side' | 'line' | 'startLine'>): string {
    const old = lines.side === 'old' ? 'old ' : ''
    return lines.startLine != null && lines.startLine < lines.line
        ? `${old}lines ${lines.startLine} to ${lines.line}`
        : `${old}line ${lines.line}`
}

/**
 * The note above a line composer about where the comment appears. GitLab and Forgejo have no comments on a range, so
 * ProPR places a comment on several lines on the last line and quotes the selection. A selection that is no range of
 * one side, such as removed and added lines together, becomes a comment on its last line on every provider.
 */
export function lineCommentNote(provider: ScmProvider, lines: LineCommentLines): string | null {
    if (lines.startLine != null && (provider === 'gitLab' || provider === 'forgejo')) {
        return `${providerLabel(provider)} anchors the comment on the last selected line and quotes the selection.`
    }
    if (lines.startLine == null && lines.selectedLines > 1) {
        return 'The selection is not one range of lines on one side, so ProPR posts the comment on its last line and quotes the selection.'
    }
    return null
}
