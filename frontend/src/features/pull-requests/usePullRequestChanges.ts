// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { computed, ref, type ComputedRef, type Ref } from 'vue'
import { LIVE_FAILURE_REASONS } from '@/features/pull-requests/pullRequestLiveFailures'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import { normalizeFilePath } from '@/features/reviews/components/reviewBrowserFindings'
import {
    useRetainedPrData,
    type BrowserFile,
    type RetainedPrIdentity,
    type RetainedThread,
    type UseRetainedPrData,
    type ViewerFileDiff,
} from '@/features/reviews/composables/useRetainedPrData'
import type { DisplayThread } from '@/features/reviews/threadDisplay'
import {
    getPullRequestViewFileDiff,
    getPullRequestViewFiles,
    getPullRequestViewRevisions,
    type PullRequestViewConversation,
    type PullRequestViewFiles,
    type PullRequestViewLiveFailure,
    type PullRequestViewRevision,
    type PullRequestViewRevisionEntry,
    type PullRequestViewThread,
} from '@/services/pullRequestViewService'

/**
 * The changes that the Changes tab shows: every change of the pull request, the changes since the last completed ProPR
 * review, the changes since the user last marked a file as reviewed, or the changes since a revision of the pull request.
 */
export type ChangesComparison =
    | { kind: 'all' }
    | { kind: 'lastReview' }
    | { kind: 'myReview' }
    | { kind: 'revision'; headSha: string }

export const ALL_CHANGES: ChangesComparison = { kind: 'all' }

export function sameComparison(left: ChangesComparison, right: ChangesComparison): boolean {
    if (left.kind !== right.kind) return false
    return left.kind !== 'revision' || right.kind !== 'revision' || left.headSha === right.headSha
}

/** Where the shown files come from: a live read, the temporary copy of a read, or the data that ProPR retained from its reviews. */
export type ChangesSource = 'live' | 'copy' | 'retained'

export interface PullRequestChangesOptions {
    clientId: string
    identity: PullRequestViewIdentity
    /** The coordinates of the retained data, which the tab shows when ProPR cannot read the changes live. */
    retainedIdentity: RetainedPrIdentity
    /** The conversation of the pull request. Its file threads appear at their lines. */
    conversation: () => PullRequestViewConversation | null
    /** The head commit of the latest state of the pull request, or null while none is known. */
    headSha: () => string | null
    /** The head commit of the newest reviewed mark of the user that is not at the current head, or null. */
    lastMarkedHeadSha?: () => string | null
}

/** The changed files of a pull request in one client, read live, in the form that RetainedBrowserTab reads. */
export interface UsePullRequestChanges extends UseRetainedPrData {
    /** Where the shown files come from; null before the first read has finished. */
    source: Ref<ChangesSource | null>
    /** Why ProPR could not read the changes live, when the files come from the retained data. */
    liveFailure: Ref<PullRequestViewLiveFailure | null>
    liveFailureMessage: Ref<string | null>
    /** The revision of the shown files; null for the retained data. */
    revision: Ref<PullRequestViewRevision | null>
    /** The head commit of the newest completed ProPR review of the pull request in the client, or null. */
    lastReviewedHeadSha: Ref<string | null>
    /** The selected comparison. A failed read returns it to the comparison of the shown files. */
    comparison: Ref<ChangesComparison>
    /** The comparison of the shown files. */
    shownComparison: Readonly<Ref<ChangesComparison>>
    /** True while a read after the first one runs: another comparison, the new commits, or a live read after the retained data. */
    reading: Ref<boolean>
    /** The message of the last failed read after the first one, or an empty string. */
    readError: Ref<string>
    /** True when the pull request has a newer head commit than the shown files. */
    newCommits: ComputedRef<boolean>
    /** The iterations or commits of the pull request, newest first; empty until they are read. */
    revisions: Ref<PullRequestViewRevisionEntry[]>
    /** Why the revisions could not be read, or an empty string. */
    revisionsError: Ref<string>
    setComparison: (value: ChangesComparison) => Promise<void>
    loadNewCommits: () => Promise<void>
    /** Takes the head commit of a ProPR review that completed while the live changes are shown. */
    refreshLastReview: () => Promise<void>
}

