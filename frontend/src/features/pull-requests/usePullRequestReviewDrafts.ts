// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onBeforeUnmount, ref, watch } from 'vue'
import type { ConversationTarget } from '@/features/pull-requests/usePullRequestConversation'
import { ElevationRequiredError } from '@/services/elevationRequirement'
import type { PullRequestCommentRefusal, PullRequestCommentResult, PullRequestCommentWritten } from '@/services/pullRequestCommentsService'
import {
    changePullRequestReviewDraft,
    deletePullRequestReviewDraft,
    discardPullRequestReview,
    listPullRequestReviewDrafts,
    postPullRequestReviewDraft,
    submitPullRequestReview,
    type PullRequestReviewDraft,
} from '@/services/pullRequestReviewDraftsService'

/** A draft that the provider confirmed as a comment, a reply or a status change. */
export interface PostedDraft {
    draft: PullRequestReviewDraft
    written: PullRequestCommentWritten
}

/** The request on the review that runs: one at a time per pull request. */
export interface RunningReviewRequest {
    action: 'save' | 'post' | 'delete' | 'discard' | 'submit'
    /** The draft of the request, or null for a request on the whole review. */
    draftId: string | null
}

export interface ReviewDraftOptions {
    /** The pull request and client, or null while the view shows no overview. */
    target: () => ConversationTarget | null
    /** Whether the drafts are read; the view reads them once a tab with comments has been opened. */
    enabled: () => boolean
    /** Called with the drafts that the provider confirmed, so the view reads the conversation again. */
    onPosted: (posted: PostedDraft[]) => Promise<void> | void
    /** Called with a refused write, so the comment access and the wait of a throttled account follow it. */
    onRefused: (refusal: PullRequestCommentRefusal) => Promise<void> | void
}

/** The time after which the drafts are read again while another request posts one of them, such as in another window. */
export const POSTING_READ_MS = 10_000

