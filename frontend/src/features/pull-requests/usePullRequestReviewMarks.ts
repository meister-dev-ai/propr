// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { ref, shallowRef, type Ref } from 'vue'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import type { BrowserReviewMarks } from '@/features/reviews/browserReviewMarks'
import { LIVE_FAILURE_REASONS } from '@/features/pull-requests/pullRequestLiveFailures'
import {
    getPullRequestReviewMarks,
    setPullRequestReviewMarks,
    type PullRequestReviewMarkStatus,
} from '@/services/pullRequestViewService'

/** The time in which marks collect before ProPR stores them in one request. */
export const REVIEW_MARK_SAVE_DELAY_MS = 300

/** The most files that one request stores. A larger change is stored in several requests, one after the other. */
export const REVIEW_MARKS_PER_REQUEST = 3000

export interface PullRequestReviewMarksOptions {
    clientId: string
    identity: PullRequestViewIdentity
    /**
     * The head commit of the file list that the user sees, or null while the view shows no live files. A mark carries this
     * commit, so ProPR compares the file from the state in which the user reviewed it.
     */
    shownHead: () => string | null
}

/** The reviewed marks of the calling user on a pull request in one client. */
export interface UsePullRequestReviewMarks extends BrowserReviewMarks {
    loading: Ref<boolean>
    /** True after the first successful read. Until then the user cannot mark files. */
    loaded: Ref<boolean>
    /** The message of a failed read, or an empty string. */
    error: Ref<string>
    /** The message of a failed save, or an empty string. */
    saveError: Ref<string>
    /** The head commit of the newest mark that is not at the current head, for "Since my last review". */
    lastMarkedHeadSha: Ref<string | null>
    /**
     * Why ProPR could not compare marks at earlier head commits with the current changes, or an empty string. Those marks
     * count as outdated.
     */
    compareError: Ref<string>
    load: () => Promise<void>
    /** Stores the marks that wait for their request now, and resolves when every waiting mark is stored or failed. */
    flush: () => Promise<void>
    /** Stores the marks of the failed requests again. */
    retrySave: () => void
}

interface Mark {
    headSha: string
    status: PullRequestReviewMarkStatus
}