const REVISION_CHANGED = 'The pull request has new commits. Load them to see the diff of this file.'

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

function sameCommit(left: string | null | undefined, right: string | null | undefined): boolean {
    return !!left && !!right && left.toLowerCase() === right.toLowerCase()
}

/**
 * A thread of the conversation in the form of a retained thread. The display name and the edit time of each comment
 * stay, so the inline threads show the same authors as the Conversation tab.
 */
function toBrowserThread(thread: PullRequestViewThread): RetainedThread & DisplayThread {
    return {
        threadId: thread.threadId,
        kind: thread.kind,
        filePath: thread.filePath,
        line: thread.line,
        oldLine: thread.oldLine ?? null,
        startLine: thread.startLine ?? null,
        status: thread.status,
        updatedAt: thread.updatedAt ?? undefined,
        comments: thread.comments.map((comment) => ({
            commentId: comment.commentId,
            authorIdentity: comment.authorIdentity,
            authorDisplayName: comment.authorDisplayName,
            isAiAuthored: comment.isAiAuthored,
            isSystem: comment.isSystem,
            publishedAt: comment.publishedAt ?? undefined,
            editedAt: comment.editedAt,
            body: comment.body,
            originatingJobId: comment.originatingJobId,
        })),
    }
}

function toBrowserFiles(result: PullRequestViewFiles): BrowserFile[] {
    return result.files.map((file) => ({
        filePath: file.filePath,
        revisionKey: file.revisionKey,
        changeType: file.changeType,
        originalPath: file.originalPath,
        additions: file.additions,
        deletions: file.deletions,
        compareTo: result.compareTo,
    }))
}

/**
 * Reads the changed files and their diffs of a pull request in one client live, and takes the file threads from the
 * conversation, so RetainedBrowserTab shows them. When ProPR cannot read the file list live, the files and diffs come
 * from the data that ProPR retained from its reviews, and the reason stays available for a notice.
 *
 * The first read shows the loading state. A later read, for another comparison or for new commits, keeps the shown
 * files until the new list has arrived; when it fails, the shown files stay and the message is kept apart. A diff
 * request that ProPR answers with a new revision marks the new commits, which {@link UsePullRequestChanges.loadNewCommits}
 * reads. So does a state that reports another head commit than the shown files, unless the state reported that head
 * already when the read of the shown files started.
 */
