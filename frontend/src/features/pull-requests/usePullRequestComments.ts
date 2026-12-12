// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import type { DiffSide } from '@/features/job-protocol/components/diffLineAnchor'
import {
    COMMENT_TEXT_LIMIT,
    lineCommentBody,
    offersSettingsLink,
    replyOpensThread,
} from '@/features/pull-requests/pullRequestCommentRules'
import { UNLICENSED_CODE, UNLICENSED_FALLBACK } from '@/features/pull-requests/pullRequestActionsLicense'
import type { ConversationTarget } from '@/features/pull-requests/usePullRequestConversation'
import {
    deleteOwnPullRequestComment,
    editOwnPullRequestComment,
    getPullRequestCommentAccess,
    postPullRequestComment,
    replyToPullRequestThread,
    setPullRequestThreadStatus,
    type PullRequestCommentAccess,
    type PullRequestCommentAnchor,
    type PullRequestCommentRefusal,
    type PullRequestCommentResult,
    type PullRequestThreadStatusName,
} from '@/services/pullRequestCommentsService'
import { addPullRequestReviewDraft, type PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'
import type { PostedDraft } from '@/features/pull-requests/usePullRequestReviewDrafts'
import type { ScmProvider } from '@/services/pullRequestHubService'
import type { PullRequestViewConversation, PullRequestViewThread } from '@/services/pullRequestViewService'

/** The thread whose reply box is open, or null for the box of a general comment or of a new thread on lines. */
export interface ComposerTarget {
    threadId: string | null
    /** The lines of a changed file that a new thread comments on; absent for a general comment and a reply. */
    line?: LineComposerTarget | null
    /** The comment of the user whose text the composer replaces; absent for a new comment and a reply. */
    edit?: EditTarget | null
}

/** The comment of the user that the composer edits, in the thread of the composer. */
export interface EditTarget {
    commentId: string
    /** The text of the comment when the composer opened, with the quote of a comment on selected code. */
    text: string
}

/** A comment of a thread, as the tabs name the comment that the user edits. */
export interface CommentRef {
    threadId: string
    commentId: string
}

/** The lines of a changed file that the line composer of the Changes tab comments on. */
export interface LineComposerTarget {
    path: string
    /** The revision of the diff in which the user chose the lines. */
    revisionKey: string
    side: DiffSide
    /** The line, or the last line of a range. */
    line: number
    startLine: number | null
    /** For a context line, its line on the old side. */
    oldLine: number | null
    startColumn: number | null
    endColumn: number | null
    /** The selected text, which ProPR appends as a quote, or null. */
    quote: string | null
    /** The note about a quote that holds less than the selection, or null. */
    quoteNote: string | null
    /** The number of selected lines; 0 for a line chosen with the button at its number. */
    selectedLines: number
    /** The text of the line, against which the diff of new commits is checked. */
    text: string
    /** For a range, the text of each of its lines, against which the diff of new commits is checked as well. */
    rangeTexts?: string[] | null
    /** False after new commits removed the line: the composer waits until the user chooses a line. */
    placed: boolean
}

/** The line of a new thread whose comment the conversation does not list yet. */
export interface PendingAnchor {
    path: string
    side: DiffSide
    line: number
}

/** A refusal or a notice of a write, shown in the composer or in the action row of the thread. */
export interface CommentNotice {
    code: string | null
    message: string
    /**
     * `notice` for an outcome that the provider did not confirm and for a comment on lines that new commits ask the user
     * to place again, `error` for a refusal or a failed request.
     */
    tone: 'error' | 'notice'
    /** Whether the link to the Source control accounts of the settings follows the message. */
    settingsLink: boolean
}

/** A comment that the provider confirmed and that the conversation does not list yet. */
export interface PendingComment {
    id: number
    /** The body that ProPR posted, with the quote of a comment on selected code. */
    text: string
    commentId: string | null
    threadKey: string | null
    /** The thread below whose comments the entry stands, or null when the comment opened a thread of its own. */
    inThread: string | null
    provider: ScmProvider
    /** For a new thread on lines, its line, at which the Changes tab shows the entry. */
    anchor?: PendingAnchor | null
}

/**
 * An edit or a deletion of a comment of the user that the provider confirmed and that the conversation does not show
 * yet. Until then, the tabs show the sent text in place of the comment, or leave the deleted comment out.
 */
export interface PendingChange {
    id: number
    action: 'edit' | 'delete'
    /**
     * The keys of the thread of the comment. After a deletion on Forgejo, the thread of a line can hold the other
     * comments under a new key, and the conversation can list either key until it is read again.
     */
    threadKeys: string[]
    commentId: string
    /** The sent text of an edit; null for a deletion. */
    text: string | null
    provider: ScmProvider
}

/** The write that runs: one at a time per pull request. */
export interface RunningWrite {
    action: 'post' | 'reply' | 'line' | 'status' | 'edit' | 'delete'
    threadId: string | null
    /** The comment of an edit or a deletion. */
    commentId?: string | null
    /** True while ProPR stores the text of the composer as a draft of the review, and sends nothing to the provider. */
    draft?: boolean
}

/** The review of the user, to which the composer adds its text in place of posting it. */
export interface ComposerReview {
    /** Whether the review holds a draft already. */
    active: () => boolean
    /** Takes the draft that ProPR stored. */
    added: (draft: PullRequestReviewDraft) => void
}

/** The thread that the last confirmed write created or changed, which the tab shows and highlights. */
export interface WrittenThread {
    threadKey: string
    sequence: number
}

export interface CommentOptions {
    /** The pull request and client, or null while the view shows no overview. */
    target: () => ConversationTarget | null
    /** Whether the access is read; the view reads it once the Conversation tab has been opened. */
    enabled: () => boolean
    /** The conversation on screen, against which the pending entries are checked. */
    conversation: () => PullRequestViewConversation | null
    /** Called after every confirmed or unconfirmed write, so the view reads the conversation again. */
    onWritten: () => Promise<void> | void
    /** The review of the user; without it, the composers only post. */
    review?: ComposerReview
}

// The refusals that change what the access check answers, so the access is read again after them.
const ACCESS_CODES = new Set([
    UNLICENSED_CODE,
    'comment_role',
    'personal_tokens_disabled',
    'no_covering_token',
    'token_refused',
    'not_live',
    'elevation_required',
])

function keyOf(target: ConversationTarget | null): string {
    if (!target) return ''
    const { provider, host, repository, number } = target.identity
    return `${target.clientId}|${provider}|${host.toLowerCase()}|${repository.toLowerCase()}|${number}`
}

/**
 * After a confirmed write whose comment, edit or deletion the conversation does not show yet, the conversation is read
 * again at these times after the write. An edit or a deletion that the conversation still does not show after the last
 * read ends there, so the comment shows the text that the provider lists.
 */
export const FOLLOW_UP_READS_MS = [5_000, 15_000] as const

// The answer to a comment on lines of an earlier revision. The Changes tab offers to load the new commits next to it.
const REVISION_CHANGED_MESSAGE = 'The pull request has new commits. Load them, check the line and post again.'
const LINE_REMOVED_MESSAGE = 'The line is no longer part of the diff. Choose a line and post again.'

function lineKey(line: LineComposerTarget): string {
    return [line.path, line.side, line.line, line.startLine ?? '', line.quote ?? ''].join('|')
}

function anchorOf(line: LineComposerTarget): PullRequestCommentAnchor {
    return {
        revisionKey: line.revisionKey,
        path: line.path,
        side: line.side,
        line: line.line,
        startLine: line.startLine,
        oldLine: line.oldLine,
        startColumn: line.startColumn,
        endColumn: line.endColumn,
        quote: line.quote,
    }
}

function sameTarget(left: ComposerTarget, right: ComposerTarget): boolean {
    if (left.line || right.line) return !!left.line && !!right.line && lineKey(left.line) === lineKey(right.line)
    if (left.edit || right.edit) return left.threadId === right.threadId && left.edit?.commentId === right.edit?.commentId
    return left.threadId === right.threadId
}

// Providers can store a text with other line ends or without its trailing blank lines. Leading spaces stay, because they
// change how Markdown renders the text.
function sameText(left: string, right: string): boolean {
    const normalize = (text: string) => text.replace(/\r\n?/g, '\n').trimEnd()
    return normalize(left) === normalize(right)
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

function noticeOf(refusal: PullRequestCommentRefusal): CommentNotice {
    return {
        code: refusal.code,
        message: refusal.message,
        tone: refusal.code === 'write_unconfirmed' ? 'notice' : 'error',
        settingsLink: offersSettingsLink(refusal.code),
    }
}

// The conversation lists a pending comment once the thread of its key holds a comment with its identifier. Only a write
// without a thread key is matched against the comments of every thread, because the comment identifiers of Azure DevOps
// start again in every thread.
function listed(entry: PendingComment, threads: readonly PullRequestViewThread[]): boolean {
    if (!entry.commentId) return true
    const holds = (thread: PullRequestViewThread) => thread.comments.some((comment) => comment.commentId === entry.commentId)
    if (!entry.threadKey) return threads.some(holds)
    const own = threads.find((thread) => thread.threadId === entry.threadKey)
    return !!own && holds(own)
}

// The conversation shows a pending edit once the comment holds the sent text, and a pending deletion once no thread of
// its keys holds the comment. An edit of a comment that the conversation no longer lists ends as well, because no
// comment remains to show the text in. Comment identifiers repeat across the threads of Azure DevOps, so only the
// threads of the keys are searched.
function changeShown(change: PendingChange, threads: readonly PullRequestViewThread[]): boolean {
    const comment = threads
        .filter((thread) => !!thread.threadId && change.threadKeys.includes(thread.threadId))
        .flatMap((thread) => thread.comments)
        .find((candidate) => candidate.commentId === change.commentId)
    if (change.action === 'delete') return !comment
    return !comment || sameText(comment.body, change.text ?? '')
}

// The thread as the tabs show it while edits and deletions wait: an edited comment holds the sent text, a deleted
// comment is left out, and a thread without a remaining comment is left out as well.
function withChanges(thread: PullRequestViewThread, changes: readonly PendingChange[]): PullRequestViewThread[] {
    const own = changes.filter((change) => !!thread.threadId && change.threadKeys.includes(thread.threadId))
    if (own.length === 0) return [thread]
    const comments = thread.comments.flatMap((comment) => {
        const change = own.find((candidate) => candidate.commentId === comment.commentId)
        if (!change) return [comment]
        return change.action === 'delete' ? [] : [{ ...comment, body: change.text ?? comment.body }]
    })
    return comments.length > 0 ? [{ ...thread, comments }] : []
}

/**
 * The comments of the user on a pull request in a client: whether the user can comment and with which token, the one
 * open composer with its draft, the one running write, the notices of the writes and the comments that the provider
 * confirmed but does not list yet. Another pull request or client closes the composer and drops its draft.
 */
export function usePullRequestComments(options: CommentOptions) {
    const access = shallowRef<PullRequestCommentAccess | null>(null)
    const accessLoading = ref(false)
    const accessError = ref('')
    const composer = ref<ComposerTarget | null>(null)
    const draft = ref('')
    const writing = ref<RunningWrite | null>(null)
    const composerNotice = ref<CommentNotice | null>(null)
    const threadNotices = ref<Record<string, CommentNotice>>({})
    const pending = ref<PendingComment[]>([])
    const pendingChanges = ref<PendingChange[]>([])
    const written = ref<WrittenThread | null>(null)
    /** True while the provider limits the requests of the user's account; Post stays disabled until the wait has passed. */
    const throttled = ref(false)
    /** True while the user is asked whether to discard the draft. */
    const discardQuestion = ref(false)
    /** True while the Changes tab shows the line composer outside its line, above the diff of its file or the file list. */
    const outsideLine = ref(false)
    /** The comment that the user is asked to confirm the deletion of, or null. */
    const deleteQuestion = ref<CommentRef | null>(null)

    let accessSequence = 0
    let loadedKey = ''
    let pendingSequence = 0
    let writtenSequence = 0
    let throttleTimer: ReturnType<typeof setTimeout> | null = null
    let followUpTimers: ReturnType<typeof setTimeout>[] = []
    let afterDiscard: (() => void) | null = null
    let mounted = true

    const canComment = computed(() => access.value?.canComment === true)
    /**
     * The message of the capability while the license of the installation does not cover comments, or null. The tabs then
     * show Add comment, Reply, the status of a thread, Edit, Delete and the comment on a line disabled, and each carries
     * this message as its title.
     */
    const unlicensedMessage = computed(() =>
        access.value?.code === UNLICENSED_CODE ? access.value.message?.trim() || UNLICENSED_FALLBACK : null)
    const provider = computed<ScmProvider>(() => options.target()?.identity.provider ?? access.value?.provider ?? 'forgejo')
    const ownLogin = computed(() => access.value?.token?.accountLogin || null)
    /** The characters that the quote of a comment on lines adds to the text that ProPR posts. */
    const quoteLength = computed(() => {
        const quote = composer.value?.line?.quote ?? null
        return quote ? lineCommentBody('', quote).length : 0
    })
    const textTooLong = computed(() => draft.value.length + quoteLength.value > COMMENT_TEXT_LIMIT)
    const canPost = computed(() =>
        canComment.value && !!composer.value && composer.value.line?.placed !== false && !writing.value && !throttled.value
        && draft.value.trim().length > 0 && !textTooLong.value)
    /** Whether the review is active and whether the composer adds its text to it now; null without a review. */
    const review = computed(() => (options.review ? { active: options.review.active(), saving: writing.value?.draft === true } : null))
    /** Whether the composer of a general comment is open, as opposed to a reply box or a line composer. */
    const generalComposerOpen = computed(() => !!composer.value && composer.value.threadId === null && !composer.value.line)
    /** The comment whose text the open composer edits, or null. */
    const editingComment = computed<CommentRef | null>(() => {
        const box = composer.value
        return box?.edit && box.threadId ? { threadId: box.threadId, commentId: box.edit.commentId } : null
    })
    /** The conversation with the edits and deletions that the provider confirmed and the conversation does not show yet. */
    const shownConversation = computed<PullRequestViewConversation | null>(() => {
        const conversation = options.conversation()
        const changes = pendingChanges.value
        if (!conversation || changes.length === 0) return conversation
        return { ...conversation, threads: conversation.threads.flatMap((thread) => withChanges(thread, changes)) }
    })

    async function loadAccess(): Promise<void> {
        const target = options.target()
        if (!target) return
        const request = ++accessSequence
        accessLoading.value = true
        accessError.value = ''
        try {
            const result = await getPullRequestCommentAccess(target.clientId, target.identity)
            if (request !== accessSequence) return
            access.value = result
            loadedKey = keyOf(target)
            if (!result) accessError.value = 'ProPR does not know this pull request in this client.'
        } catch (err) {
            if (request === accessSequence) {
                access.value = null
                accessError.value = messageOf(err, 'ProPR could not check whether you can comment.')
            }
        } finally {
            if (request === accessSequence) accessLoading.value = false
        }
    }

    function switchTo(target: ComposerTarget | null): void {
        composer.value = target
        draft.value = target?.edit?.text ?? ''
        composerNotice.value = null
        outsideLine.value = false
    }

    // A draft holds changes when it holds text, and for an edit when its text differs from the text of the comment.
    function holdsChanges(): boolean {
        const box = composer.value
        if (!box || !draft.value.trim()) return false
        return !box.edit || draft.value !== box.edit.text
    }

    function ask(action: () => void): void {
        afterDiscard = action
        discardQuestion.value = true
    }

    /**
     * Opens the composer of a general comment (`threadId` null), of a reply, of a new thread on lines or of an edit of a
     * comment of the user, which starts with the text of the comment. A draft of another composer is discarded only after
     * a question. A line composer whose line new commits removed, or which the Changes tab shows outside its line, moves
     * with its draft to the chosen lines, also to a line with the same number, because the user places the comment again.
     */
    function open(target: ComposerTarget): void {
        if (writing.value || !canComment.value || (target.edit && !target.threadId)) return
        const current = composer.value
        if (current?.line && (!current.line.placed || outsideLine.value) && target.line) {
            composer.value = target
            composerNotice.value = null
            outsideLine.value = false
            return
        }
        if (current && sameTarget(current, target)) return
        if (holdsChanges()) {
            ask(() => switchTo(target))
            return
        }
        switchTo(target)
    }

    /** Closes the composer. A draft is discarded only after a question. */
    function cancel(): void {
        if (writing.value || !composer.value) return
        if (holdsChanges()) {
            ask(() => switchTo(null))
            return
        }
        switchTo(null)
    }

    /** Records whether the Changes tab shows the line composer outside its line. */
    function setOutsideLine(outside: boolean): void {
        outsideLine.value = outside && !!composer.value?.line
    }

    /** Replaces the text of the open composer; the text stays unchanged while its write runs. */
    function setDraft(text: string): void {
        if (writing.value && writing.value.action !== 'status' && writing.value.action !== 'delete') return
        draft.value = text
    }

    function confirmDiscard(): void {
        const action = afterDiscard
        afterDiscard = null
        discardQuestion.value = false
        action?.()
    }

    function keepDraft(): void {
        afterDiscard = null
        discardQuestion.value = false
    }

    function throttle(seconds: number): void {
        if (throttleTimer) clearTimeout(throttleTimer)
        throttled.value = true
        throttleTimer = setTimeout(() => {
            throttleTimer = null
            throttled.value = false
            if (composerNotice.value?.code === 'throttled') composerNotice.value = null
            threadNotices.value = Object.fromEntries(Object.entries(threadNotices.value).filter(([, notice]) => notice.code !== 'throttled'))
        }, seconds * 1000)
    }

    function prunePending(): void {
        const threads = options.conversation()?.threads
        if (!threads) return
        const remaining = pending.value.filter((entry) => !listed(entry, threads))
        if (remaining.length !== pending.value.length) pending.value = remaining
        const changes = pendingChanges.value.filter((change) => !changeShown(change, threads))
        if (changes.length !== pendingChanges.value.length) pendingChanges.value = changes
    }

    function stopFollowUps(): void {
        followUpTimers.forEach((timer) => clearTimeout(timer))
        followUpTimers = []
    }

    // Reads the conversation again at the times of the follow-up reads while an entry waits for it. A later write starts
    // the reads again.
    function scheduleFollowUps(): void {
        stopFollowUps()
        if (pending.value.length === 0 && pendingChanges.value.length === 0) return
        const key = keyOf(options.target())
        const last = FOLLOW_UP_READS_MS.length - 1
        followUpTimers = FOLLOW_UP_READS_MS.map((delay, index) => setTimeout(() => void followUp(key, index === last), delay))
    }

    async function followUp(key: string, last: boolean): Promise<void> {
        if (!mounted || keyOf(options.target()) !== key) return
        if (pending.value.length > 0 || pendingChanges.value.length > 0) {
            await options.onWritten()
            prunePending()
        }
        if (last && mounted && keyOf(options.target()) === key) pendingChanges.value = []
    }

    // Keeps a pending edit or deletion of a comment as the only change of that comment.
    function addChange(change: Omit<PendingChange, 'id'>): void {
        const others = pendingChanges.value.filter((entry) =>
            entry.commentId !== change.commentId || !entry.threadKeys.some((threadKey) => change.threadKeys.includes(threadKey)))
        pendingChanges.value = [...others, { ...change, id: ++pendingSequence }]
    }

    /**
     * After a deletion, Forgejo lists the other comments of a thread on a line under a new key, and no thread remains when
     * the deleted comment was the last one. An open composer of the thread, its notice and the entries that wait in it
     * follow the new key. A composer of a thread that no longer exists closes without a question, because nothing remains
     * that it could answer or edit.
     */
    function moveThread(from: string, to: string | null): void {
        const box = composer.value
        if (box?.threadId === from) {
            if (to) composer.value = { ...box, threadId: to }
            else switchTo(null)
        }
        const { [from]: notice, ...notices } = threadNotices.value
        if (notice) threadNotices.value = to ? { ...notices, [to]: notice } : notices
        if (!to) return
        pending.value = pending.value.map((entry) => ({
            ...entry,
            inThread: entry.inThread === from ? to : entry.inThread,
            threadKey: entry.threadKey === from ? to : entry.threadKey,
        }))
        pendingChanges.value = pendingChanges.value.map((change) =>
            change.threadKeys.includes(from) && !change.threadKeys.includes(to) ? { ...change, threadKeys: [...change.threadKeys, to] } : change)
    }

    function markWritten(threadKey: string | null): void {
        if (threadKey) written.value = { threadKey, sequence: ++writtenSequence }
    }

    // Applies the answer of a refused write: the access is read again where the refusal changes it, a throttled account
    // waits, and an unconfirmed write reads the conversation again, so the user can check whether it arrived. A caller
    // asks for a new read where the conversation on screen lists a comment that no longer exists.
    async function refused(refusal: PullRequestCommentRefusal, readAgain = false): Promise<void> {
        if (ACCESS_CODES.has(refusal.code)) void loadAccess()
        if (refusal.code === 'throttled') throttle(refusal.retryAfterSeconds ?? 60)
        if (refusal.code === 'write_unconfirmed' || readAgain) await options.onWritten()
    }

    /**
     * Updates the line composer after new commits: with the line still in the new diff and holding the same text, the
     * composer keeps its line and takes the new revision. Otherwise it waits until the user chooses a line.
     */
    function placeLine(revisionKey: string, found: boolean): void {
        const box = composer.value
        if (!box?.line || box.line.revisionKey === revisionKey) return
        composer.value = { ...box, line: { ...box.line, revisionKey, placed: found } }
        composerNotice.value = found ? null : { code: 'line_removed', message: LINE_REMOVED_MESSAGE, tone: 'notice', settingsLink: false }
    }

    /**
     * Posts the text of the open composer as a general comment, as a reply to its thread or as a new thread on lines, or
     * saves it as the new text of the edited comment.
     */
    async function submit(): Promise<void> {
        const target = options.target()
        const box = composer.value
        if (!target || !box || !canPost.value) return
        const key = keyOf(target)
        const text = draft.value
        const line = box.line ?? null
        const edit = box.edit ?? null
        const thread = box.threadId ? options.conversation()?.threads.find((candidate) => candidate.threadId === box.threadId) : undefined
        writing.value = edit
            ? { action: 'edit', threadId: box.threadId, commentId: edit.commentId }
            : { action: line ? 'line' : box.threadId ? 'reply' : 'post', threadId: box.threadId }
        composerNotice.value = null
        let result: PullRequestCommentResult
        try {
            if (edit && box.threadId) result = await editOwnPullRequestComment(target.clientId, target.identity, box.threadId, edit.commentId, text)
            else if (box.threadId) result = await replyToPullRequestThread(target.clientId, target.identity, box.threadId, text)
            else if (line) result = await postPullRequestComment(target.clientId, target.identity, text, anchorOf(line))
            else result = await postPullRequestComment(target.clientId, target.identity, text)
        } catch (err) {
            if (mounted && keyOf(options.target()) === key) {
                composerNotice.value = { code: null, message: messageOf(err, 'ProPR could not send the comment.'), tone: 'error', settingsLink: false }
                writing.value = null
            }
            return
        }
        if (!mounted || keyOf(options.target()) !== key) return
        writing.value = null
        if (!result.written) {
            composerNotice.value = result.code === 'revision_changed' && line
                ? { ...noticeOf(result), message: REVISION_CHANGED_MESSAGE, tone: 'notice' }
                : noticeOf(result)
            await refused(result)
            return
        }
        if (edit && box.threadId) {
            const threadKey = result.threadKey ?? box.threadId
            addChange({ action: 'edit', threadKeys: [threadKey], commentId: edit.commentId, text, provider: target.identity.provider })
            switchTo(null)
            markWritten(threadKey)
            await options.onWritten()
            prunePending()
            scheduleFollowUps()
            return
        }
        const opensThread = !box.threadId || (thread ? replyOpensThread(target.identity.provider, thread) : false)
        pending.value = [
            ...pending.value,
            {
                id: ++pendingSequence,
                // ProPR posts a comment on selected code with the selection quoted below the text, so the entry shows
                // the same body.
                text: line ? lineCommentBody(text, line.quote) : text,
                commentId: result.commentId,
                threadKey: result.threadKey,
                inThread: opensThread ? null : box.threadId,
                provider: target.identity.provider,
                anchor: line ? { path: line.path, side: line.side, line: line.line } : null,
            },
        ]
        switchTo(null)
        markWritten(result.threadKey ?? box.threadId)
        await options.onWritten()
        prunePending()
        scheduleFollowUps()
    }

    /**
     * Stores the text of the open composer as a draft of the review. ProPR checks the thread or the lines as for a comment
     * that it posts, and a refusal stands in the composer.
     */
    async function addToReview(): Promise<void> {
        const target = options.target()
        const box = composer.value
        if (!target || !options.review || !box || box.edit || !canPost.value) return
        const key = keyOf(target)
        const line = box.line ?? null
        writing.value = { action: line ? 'line' : box.threadId ? 'reply' : 'post', threadId: box.threadId, draft: true }
        composerNotice.value = null
        try {
            const result = await addPullRequestReviewDraft(target.clientId, target.identity, {
                text: draft.value,
                ...(line ? { anchor: anchorOf(line) } : {}),
                ...(box.threadId ? { threadKey: box.threadId } : {}),
            })
            if (!mounted || keyOf(options.target()) !== key) return
            writing.value = null
            if ('written' in result) {
                composerNotice.value = result.code === 'revision_changed'
                    ? { ...noticeOf(result), message: REVISION_CHANGED_MESSAGE, tone: 'notice' }
                    : noticeOf(result)
                await refused(result)
                return
            }
            switchTo(null)
            options.review.added(result)
        } catch (err) {
            if (!mounted || keyOf(options.target()) !== key) return
            writing.value = null
            composerNotice.value = { code: null, message: messageOf(err, 'ProPR could not add the comment to your review.'), tone: 'error', settingsLink: false }
        }
    }

    /** Shows the drafts that the provider confirmed until the conversation lists them, and reads the conversation again. */
    async function addPosted(posted: readonly PostedDraft[]): Promise<void> {
        const target = options.target()
        if (!target) return
        const provider = target.identity.provider
        pending.value = [
            ...pending.value,
            ...posted.filter(({ draft: entry }) => entry.kind !== 'status').map(({ draft: entry, written: result }) => {
                const thread = entry.threadKey ? options.conversation()?.threads.find((candidate) => candidate.threadId === entry.threadKey) : undefined
                const anchor = entry.anchor
                return {
                    id: ++pendingSequence,
                    text: lineCommentBody(entry.text ?? '', anchor?.quote ?? null),
                    commentId: result.commentId,
                    threadKey: result.threadKey,
                    inThread: entry.threadKey && !(thread && replyOpensThread(provider, thread)) ? entry.threadKey : null,
                    provider,
                    anchor: anchor?.path && anchor.line ? { path: anchor.path, side: anchor.side === 'old' ? 'old' as const : 'new' as const, line: anchor.line } : null,
                }
            }),
        ]
        const only = posted.length === 1 ? posted[0]! : null
        if (only) markWritten(only.written.threadKey ?? only.draft.threadKey)
        await options.onWritten()
        prunePending()
        scheduleFollowUps()
    }

    /** Sets the status of a thread. */
    async function setStatus(threadId: string, status: PullRequestThreadStatusName): Promise<void> {
        const target = options.target()
        if (!target || writing.value || throttled.value || !canComment.value) return
        const key = keyOf(target)
        writing.value = { action: 'status', threadId }
        threadNotices.value = Object.fromEntries(Object.entries(threadNotices.value).filter(([id]) => id !== threadId))
        let result: PullRequestCommentResult
        try {
            result = await setPullRequestThreadStatus(target.clientId, target.identity, threadId, status)
        } catch (err) {
            if (mounted && keyOf(options.target()) === key) {
                threadNotices.value = {
                    ...threadNotices.value,
                    [threadId]: { code: null, message: messageOf(err, 'ProPR could not change the status of the thread.'), tone: 'error', settingsLink: false },
                }
                writing.value = null
            }
            return
        }
        if (!mounted || keyOf(options.target()) !== key) return
        writing.value = null
        if (!result.written) {
            threadNotices.value = { ...threadNotices.value, [threadId]: noticeOf(result) }
            await refused(result)
            return
        }
        await options.onWritten()
    }

    /** Asks the user to confirm the deletion of a comment of the user. */
    function askDelete(threadId: string, commentId: string): void {
        if (writing.value || throttled.value || !canComment.value) return
        deleteQuestion.value = { threadId, commentId }
    }

    /** Closes the question about a deletion and keeps the comment. */
    function keepComment(): void {
        deleteQuestion.value = null
    }

    /** Closes the question about a deletion and deletes the comment. */
    async function confirmDelete(): Promise<void> {
        const question = deleteQuestion.value
        deleteQuestion.value = null
        if (question) await deleteComment(question.threadId, question.commentId)
    }

    /**
     * Deletes a comment of the user. A refusal stands in the action row of the thread. After the deletion, the tabs leave
     * the comment out until the conversation no longer lists it.
     */
    async function deleteComment(threadId: string, commentId: string): Promise<void> {
        const target = options.target()
        if (!target || writing.value || throttled.value || !canComment.value) return
        const key = keyOf(target)
        writing.value = { action: 'delete', threadId, commentId }
        threadNotices.value = Object.fromEntries(Object.entries(threadNotices.value).filter(([id]) => id !== threadId))
        let result: PullRequestCommentResult
        try {
            result = await deleteOwnPullRequestComment(target.clientId, target.identity, threadId, commentId)
        } catch (err) {
            if (mounted && keyOf(options.target()) === key) {
                threadNotices.value = {
                    ...threadNotices.value,
                    [threadId]: { code: null, message: messageOf(err, 'ProPR could not delete the comment.'), tone: 'error', settingsLink: false },
                }
                writing.value = null
            }
            return
        }
        if (!mounted || keyOf(options.target()) !== key) return
        writing.value = null
        if (!result.written) {
            threadNotices.value = { ...threadNotices.value, [threadId]: noticeOf(result) }
            await refused(result, result.code === 'comment_not_found' || result.code === 'thread_not_found')
            return
        }
        const threadKeys = result.threadKey && result.threadKey !== threadId ? [threadId, result.threadKey] : [threadId]
        addChange({ action: 'delete', threadKeys, commentId, text: null, provider: target.identity.provider })
        if (result.threadKey !== threadId) moveThread(threadId, result.threadKey)
        await options.onWritten()
        prunePending()
        scheduleFollowUps()
    }

    /** The edit or the deletion of a comment that waits for the conversation, or null. */
    function pendingChangeOf(threadId: string | null | undefined, commentId: string | null | undefined): PendingChange | null {
        if (!threadId || !commentId) return null
        return pendingChanges.value.find((change) => change.commentId === commentId && change.threadKeys.includes(threadId)) ?? null
    }

    function reset(): void {
        accessSequence += 1
        access.value = null
        accessLoading.value = false
        accessError.value = ''
        loadedKey = ''
        composer.value = null
        draft.value = ''
        writing.value = null
        composerNotice.value = null
        threadNotices.value = {}
        pending.value = []
        pendingChanges.value = []
        written.value = null
        throttled.value = false
        if (throttleTimer) clearTimeout(throttleTimer)
        throttleTimer = null
        stopFollowUps()
        afterDiscard = null
        discardQuestion.value = false
        deleteQuestion.value = null
        outsideLine.value = false
    }

    // Another pull request or client drops the composer and its draft without a question, because the draft belongs to
    // the previous pull request.
    watch(() => keyOf(options.target()), (key) => {
        if (key !== loadedKey) reset()
    })

    watch(() => [keyOf(options.target()), options.enabled()] as const, ([key, enabled]) => {
        if (key && enabled && key !== loadedKey && !accessLoading.value) void loadAccess()
    }, { immediate: true })

    watch(() => options.conversation(), prunePending)

    onBeforeUnmount(() => {
        mounted = false
        if (throttleTimer) clearTimeout(throttleTimer)
        stopFollowUps()
    })

    return {
        access,
        accessLoading,
        accessError,
        canComment,
        unlicensedMessage,
        provider,
        ownLogin,
        composer,
        draft,
        quoteLength,
        textTooLong,
        canPost,
        review,
        generalComposerOpen,
        editingComment,
        shownConversation,
        writing,
        composerNotice,
        threadNotices,
        pending,
        pendingChanges,
        written,
        throttled,
        discardQuestion,
        deleteQuestion,
        outsideLine,
        loadAccess,
        open,
        cancel,
        setDraft,
        confirmDiscard,
        keepDraft,
        submit,
        addToReview,
        addPosted,
        refused,
        setStatus,
        askDelete,
        keepComment,
        confirmDelete,
        deleteComment,
        pendingChangeOf,
        placeLine,
        setOutsideLine,
    }
}

export type UsePullRequestComments = ReturnType<typeof usePullRequestComments>
