// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onBeforeUnmount, ref, watch } from 'vue'
import {
    defaultMergeForm,
    mergeFields,
    mergeFormComplete,
    mergeRequestOf,
    normalizeMergeForm,
    type MergeForm,
} from '@/features/pull-requests/pullRequestMergeRules'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { blockerText, offersVoteSettingsLink } from '@/features/pull-requests/pullRequestVoteRules'
import { STATE_POLL_INTERVAL_MS, type ConversationTarget } from '@/features/pull-requests/usePullRequestConversation'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import { mergePullRequest, type PullRequestActionRefusal, type PullRequestActionResult } from '@/services/pullRequestActionsService'

export interface MergeOptions {
    /** The votes and the access of the header, whose access the merge reads and replaces. */
    actions: UsePullRequestActions
    /** The pull request and client, or null while the view shows no overview. */
    target: () => ConversationTarget | null
    /** Whether the overview lists linked work items, which an Azure DevOps completion can complete. */
    linkedWorkItems: () => boolean
    /**
     * The head commit that the view shows, or null without one: the head of the changes that the Changes tab loaded, or
     * the head of the overview without loaded changes. The dialog compares it with the head of the readiness that it
     * reads, so the user merges only the commits that the view shows.
     */
    shownHead: () => string | null
    /**
     * The running reads that change the head commit that the view shows, such as the read of the overview from the
     * provider and the load of the new commits in the Changes tab, or null. The dialog waits for them before it compares
     * the head commits.
     */
    shownHeadRead: () => Promise<void> | null
    /**
     * Called after a merge and after a refusal that changed the state of the pull request, so the view reads the
     * overview, the review list and the conversation again.
     */
    onChanged: () => Promise<void> | void
    /**
     * Called when a queued completion ended with a merged or closed pull request. The temporary copy can still hold the
     * open pull request, so the view makes ProPR read the overview from the provider.
     */
    onCompleted: () => Promise<void> | void
    /**
     * Whether a change of the state of the pull request runs, such as a close. Its answer replaces the access of the
     * header, so no merge starts while it runs.
     */
    stateChanging?: () => boolean
}

/** A refusal or a notice of a merge, which the dialog shows. */
export interface MergeNotice {
    code: string | null
    message: string
    /** `notice` for new commits and a merge that the provider did not confirm, `error` for a refusal or a failed request. */
    tone: 'error' | 'notice'
    /** Whether the link to the Source control accounts of the settings follows the message. */
    settingsLink: boolean
    /** Whether the button that loads the new commits follows the message. */
    newCommits: boolean
    /** The blockers of a refused merge, as the readiness line names them. */
    blockers: string[]
}

/** After a queued Azure DevOps completion, the access is read from the provider at this interval. */
export const COMPLETION_POLL_MS = 5_000

/** The short interval holds for this time after the completion was queued; afterwards the access is read at the interval of the state poll. */
export const COMPLETION_SHORT_POLL_FOR_MS = 60_000

/** The reasons against a merge that the readiness line shows through its summary, its blockers or "Completion requested". */
const LINE_CODES = new Set(['merge_blocked', 'merge_conflict', 'completion_queued'])

// The answer to a merge of an earlier head commit. The notice offers to load the new commits.
const REVISION_CHANGED_MESSAGE = 'The pull request has new commits. Load them and check the changes before you merge.'

