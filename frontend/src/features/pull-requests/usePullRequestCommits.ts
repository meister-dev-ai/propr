// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { computed, ref, type ComputedRef, type Ref } from 'vue'
import { LIVE_FAILURE_REASONS } from '@/features/pull-requests/pullRequestLiveFailures'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import type { BrowserFile, RetainedThread, UseRetainedPrData, ViewerFileDiff } from '@/features/reviews/composables/useRetainedPrData'
import {
    getPullRequestViewCommits,
    getPullRequestViewFileDiff,
    getPullRequestViewFiles,
    type PullRequestViewCommit,
    type PullRequestViewLiveFailure,
    type PullRequestViewRevision,
} from '@/services/pullRequestViewService'

const UNKNOWN_PULL_REQUEST = 'ProPR does not know this pull request in this client.'

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

/** The reason of a failed live read in one sentence or two: the general reason and what failed, when the answer names it. */
export function liveFailureText(failure: PullRequestViewLiveFailure | null, message: string | null): string {
    return [failure ? LIVE_FAILURE_REASONS[failure] : null, message].filter(Boolean).join(' ')
}

export interface PullRequestCommitsOptions {
    clientId: string
    identity: PullRequestViewIdentity
}

/** The commits of a pull request in one client, in the order of the provider. */
export interface UsePullRequestCommits {
    /** True while the first read runs, or a read after a failed one. */
    loading: Ref<boolean>
    /** True while a read after a successful one runs; the shown commits stay until it has finished. */
    reading: Ref<boolean>
    /** The message of a failed request, or null. */
    error: Ref<string | null>
    /** True once a read has finished, successfully or with a failure of the provider. */
    loaded: Ref<boolean>
    commits: Ref<PullRequestViewCommit[]>
    /** Why ProPR could not read the commits from the provider, or null. The retained data holds no commits. */
    liveFailure: Ref<PullRequestViewLiveFailure | null>
    liveFailureMessage: Ref<string | null>
    /** The revision of the pull request at which ProPR read the commits, or null without a live read. */
    revision: Ref<PullRequestViewRevision | null>
    /** Whether the pull request has more commits than the list holds. */
    truncated: Ref<boolean>
    /** The number of commits that the list holds at most. */
    limit: Ref<number>
    /** The commit with the given full hash, or null when the list does not hold it. */
    find: (sha: string) => PullRequestViewCommit | null
    load: () => Promise<void>
}

/**
 * Reads the commits of a pull request in one client. A later read keeps the shown commits until its answer arrives,
 * so the count on the tab and the list do not flicker when the pull request receives new commits. When the provider
 * fails, the list is empty and the reason stays available for a notice, because ProPR retains no commits.
 */
export function usePullRequestCommits(options: PullRequestCommitsOptions): UsePullRequestCommits {
    const loading = ref(false)
    const reading = ref(false)
    const error = ref<string | null>(null)
    const loaded = ref(false)
    const commits = ref<PullRequestViewCommit[]>([])
    const liveFailure = ref<PullRequestViewLiveFailure | null>(null)
    const liveFailureMessage = ref<string | null>(null)
    const revision = ref<PullRequestViewRevision | null>(null)
    const truncated = ref(false)
    const limit = ref(250)
    let sequence = 0

    async function load(): Promise<void> {
        const request = ++sequence
        const first = !loaded.value || !!error.value
        if (first) loading.value = true
        else reading.value = true
        try {
            const result = await getPullRequestViewCommits(options.clientId, options.identity)
            if (request !== sequence) return
            if (!result) {
                error.value = UNKNOWN_PULL_REQUEST
                return
            }
            error.value = null
            loaded.value = true
            commits.value = result.commits
            liveFailure.value = result.liveFailure
            liveFailureMessage.value = result.liveFailureMessage
            revision.value = result.revision
            truncated.value = result.truncated
            limit.value = result.limit
        } catch (err) {
            if (request !== sequence) return
            error.value = messageOf(err, 'The commits of the pull request could not be loaded.')
        } finally {
            if (request === sequence) {
                loading.value = false
                reading.value = false
            }
        }
    }

    function find(sha: string): PullRequestViewCommit | null {
        const wanted = sha.toLowerCase()
        return commits.value.find((commit) => commit.sha.toLowerCase() === wanted) ?? null
    }

    return { loading, reading, error, loaded, commits, liveFailure, liveFailureMessage, revision, truncated, limit, find, load }
}