function keyOf(target: ConversationTarget | null): string {
    if (!target) return ''
    const { provider, host, repository, number } = target.identity
    return `${target.clientId}|${provider}|${host.toLowerCase()}|${repository.toLowerCase()}|${number}`
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

function commentCount(count: number): string {
    return count === 1 ? '1 comment' : `${count} comments`
}

/**
 * The review of the user on a pull request in a client: the drafts that ProPR stores until the user posts them, the one
 * running request and the dialog that submits the review. A review is active while it holds a draft.
 */
export function usePullRequestReviewDrafts(options: ReviewDraftOptions) {
    const drafts = ref<PullRequestReviewDraft[]>([])
    const loadError = ref('')
    const running = ref<RunningReviewRequest | null>(null)
    /** The failure or the result of the last request on the review, shown in the dialog and in the bar. */
    const notice = ref('')
    const submitOpen = ref(false)
    const discardQuestion = ref(false)
    /** The ids of the drafts whose text is open in an editor, once per open editor. */
    const edited = ref<string[]>([])

    let sequence = 0
    /** Counts the pull requests and clients that the review showed, so a late answer does not change a later one. */
    let generation = 0
    let listed = false
    let readAfterRequest = false
    let loadedKey = ''
    let postingTimer: ReturnType<typeof setTimeout> | null = null
    let mounted = true

    const active = computed(() => drafts.value.length > 0)
    /** The drafts that Submit review posts. An unconfirmed draft is posted only by a request for that draft. */
    const submittable = computed(() => drafts.value.filter((draft) => draft.state === 'in_review'))

    function show(next: PullRequestReviewDraft[]): void {
        drafts.value = next
        scheduleRead()
    }

    // Another request that posts a draft does not report its end, so the drafts are read until no draft is being posted.
    function scheduleRead(): void {
        if (postingTimer) clearTimeout(postingTimer)
        postingTimer = drafts.value.some((draft) => draft.state === 'posting') ? setTimeout(() => void load(), POSTING_READ_MS) : null
    }

    async function load(): Promise<void> {
        const target = options.target()
        if (!target) return
        const request = ++sequence
        loadedKey = keyOf(target)
        try {
            const next = await listPullRequestReviewDrafts(target.clientId, target.identity)
            if (request !== sequence || !mounted) return
            loadError.value = ''
            listed = true
            show(next)
        } catch (err) {
            if (request !== sequence || !mounted) return
            // The view shows the notice of the elevation already.
            loadError.value = err instanceof ElevationRequiredError ? '' : messageOf(err, 'ProPR could not load the drafts of your review.')
            scheduleRead()
        }
    }

    /**
     * Adds a draft that ProPR stored for the open composer. The list is read again when it was not complete before, and
     * after a running request, whose answer can be older than the draft.
     */
    function added(draft: PullRequestReviewDraft): void {
        sequence += 1
        notice.value = ''
        show([...drafts.value, draft])
        if (running.value) readAfterRequest = true
        else if (!listed) void load()
    }

    /** Reads the drafts after a change outside the view, such as in the chat panel. A running request ends first. */
    function refresh(): void {
        if (running.value) readAfterRequest = true
        else void load()
    }

    /** Reports that a card opened or closed the editor of a draft. Submit review waits for the open editors. */
    function setEditing(draftId: string, open: boolean): void {
        if (open) edited.value = [...edited.value, draftId]
        else {
            const index = edited.value.indexOf(draftId)
            edited.value = edited.value.filter((_, position) => position !== index)
        }
    }

    // Returns whether the view still shows the pull request and client of a request.
    function currentFor(target: ConversationTarget): () => boolean {
        const key = keyOf(target)
        const started = generation
        return () => mounted && started === generation && keyOf(options.target()) === key
    }

    // Runs one request on the review. An answer for another pull request or client is dropped.
    async function run<T>(request: RunningReviewRequest, send: (target: ConversationTarget) => Promise<T>, fallback: string): Promise<T | undefined> {
        const target = options.target()
        if (!target || running.value) return undefined
        const isCurrent = currentFor(target)
        // A read that started before the request would bring back its earlier state.
        sequence += 1
        running.value = request
        notice.value = ''
        try {
            const result = await send(target)
            if (!isCurrent()) return undefined
            // A read during the request can hold the state before its result.
            sequence += 1
            return result
        } catch (err) {
            if (isCurrent()) {
                notice.value = messageOf(err, fallback)
                void load()
            }
            return undefined
        } finally {
            if (isCurrent()) {
                running.value = null
                if (readAfterRequest) {
                    readAfterRequest = false
                    // The caller applies the result first.
                    void Promise.resolve().then(load)
                }
            }
        }
    }

    function replace(draft: PullRequestReviewDraft): void {
        show(drafts.value.map((candidate) => (candidate.id === draft.id ? draft : candidate)))
    }

    /** Saves the text of a draft. Returns whether ProPR stored it. */
    async function save(draftId: string, text: string): Promise<boolean> {
        const saved = await run(
            { action: 'save', draftId },
            (target) => changePullRequestReviewDraft(target.clientId, target.identity, draftId, { text }),
            'ProPR could not save the draft.',
        )
        if (saved) replace(saved)
        return !!saved
    }

    /** Makes a comment on lines a general comment, for example after a push changed its lines. */
    async function makeGeneral(draftId: string): Promise<void> {
        const saved = await run(
            { action: 'save', draftId },
            (target) => changePullRequestReviewDraft(target.clientId, target.identity, draftId, { general: true }),
            'ProPR could not change the draft.',
        )
        if (saved) replace(saved)
    }

    async function remove(draftId: string): Promise<void> {
        const deleted = await run({ action: 'delete', draftId }, async (target) => {
            await deletePullRequestReviewDraft(target.clientId, target.identity, draftId)
            return true
        }, 'ProPR could not delete the draft.')
        if (!deleted) return
        show(drafts.value.filter((draft) => draft.id !== draftId))
        if (!active.value) submitOpen.value = false
    }

    /** Posts one draft now and leaves the others in the review. */
    async function post(draftId: string): Promise<void> {
        const draft = drafts.value.find((candidate) => candidate.id === draftId)
        if (!draft || edited.value.includes(draftId)) return
        const result: PullRequestCommentResult | undefined = await run(
            { action: 'post', draftId },
            (target) => postPullRequestReviewDraft(target.clientId, target.identity, draftId),
            'ProPR could not post the draft.',
        )
        if (!result) return
        if (!result.written) {
            notice.value = result.message
            await Promise.all([load(), options.onRefused(result)])
            return
        }
        show(drafts.value.filter((candidate) => candidate.id !== draftId))
        if (!active.value) submitOpen.value = false
        await options.onPosted([{ draft, written: result }])
    }

    function askDiscard(): void {
        if (!running.value && active.value) discardQuestion.value = true
    }

    function keep(): void {
        discardQuestion.value = false
    }

    async function confirmDiscard(): Promise<void> {
        discardQuestion.value = false
        const discarded = await run({ action: 'discard', draftId: null }, async (target) => {
            await discardPullRequestReview(target.clientId, target.identity)
            return true
        }, 'ProPR could not discard your review.')
        if (!discarded) return
        show([])
        submitOpen.value = false
    }

    function openSubmit(): void {
        notice.value = ''
        submitOpen.value = active.value
    }

    function closeSubmit(): void {
        if (running.value?.action !== 'submit') submitOpen.value = false
    }

    /**
     * Posts the drafts that the dialog shows. A draft that another window added meanwhile stays in the review. Returns
     * whether the review is empty afterwards and the view still shows its pull request, so a vote can follow.
     */
    async function submit(): Promise<boolean> {
        const target = options.target()
        if (!target || edited.value.length > 0) return false
        const isCurrent = currentFor(target)
        const before = submittable.value
        const result = await run(
            { action: 'submit', draftId: null },
            () => submitPullRequestReview(target.clientId, target.identity, before.map((draft) => draft.id)),
            'ProPR could not submit your review.',
        )
        if (!result) {
            // ProPR can have posted drafts before the request failed, so the conversation is read again.
            if (isCurrent()) await options.onPosted([])
            return false
        }
        if ('written' in result) {
            notice.value = result.message
            await options.onRefused(result)
            return false
        }
        show(result.drafts)
        const posted = result.results.flatMap(({ draftId, result: outcome }) => {
            const draft = before.find((candidate) => candidate.id === draftId)
            return draft && outcome.written ? [{ draft, written: outcome }] : []
        })
        const refusals = result.results.flatMap(({ result: outcome }) => (outcome.written ? [] : [outcome]))
        const empty = result.drafts.length === 0
        if (empty) submitOpen.value = false
        else notice.value = `ProPR posted ${commentCount(posted.length)}. ${commentCount(result.drafts.length)} ${result.drafts.length === 1 ? 'stays' : 'stay'} in your review.`
        if (posted.length > 0) await options.onPosted(posted)
        for (const refusal of refusals) await options.onRefused(refusal)
        return empty && isCurrent()
    }

    /** The drafts of replies and status changes of a thread. */
    function ofThread(threadId: string | null | undefined): PullRequestReviewDraft[] {
        return threadId ? drafts.value.filter((draft) => draft.threadKey === threadId) : []
    }

    function reset(): void {
        sequence += 1
        generation += 1
        listed = false
        readAfterRequest = false
        loadedKey = ''
        show([])
        loadError.value = ''
        running.value = null
        notice.value = ''
        submitOpen.value = false
        discardQuestion.value = false
    }

    watch(() => [keyOf(options.target()), options.enabled()] as const, ([key, enabled]) => {
        if (key === loadedKey && key) return
        reset()
        if (key && enabled) void load()
    }, { immediate: true })

    onBeforeUnmount(() => {
        mounted = false
        if (postingTimer) clearTimeout(postingTimer)
    })

    return {
        drafts,
        active,
        submittable,
        loadError,
        running,
        notice,
        submitOpen,
        discardQuestion,
        edited,
        load,
        refresh,
        added,
        setEditing,
        save,
        makeGeneral,
        remove,
        post,
        askDiscard,
        keep,
        confirmDiscard,
        openSubmit,
        closeSubmit,
        submit,
        ofThread,
    }
}

export type UsePullRequestReviewDrafts = ReturnType<typeof usePullRequestReviewDrafts>