function keyOf(target: ConversationTarget | null): string {
    if (!target) return ''
    const { provider, host, repository, number } = target.identity
    return `${target.clientId}|${provider}|${host.toLowerCase()}|${repository.toLowerCase()}|${number}`
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

function sameCommit(left: string, right: string): boolean {
    return left.toLowerCase() === right.toLowerCase()
}

function errorNotice(message: string): MergeNotice {
    return { code: null, message, tone: 'error', settingsLink: false, newCommits: false, blockers: [] }
}

const NEW_COMMITS_NOTICE: MergeNotice = {
    code: 'revision_changed',
    message: REVISION_CHANGED_MESSAGE,
    tone: 'notice',
    settingsLink: false,
    newCommits: true,
    blockers: [],
}

function noticeOf(refusal: PullRequestActionRefusal): MergeNotice {
    const newCommits = refusal.code === 'revision_changed'
    return {
        code: refusal.code,
        message: newCommits ? REVISION_CHANGED_MESSAGE : refusal.message,
        tone: newCommits || refusal.code === 'write_unconfirmed' ? 'notice' : 'error',
        settingsLink: offersVoteSettingsLink(refusal.code),
        newCommits,
        blockers: (refusal.blockers ?? []).map(blockerText),
    }
}

/**
 * The merge of a pull request in a client from the header of the PR view: the merge button, the dialog with the options
 * of the repository, the running merge, the notice of a refused merge, the note of the last merge and a queued Azure
 * DevOps completion. Another pull request or client drops all of it.
 */
export function usePullRequestMerge(options: MergeOptions) {
    const { actions } = options
    const isOpen = ref(false)
    /** True while the dialog reads the readiness from the provider after it opened. */
    const preparing = ref(false)
    const merging = ref(false)
    const notice = ref<MergeNotice | null>(null)
    /** The note of the last merge, such as a source branch that the provider did not delete. */
    const note = ref<string | null>(null)
    /** True from a queued Azure DevOps completion until the readiness shows the pull request merged or the completion ended. */
    const completionRequested = ref(false)
    /** The choices of the dialog, kept for the next opening; null until the dialog first opens for the pull request. */
    const form = ref<MergeForm | null>(null)
    /**
     * The head commit that the dialog shows and that the merge carries: the head of the readiness that the dialog read
     * when it opened. A later read does not change it, so the merge never carries a head that the user did not see.
     */
    const confirmedHead = ref<string | null>(null)
    /** True after a read or the view had another head commit than the dialog shows, until the dialog opens again. */
    const headChanged = ref(false)
    /** True after a throttled merge until the wait of the provider ended. */
    const throttled = ref(false)

    /** Another pull request or client and every reset start a new generation, and an answer of an earlier one is dropped. */
    let generation = 0
    /** Each opening and closing of the dialog, so the read of an earlier opening does not end the preparation of a later one. */
    let opening = 0
    /** Whether the choices were filled from known merge options. */
    let formWithOptions = false
    let pollTimer: ReturnType<typeof setTimeout> | null = null
    let throttleTimer: ReturnType<typeof setTimeout> | null = null
    /** The notice of the throttled merge, which the dialog shows again when it opens during the wait. */
    let throttleNotice: MergeNotice | null = null
    let pollStartedAt = 0
    let mounted = true

    const access = computed(() => actions.access.value)
    const readiness = computed(() => access.value?.readiness ?? null)
    const action = computed(() => actions.actionOf('merge'))
    const fields = computed(() => mergeFields(access.value, options.linkedWorkItems()))
    /** The head commit that the dialog shows and that the merge carries, or null until the opening read succeeded. */
    const headSha = computed(() => confirmedHead.value)
    const providerName = computed(() => providerLabel(actions.provider.value))
    /** The label of the provider for the merge, such as Complete on Azure DevOps. */
    const label = computed(() => action.value?.label ?? 'Merge')
    const busyLabel = computed(() => (actions.provider.value === 'azureDevOps' ? 'Completing…' : 'Merging…'))
    /**
     * Whether the header shows the merge button: the user passed the write access, the provider merges, and the pull
     * request is not merged.
     */
    const shown = computed(() => actions.canAct.value && !!action.value && readiness.value?.state !== 'merged')
    const available = computed(() => !!action.value?.available)
    /** True while a vote or a change of the state of the pull request runs, so the merge waits for it. */
    const blocked = computed(() => !!actions.writing.value || (options.stateChanging?.() ?? false))
    /**
     * Why the user cannot merge, for the readiness line, or null. The line names blockers, conflicts and a queued
     * completion through its other parts, so the reason appears for the other cases, such as a draft.
     */
    const lineReason = computed(() => {
        const entry = action.value
        if (!actions.canAct.value || !shown.value || !entry || entry.available || LINE_CODES.has(entry.code ?? '')) return null
        return entry.message
    })
    const canSubmit = computed(() => {
        const current = form.value
        return isOpen.value && !preparing.value && !merging.value && !blocked.value && !throttled.value && available.value
            && !!confirmedHead.value && !headChanged.value && !!current && mergeFormComplete(current, fields.value)
    })

    function isCurrent(started: number, key: string): boolean {
        return mounted && started === generation && keyOf(options.target()) === key
    }

    // The dialog shows the notice of new commits, and the merge stays disabled until the dialog opens again.
    function markHeadChanged(): void {
        headChanged.value = true
        notice.value = NEW_COMMITS_NOTICE
    }

    // Fills the choices from the merge options of the readiness. A form from a read without merge options offered no
    // fields, so it holds no choices of the user, and the options that arrive later give its defaults. A form from known
    // options keeps the choices that the options still allow. While the options are unknown, such as after a read
    // without a readiness, the choices stay as the user set them.
    function applyOptions(): void {
        const known = !!readiness.value?.mergeOptions
        if (!form.value) {
            form.value = defaultMergeForm(access.value, fields.value)
            formWithOptions = known
            return
        }
        if (!known) return
        form.value = formWithOptions ? normalizeMergeForm(form.value, access.value, fields.value) : defaultMergeForm(access.value, fields.value)
        formWithOptions = true
    }

    // Every read of the access, such as a read after a refusal or a follow-up read of a vote, keeps the choices that the
    // merge options still allow. A read with another head commit than the one that the open dialog shows, or an overview
    // with another head, means new commits.
    watch(access, () => {
        if (form.value) applyOptions()
    })
    watch([() => readiness.value?.revision?.headSha ?? null, () => options.shownHead()], compareHeads)

    // Shows the notice of new commits when the readiness or the view has another head commit than the open dialog. A
    // running merge compares after its answer, because a new head commit can arrive while the merge runs.
    function compareHeads(): void {
        const confirmed = confirmedHead.value
        if (!isOpen.value || preparing.value || merging.value || !confirmed || headChanged.value) return
        const heads = [readiness.value?.revision?.headSha ?? null, options.shownHead()]
        if (heads.some((head) => !!head && !sameCommit(head, confirmed))) markHeadChanged()
    }

    // After a throttled merge, the merge waits for the time that the provider asked for, as a throttled vote does.
    function throttle(seconds: number, refusal: MergeNotice): void {
        stopThrottle()
        throttled.value = true
        throttleNotice = refusal
        throttleTimer = setTimeout(() => {
            throttleTimer = null
            throttled.value = false
            throttleNotice = null
            if (notice.value?.code === 'throttled') notice.value = null
        }, seconds * 1000)
    }

    function stopThrottle(): void {
        if (throttleTimer) clearTimeout(throttleTimer)
        throttleTimer = null
        throttled.value = false
        throttleNotice = null
    }

    /**
     * Opens the dialog and reads the readiness from the provider. The dialog shows the head commit of that read and merges
     * it, unless the view shows another head commit, which means new commits that the user has not loaded. The running
     * reads of the view end before the dialog compares the head commits.
     */
    async function open(): Promise<void> {
        const target = options.target()
        if (!target || !actions.canAct.value || !shown.value || isOpen.value || blocked.value) return
        const started = generation
        const key = keyOf(target)
        const current = ++opening
        note.value = null
        notice.value = throttleNotice
        confirmedHead.value = null
        headChanged.value = false
        applyOptions()
        isOpen.value = true
        preparing.value = true
        const read = await actions.loadAccess(true)
        if (!isCurrent(started, key) || current !== opening) return
        // The running reads of the view bring the head commit that the view shows next. A failed read leaves the head
        // commit on screen, and the dialog compares with that one.
        const shownHeadRead = read ? options.shownHeadRead() : null
        if (shownHeadRead) {
            await shownHeadRead.catch(() => undefined)
            if (!isCurrent(started, key) || current !== opening) return
        }
        preparing.value = false
        const head = readiness.value?.revision?.headSha ?? null
        if (!read) {
            notice.value = errorNotice(actions.error.value || `ProPR could not read the pull request from ${providerName.value}, so it cannot merge it now.`)
            return
        }
        if (!head) {
            notice.value = errorNotice(`ProPR could not read the pull request from ${providerName.value}, so it cannot merge it now.`)
            return
        }
        applyOptions()
        confirmedHead.value = head
        const shownHead = options.shownHead()
        if (shownHead && !sameCommit(shownHead, head)) markHeadChanged()
    }

    /** Closes the dialog and keeps its choices for the next opening. A running merge keeps the dialog open. */
    function close(): void {
        if (merging.value) return
        opening += 1
        isOpen.value = false
        preparing.value = false
        notice.value = null
    }

    // Applies the answer of a refused merge. Every refusal can follow a change at the provider, so the access is read
    // again; a state that changed and a merge that the provider did not confirm read the view again as well.
    async function refused(refusal: PullRequestActionRefusal): Promise<void> {
        void actions.loadAccess(true)
        if (refusal.code === 'state_changed' || refusal.code === 'write_unconfirmed') await options.onChanged()
    }

    /** Sends the merge with the choices of the dialog and the head commit that the dialog shows. */
    async function submit(): Promise<void> {
        const target = options.target()
        const current = form.value
        const head = confirmedHead.value
        if (!target || !current || !head || !canSubmit.value) return
        const started = generation
        const key = keyOf(target)
        merging.value = true
        notice.value = null
        let result: PullRequestActionResult
        try {
            result = await mergePullRequest(target.clientId, target.identity, mergeRequestOf(current, fields.value, head))
        } catch (err) {
            if (isCurrent(started, key)) {
                merging.value = false
                notice.value = errorNotice(messageOf(err, 'ProPR could not send the merge.'))
                compareHeads()
            }
            return
        }
        if (!isCurrent(started, key)) return
        merging.value = false
        if (!result.applied) {
            notice.value = noticeOf(result)
            if (result.code === 'revision_changed') headChanged.value = true
            if (result.code === 'throttled') throttle(result.retryAfterSeconds ?? 60, notice.value)
            compareHeads()
            await refused(result)
            return
        }
        // Without an access in the answer, ProPR could not read the pull request again after the merge. The header keeps
        // the earlier access and reads it again.
        if (result.access) actions.replaceAccess(result.access)
        else void actions.loadAccess(true)
        isOpen.value = false
        form.value = null
        formWithOptions = false
        note.value = result.note
        if (result.outcome === 'queued') startCompletionPoll(started, key)
        await options.onChanged()
    }

    function stopCompletionPoll(): void {
        if (pollTimer) clearTimeout(pollTimer)
        pollTimer = null
    }

    function startCompletionPoll(started: number, key: string): void {
        completionRequested.value = true
        pollStartedAt = Date.now()
        scheduleCompletionRead(started, key)
    }

    // Reads every five seconds during the first minute, and at the interval of the state poll afterwards.
    function scheduleCompletionRead(started: number, key: string): void {
        stopCompletionPoll()
        const delay = Date.now() - pollStartedAt < COMPLETION_SHORT_POLL_FOR_MS ? COMPLETION_POLL_MS : STATE_POLL_INTERVAL_MS
        pollTimer = setTimeout(() => void readCompletion(started, key), delay)
    }

    // A queued completion ends when the readiness of a successful read shows the pull request merged, a failed
    // completion, or an open pull request without a queued completion, such as after a cancellation at the provider. A
    // failed read keeps the poll, because the readiness on screen is older than the completion. After the first minute, a
    // hidden page reads nothing, as the state poll of the view does.
    async function readCompletion(started: number, key: string): Promise<void> {
        pollTimer = null
        if (!isCurrent(started, key) || !completionRequested.value) return
        const longPhase = Date.now() - pollStartedAt >= COMPLETION_SHORT_POLL_FOR_MS
        if (!(longPhase && document.visibilityState === 'hidden')) {
            const read = await actions.loadAccess(true)
            if (!isCurrent(started, key)) return
            const current = readiness.value
            if (read && current && (current.state !== 'open' || !current.completionQueued)) {
                completionRequested.value = false
                if (current.state !== 'open') await options.onCompleted()
                return
            }
        }
        scheduleCompletionRead(started, key)
    }

    function reset(): void {
        generation += 1
        opening += 1
        stopCompletionPoll()
        stopThrottle()
        confirmedHead.value = null
        headChanged.value = false
        isOpen.value = false
        preparing.value = false
        merging.value = false
        notice.value = null
        note.value = null
        completionRequested.value = false
        form.value = null
        formWithOptions = false
    }

    // Another pull request or client drops the dialog, its choices, the note and a queued completion, because they belong
    // to the previous pull request.
    watch(() => keyOf(options.target()), reset)

    onBeforeUnmount(() => {
        mounted = false
        stopCompletionPoll()
        stopThrottle()
    })

    return {
        action,
        available,
        blocked,
        throttled,
        shown,
        label,
        busyLabel,
        providerName,
        lineReason,
        isOpen,
        preparing,
        merging,
        form,
        fields,
        headSha,
        readiness,
        canSubmit,
        notice,
        note,
        completionRequested,
        open,
        close,
        submit,
    }
}

export type UsePullRequestMerge = ReturnType<typeof usePullRequestMerge>