export interface PullRequestCommitChangesOptions {
    clientId: string
    identity: PullRequestViewIdentity
    /** The full hash of the commit. */
    commit: string
    /** Called when a diff request finds that the pull request has new commits since the file list was read. */
    onRevisionChanged?: () => void
}

/** The files that one commit changes against its first parent, in the form that RetainedBrowserTab reads. */
export interface UsePullRequestCommitChanges extends UseRetainedPrData {
    /** The revision of the pull request at which ProPR read the files, or null before the first read. */
    revision: Ref<PullRequestViewRevision | null>
    /** The first parent of the commit, with which the diffs compare it; null before the first read. */
    parent: Ref<string | null>
    /** True when a diff request found that the pull request has new commits since the file list was read. */
    revisionChanged: Ref<boolean>
}

export const COMMIT_REVISION_CHANGED = 'The pull request has new commits. Read the commits again to see the diff of this file.'

/**
 * Reads the files that one commit of a pull request changes against its first parent, and their diffs, live or from the
 * temporary copy. The file threads of the pull request are anchored to the diff of the pull request and not to the diff
 * of a commit, so the commit shows no threads. When ProPR cannot read the files, the reason is the error of the browser,
 * which offers to read them again; the retained data holds no commits to fall back to.
 */
export function usePullRequestCommitChanges(options: PullRequestCommitChangesOptions): UsePullRequestCommitChanges {
    const loading = ref(false)
    const error = ref<string | null>(null)
    const files = ref<BrowserFile[]>([])
    const revision = ref<PullRequestViewRevision | null>(null)
    const parent = ref<string | null>(null)
    const revisionChanged = ref(false)
    const threads = ref<RetainedThread[]>([])
    const prLevelThreads: ComputedRef<RetainedThread[]> = computed(() => [])
    const empty = computed(() => files.value.length === 0)
    let sequence = 0

    async function load(): Promise<void> {
        const request = ++sequence
        loading.value = true
        error.value = null
        try {
            const result = await getPullRequestViewFiles(options.clientId, options.identity, null, options.commit)
            if (request !== sequence) return
            if (!result) {
                error.value = UNKNOWN_PULL_REQUEST
                return
            }
            if (result.liveFailure) {
                const reason = liveFailureText(result.liveFailure, result.liveFailureMessage)
                error.value = `ProPR could not read the changes of this commit from the provider.${reason ? ` ${reason}` : ''}`
                files.value = []
                return
            }
            revision.value = result.revision
            parent.value = result.commitParent
            revisionChanged.value = false
            files.value = result.files.map((file) => ({
                filePath: file.filePath,
                revisionKey: file.revisionKey,
                changeType: file.changeType,
                originalPath: file.originalPath,
                additions: file.additions,
                deletions: file.deletions,
                compareTo: result.commitParent,
            }))
        } catch (err) {
            if (request !== sequence) return
            error.value = messageOf(err, 'The changes of the commit could not be loaded.')
        } finally {
            if (request === sequence) loading.value = false
        }
    }

    async function loadFileDiff(filePath: string, revisionKey?: string | null): Promise<ViewerFileDiff | null> {
        const key = revisionKey ?? revision.value?.key
        if (!key) return null
        const result = await getPullRequestViewFileDiff(options.clientId, options.identity, key, filePath, null, options.commit)
        if (!result) return null
        if (result.revisionChanged) {
            // Several diffs can find the new revision at once; the commit list is read again once.
            if (!revisionChanged.value) {
                revisionChanged.value = true
                options.onRevisionChanged?.()
            }
            throw new Error(COMMIT_REVISION_CHANGED)
        }
        const diff = result.diff
        return {
            filePath: diff.filePath,
            unifiedDiff: diff.unifiedDiff,
            changeType: diff.changeType,
            isBinary: diff.isBinary,
            originalPath: diff.originalPath,
            availability: diff.availability,
            availabilityMessage: diff.availabilityMessage ?? (diff.liveFailure ? LIVE_FAILURE_REASONS[diff.liveFailure] : null),
        }
    }

    return {
        loading,
        error,
        threads,
        files,
        empty,
        commentCountForFile: () => 0,
        threadCountForFile: () => 0,
        prLevelThreads,
        load,
        loadFileDiff,
        revision,
        parent,
        revisionChanged,
    }
}