interface Change {
    reviewed: boolean
    headSha: string
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

/**
 * Reads the reviewed marks of the user and stores the changes. A change applies on the screen at once. Changes collect
 * for {@link REVIEW_MARK_SAVE_DELAY_MS} and are stored together; one request runs at a time, and changes made meanwhile
 * wait for the next one. When a request fails, its files return to the stored state and the message stays available
 * for a retry.
 */
export function usePullRequestReviewMarks(options: PullRequestReviewMarksOptions): UsePullRequestReviewMarks {
    const loading = ref(false)
    const loaded = ref(false)
    const error = ref('')
    const saveError = ref('')
    const lastMarkedHeadSha = ref<string | null>(null)
    const compareError = ref('')
    // The marks on the screen, and the marks as ProPR stored them.
    const marks = shallowRef(new Map<string, Mark>())
    let stored = new Map<string, Mark>()
    const pending = new Map<string, Change>()
    let failed: [string, Change][] = []
    let timer: ReturnType<typeof setTimeout> | null = null
    let saving: Promise<void> | null = null
    let sequence = 0

    function canMark(): boolean {
        return loaded.value && !!options.shownHead()
    }

    function isReviewed(path: string): boolean {
        return marks.value.get(path)?.status === 'valid'
    }

    function isOutdated(path: string): boolean {
        return marks.value.get(path)?.status === 'outdated'
    }

    // Marks belong to the files of a head commit, so ProPR reads them only while the view shows live files.
    async function load(): Promise<void> {
        if (!options.shownHead()) return
        const request = ++sequence
        loading.value = true
        try {
            const result = await getPullRequestReviewMarks(options.clientId, options.identity)
            if (request !== sequence) return
            if (!result) {
                error.value = 'ProPR does not know this pull request in this client.'
                return
            }
            stored = new Map(result.marks.map((mark) => [mark.filePath, { headSha: mark.headSha, status: mark.status }]))
            // A change that waits for its request stays on the screen until ProPR has stored it.
            const shown = new Map(stored)
            for (const [path, change] of pending) apply(shown, path, change)
            marks.value = shown
            lastMarkedHeadSha.value = result.lastMarkedHeadSha
            compareError.value = result.liveFailure
                ? [LIVE_FAILURE_REASONS[result.liveFailure], result.liveFailureMessage].filter(Boolean).join(' ')
                : ''
            loaded.value = true
            error.value = ''
        } catch (err) {
            if (request === sequence) error.value = messageOf(err, 'ProPR could not load your reviewed marks.')
        } finally {
            if (request === sequence) loading.value = false
        }
    }

    function apply(target: Map<string, Mark>, path: string, change: Change): void {
        if (change.reviewed) target.set(path, { headSha: change.headSha, status: 'valid' })
        else target.delete(path)
    }

    function toggle(paths: string[], reviewed: boolean): void {
        const headSha = options.shownHead()
        if (!loaded.value || !headSha || paths.length === 0) return
        const shown = new Map(marks.value)
        for (const path of paths) {
            const change = { reviewed, headSha }
            pending.set(path, change)
            apply(shown, path, change)
        }
        marks.value = shown
        saveError.value = ''
        schedule()
    }

    function schedule(): void {
        if (timer) clearTimeout(timer)
        timer = setTimeout(() => {
            timer = null
            void flush()
        }, REVIEW_MARK_SAVE_DELAY_MS)
    }

    function flush(): Promise<void> {
        if (timer) {
            clearTimeout(timer)
            timer = null
        }
        saving ??= drain().finally(() => {
            saving = null
        })
        return saving
    }

    // Stores the waiting changes in requests of one head commit and at most REVIEW_MARKS_PER_REQUEST files each. A change
    // that arrives during a request joins the next one.
    async function drain(): Promise<void> {
        while (pending.size > 0) {
            const headSha = pending.values().next().value!.headSha
            const batch = [...pending].filter(([, change]) => change.headSha === headSha).slice(0, REVIEW_MARKS_PER_REQUEST)
            for (const [path] of batch) pending.delete(path)
            try {
                const reached = await setPullRequestReviewMarks(options.clientId, options.identity, headSha,
                    batch.map(([path, change]) => ({ path, reviewed: change.reviewed })))
                if (!reached) throw new Error('ProPR does not know this pull request in this client.')
                for (const [path, change] of batch) apply(stored, path, change)
            } catch (err) {
                fail(batch, messageOf(err, 'ProPR could not save your reviewed marks.'))
            }
        }
    }

    // The files of a failed request return to their stored marks, unless the user changed them again in the meantime.
    function fail(batch: [string, Change][], message: string): void {
        const shown = new Map(marks.value)
        for (const [path] of batch) {
            if (pending.has(path)) continue
            const mark = stored.get(path)
            if (mark) shown.set(path, mark)
            else shown.delete(path)
        }
        marks.value = shown
        failed = [...failed.filter(([path]) => !batch.some(([changed]) => changed === path)), ...batch]
        saveError.value = message
    }

    function retrySave(): void {
        const retry = failed
        failed = []
        saveError.value = ''
        const shown = new Map(marks.value)
        for (const [path, change] of retry) {
            if (pending.has(path)) continue
            pending.set(path, change)
            apply(shown, path, change)
        }
        marks.value = shown
        if (pending.size > 0) void flush()
    }

    return {
        loading,
        loaded,
        error,
        saveError,
        lastMarkedHeadSha,
        compareError,
        canMark,
        isReviewed,
        isOutdated,
        toggle,
        load,
        flush,
        retrySave,
    }
}