export function usePullRequestChanges(options: PullRequestChangesOptions): UsePullRequestChanges {
    const loading = ref(false)
    const error = ref<string | null>(null)
    const files = ref<BrowserFile[]>([])
    const source = ref<ChangesSource | null>(null)
    const liveFailure = ref<PullRequestViewLiveFailure | null>(null)
    const liveFailureMessage = ref<string | null>(null)
    const revision = ref<PullRequestViewRevision | null>(null)
    const lastReviewedHeadSha = ref<string | null>(null)
    const comparison = ref<ChangesComparison>(ALL_CHANGES)
    const reading = ref(false)
    const readError = ref('')
    const revisionChanged = ref(false)
    const revisions = ref<PullRequestViewRevisionEntry[]>([])
    const revisionsError = ref('')
    // The head commit of the state when the read of the shown files started. The files are at least as new as that
    // head, so a state that still reports it has not caught up with the files and reports no new commits.
    const stateHeadBeforeRead = ref<string | null>(null)

    // The comparison and the commit of the shown files. A diff request compares with the same commit as its file list.
    const shownComparison = ref<ChangesComparison>(ALL_CHANGES)
    let compareTo: string | null = null
    let retained: UseRetainedPrData | null = null
    let sequence = 0

    const threads = computed<RetainedThread[]>(() => (options.conversation()?.threads ?? []).map(toBrowserThread))
    const prLevelThreads = computed(() => threads.value.filter((thread) => !thread.filePath))
    const empty = computed(() => files.value.length === 0)

    // Providers write a path with or without a leading slash, so the counts compare the paths in the form in which
    // RetainedBrowserTab places the threads at their files.
    function threadsForFile(filePath: string): RetainedThread[] {
        const path = normalizeFilePath(filePath)
        return threads.value.filter((thread) => normalizeFilePath(thread.filePath) === path)
    }

    const newCommits = computed(() => {
        const shown = revision.value
        if (source.value === 'retained' || !shown) return false
        if (revisionChanged.value) return true
        const head = options.headSha()
        return !!head && !!shown.headSha && !sameCommit(head, shown.headSha) && !sameCommit(head, stateHeadBeforeRead.value)
    })

    function show(result: PullRequestViewFiles, target: ChangesComparison, stateHead: string | null): void {
        source.value = result.source === 'copy' ? 'copy' : 'live'
        stateHeadBeforeRead.value = stateHead
        liveFailure.value = null
        liveFailureMessage.value = null
        revision.value = result.revision
        lastReviewedHeadSha.value = result.lastReviewedHeadSha
        revisionChanged.value = false
        compareTo = result.compareTo
        shownComparison.value = target
        comparison.value = target
        files.value = toBrowserFiles(result)
        if (result.revision) void readRevisions(result.revision.key)
    }

    // A repeated read that fails live again keeps the retained data that is already shown and reads it only once.
    async function showRetained(result: PullRequestViewFiles, request: number): Promise<void> {
        const shown = source.value === 'retained' && retained !== null && !retained.error.value
        retained ??= useRetainedPrData(options.retainedIdentity)
        if (!shown) await retained.load()
        if (request !== sequence) return
        source.value = 'retained'
        liveFailure.value = result.liveFailure
        liveFailureMessage.value = result.liveFailureMessage
        revision.value = null
        lastReviewedHeadSha.value = result.lastReviewedHeadSha
        revisionChanged.value = false
        compareTo = null
        shownComparison.value = ALL_CHANGES
        comparison.value = ALL_CHANGES
        files.value = retained.files.value
        error.value = retained.error.value
    }

    function commitOf(target: ChangesComparison): string | null {
        switch (target.kind) {
            case 'lastReview':
                return lastReviewedHeadSha.value
            case 'myReview':
                return options.lastMarkedHeadSha?.() ?? null
            case 'revision':
                return target.headSha
            default:
                return null
        }
    }

    // The revisions belong to the head commit of the shown files, so they are read again when the shown files have a
    // new revision. A failure leaves the list empty and keeps the reason for the selector.
    let revisionsKey: string | null = null
    async function readRevisions(key: string): Promise<void> {
        if (key === revisionsKey) return
        revisionsKey = key
        try {
            const result = await getPullRequestViewRevisions(options.clientId, options.identity)
            if (key !== revisionsKey) return
            if (!result) {
                revisions.value = []
                revisionsError.value = 'ProPR does not know this pull request in this client.'
                return
            }
            revisions.value = result.revisions
            revisionsError.value = result.liveFailure
                ? [LIVE_FAILURE_REASONS[result.liveFailure], result.liveFailureMessage].filter(Boolean).join(' ')
                : ''
            // A provider that failed may answer the next read of the same revision.
            if (result.liveFailure) revisionsKey = null
        } catch (err) {
            if (key !== revisionsKey) return
            revisions.value = []
            revisionsError.value = messageOf(err, 'The revisions of the pull request could not be loaded.')
            // A later read of the same revision tries again.
            revisionsKey = null
        }
    }

    // A failed read for another comparison returns the selector to the comparison of the shown files.
    function failLater(message: string): void {
        readError.value = message
        comparison.value = shownComparison.value
    }

    async function read(target: ChangesComparison, followNewerReview = true): Promise<void> {
        const request = ++sequence
        const first = source.value === null || !!error.value
        const commit = commitOf(target)
        const stateHead = options.headSha()
        if (first) loading.value = true
        else reading.value = true
        error.value = null
        readError.value = ''
        try {
            const result = await getPullRequestViewFiles(options.clientId, options.identity, commit)
            if (request !== sequence) return
            if (!result) {
                error.value = 'ProPR does not know this pull request in this client.'
                return
            }
            if (result.liveFailure) {
                // A comparison needs a live read, so its failure keeps the shown files.
                if (target.kind !== 'all') {
                    failLater([LIVE_FAILURE_REASONS[result.liveFailure], result.liveFailureMessage].filter(Boolean).join(' '))
                    return
                }
                await showRetained(result, request)
                return
            }
            show(result, target, stateHead)
            // A review that completed since the selection has a newer head commit, which the comparison then takes.
            if (target.kind === 'lastReview' && followNewerReview && result.lastReviewedHeadSha && !sameCommit(result.lastReviewedHeadSha, commit)) {
                await read(target, false)
            }
        } catch (err) {
            if (request !== sequence) return
            const message = messageOf(err, 'The changed files of the pull request could not be loaded.')
            if (first) error.value = message
            else failLater(message)
        } finally {
            if (request === sequence) {
                loading.value = false
                reading.value = false
            }
        }
    }

    async function load(): Promise<void> {
        await read(comparison.value)
    }

    async function setComparison(value: ChangesComparison): Promise<void> {
        if (value.kind !== 'all' && !commitOf(value)) return
        comparison.value = value
        await read(value)
    }

    async function loadNewCommits(): Promise<void> {
        await read(shownComparison.value)
    }

    // A completed review gives the comparison with the last ProPR review a newer head commit. The changes since the last
    // review are read again for it. With all changes shown, the files stay and only the head commit of the review is
    // taken, so the comparison becomes selectable and new commits still wait for the notice. When that read fails, the
    // next read of the file list takes the newer head commit.
    async function refreshLastReview(): Promise<void> {
        if (source.value === null || source.value === 'retained' || error.value) return
        if (shownComparison.value.kind === 'lastReview') {
            await read(shownComparison.value)
            return
        }
        const request = sequence
        try {
            const result = await getPullRequestViewFiles(options.clientId, options.identity, null)
            if (request === sequence && result && !result.liveFailure) lastReviewedHeadSha.value = result.lastReviewedHeadSha
        } catch {
            // The head commit of the earlier review stays in place for the selector.
        }
    }

    async function loadFileDiff(filePath: string, revisionKey?: string | null): Promise<ViewerFileDiff | null> {
        if (source.value === 'retained') return retained ? retained.loadFileDiff(filePath, revisionKey) : null
        const key = revisionKey ?? revision.value?.key
        if (!key) return null
        const result = await getPullRequestViewFileDiff(options.clientId, options.identity, key, filePath, compareTo)
        if (!result) return null
        if (result.revisionChanged) {
            revisionChanged.value = true
            throw new Error(REVISION_CHANGED)
        }
        const diff = result.diff
        const reason = diff.liveFailure ? LIVE_FAILURE_REASONS[diff.liveFailure] : null
        return {
            filePath: diff.filePath,
            unifiedDiff: diff.unifiedDiff,
            changeType: diff.changeType,
            isBinary: diff.isBinary,
            originalPath: diff.originalPath,
            availability: diff.availability,
            availabilityMessage: diff.availabilityMessage ?? reason,
        }
    }

    return {
        loading,
        error,
        threads,
        files,
        empty,
        commentCountForFile: (filePath) => threadsForFile(filePath).reduce((total, thread) => total + (thread.comments?.length ?? 0), 0),
        threadCountForFile: (filePath) => threadsForFile(filePath).length,
        prLevelThreads,
        load,
        loadFileDiff,
        source,
        liveFailure,
        liveFailureMessage,
        revision,
        lastReviewedHeadSha,
        comparison,
        shownComparison,
        reading,
        readError,
        newCommits,
        revisions,
        revisionsError,
        setComparison,
        loadNewCommits,
        refreshLastReview,
    }
}
