// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { renderComment, type CommentImageBase, type RenderedComment } from '@/features/reviews/postedCommentMarkdown'

/**
 * A thread as the thread components show it: a retained thread, or a thread of the conversation of the PR view, which
 * adds the kind of the thread and the state of a review summary.
 */
export interface DisplayThread {
    threadId?: string | null
    kind?: 'general' | 'file' | 'reviewSummary' | 'activity'
    filePath?: string | null
    line?: number | null
    /** The line on the old side for a thread on the old side of the diff. */
    oldLine?: number | null
    /** The first line of a range; the thread stands at its last line. */
    startLine?: number | null
    status?: string | null
    reviewState?: string | null
    comments?: DisplayComment[] | null
}

/** A comment as the thread components show it. The conversation of the PR view adds the display name and the edit time. */
export interface DisplayComment {
    commentId?: string | null
    authorIdentity?: string | null
    authorDisplayName?: string | null
    isAiAuthored?: boolean
    /** Whether the provider wrote the comment itself to record an activity, such as a vote or a push. */
    isSystem?: boolean
    publishedAt?: string | null
    editedAt?: string | null
    body?: string | null
    originatingJobId?: string | null
}

/**
 * Renders a comment with its suggested changes apart from its text. A comment of ProPR also gives the labels of its
 * badge line, and its fix between the markers of ProPR counts as a suggested change.
 */
export function renderThreadComment(comment: DisplayComment, images?: CommentImageBase | null): RenderedComment {
    return renderComment(comment.body, { images, propr: comment.isAiAuthored === true })
}

/** The renderings of the comments of the threads, by comment, so a template renders each comment once. */
export function renderThreadComments(threads: readonly DisplayThread[], images?: CommentImageBase | null): Map<DisplayComment, RenderedComment> {
    const rendered = new Map<DisplayComment, RenderedComment>()
    for (const comment of threads.flatMap(thread => thread.comments ?? [])) rendered.set(comment, renderThreadComment(comment, images))
    return rendered
}

/**
 * The location of a thread: its file and line, its file and the lines of a range as the header of an inline thread gives
 * them, the file alone, or the pull request as a whole.
 */
export function threadLocation(thread: Pick<DisplayThread, 'filePath' | 'line' | 'oldLine' | 'startLine'>): string {
    if (!thread.filePath) return 'Pull request'
    const last = thread.line ?? thread.oldLine
    if (last != null && thread.startLine != null && thread.startLine < last) return `${thread.filePath} · ${threadLines(thread)}`
    if (thread.line != null) return `${thread.filePath}:${thread.line}`
    return thread.oldLine != null ? `${thread.filePath} · Old line ${thread.oldLine}` : `${thread.filePath} · File-level`
}

/**
 * The lines of a thread on a file as its header shows them: `L12`, `L10–L12` for a range, and `Old L7` for a line on the
 * old side. Null for a thread without a line.
 */
export function threadLines(thread: Pick<DisplayThread, 'line' | 'oldLine' | 'startLine'>): string | null {
    const old = thread.line == null
    const last = thread.line ?? thread.oldLine
    if (last == null) return null
    const first = thread.startLine != null && thread.startLine < last ? `L${thread.startLine}–` : ''
    return `${old ? 'Old ' : ''}${first}L${last}`
}

const REVIEW_STATES: Record<string, string> = {
    approved: 'Approved',
    changes_requested: 'Changes requested',
    request_changes: 'Changes requested',
    commented: 'Commented',
    comment: 'Commented',
    dismissed: 'Dismissed',
    pending: 'Pending',
}

/** The state of a review summary as the console labels it, such as "Approved" for the GitHub state `APPROVED`. */
export function reviewStateLabel(state: string | null | undefined): string | null {
    if (!state) return null
    const label = REVIEW_STATES[state.toLowerCase()]
    if (label) return label
    const words = state.replaceAll('_', ' ').toLowerCase()
    return words.charAt(0).toUpperCase() + words.slice(1)
}

// The names of the thread statuses of Azure DevOps, GitHub and GitLab, by the lower-case name of the provider or the API.
const THREAD_STATUSES: Record<string, string> = {
    active: 'Active',
    pending: 'Pending',
    fixed: 'Fixed',
    wontfix: 'Won\'t fix',
    closed: 'Closed',
    bydesign: 'By design',
}

/** The name of a thread status as the console shows it, such as "Won't fix" for the Azure DevOps status `WontFix`. */
export function threadStatusLabel(status: string): string {
    return THREAD_STATUSES[status.trim().toLowerCase()] ?? status
}

export function commentAuthor(comment: DisplayComment): string {
    return comment.authorDisplayName || comment.authorIdentity || (comment.isAiAuthored ? 'AI reviewer' : 'Unknown author')
}

export function formatCommentTime(iso: string | null | undefined): string {
    if (!iso) return ''
    const date = new Date(iso)
    if (Number.isNaN(date.getTime())) return iso
    return date.toLocaleDateString() + ' ' + date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
}
