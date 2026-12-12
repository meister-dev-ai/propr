// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { COMMENT_TEXT_LIMIT } from '@/features/pull-requests/pullRequestCommentRules'
import { UNLICENSED_CODE } from '@/features/pull-requests/pullRequestActionsLicense'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { menuVotes, offersVoteSettingsLink } from '@/features/pull-requests/pullRequestVoteRules'
import type { ConversationTarget } from '@/features/pull-requests/usePullRequestConversation'
import {
    castPullRequestVote,
    getPullRequestActionAccess,
    type PullRequestActionAccess,
    type PullRequestActionEntry,
    type PullRequestActionRefusal,
    type PullRequestActionResult,
    type PullRequestVoteName,
    type PullRequestVoteOption,
} from '@/services/pullRequestActionsService'
import type { ScmProvider } from '@/services/pullRequestHubService'

export interface ActionOptions {
    /** The pull request and client, or null while the view shows no overview. */
    target: () => ConversationTarget | null
    /**
     * The head commit of the changes that the Changes tab shows, or null while it shows none. A vote carries this head,
     * so the user votes on the commits that the user looked at; without it, the vote carries the head of the readiness.
     */
    shownHead: () => string | null
    /** Called after a vote that the provider confirmed or did not confirm, so the view reads the overview and the conversation again. */
    onChanged: () => Promise<void> | void
    /** Whether another action on the pull request runs, such as a merge. No vote starts while it runs. */
    actionRunning?: () => boolean
}

/** A refusal or a notice of a vote, shown below the header or in the dialog of a change request. */
export interface VoteNotice {
    code: string | null
    message: string
    /** `notice` for a vote that the provider did not confirm and for new commits, `error` for a refusal or a failed request. */
    tone: 'error' | 'notice'
    /** Whether the link to the Source control accounts of the settings follows the message. */
    settingsLink: boolean
    /** Whether the button that loads the new commits follows the message. */
    newCommits: boolean
}

/** A vote that the provider confirmed and that the readiness does not list yet. */
export interface PendingVote {
    /** The vote that the header shows meanwhile; null after a reset. */
    vote: string | null
    provider: ScmProvider
}

/** The refusals that change what the access check answers, so the access is read again after them. */
const ACCESS_CODES = new Set([
    UNLICENSED_CODE,
    'action_role',
    'personal_tokens_disabled',
    'no_covering_token',
    'token_refused',
    'not_live',
    'elevation_required',
    'own_pull_request',
    'state_changed',
    'action_unsupported',
    'revision_changed',
])

/** The vote menu reads the readiness from the provider again when it opens, at most once in this time. */
export const FRESH_READ_INTERVAL_MS = 10_000

/**
 * After a confirmed vote that the readiness does not list yet, the access is read again at these times after the vote.
 * A vote that the readiness still does not list after the last read ends there, so the header shows the vote that the
 * provider lists.
 */
export const VOTE_FOLLOW_UP_READS_MS = [5_000, 15_000] as const

// The answer to a vote on an earlier head commit. The notice offers to load the new commits.
const REVISION_CHANGED_MESSAGE = 'The pull request has new commits. Load them and check the changes before you vote.'

function keyOf(target: ConversationTarget | null): string {
    if (!target) return ''
    const { provider, host, repository, number } = target.identity
    return `${target.clientId}|${provider}|${host.toLowerCase()}|${repository.toLowerCase()}|${number}`
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

const READ_FAILED = 'ProPR could not check which actions you can take on this pull request.'

// The failure of a read of the access as the readiness line shows it: what failed, then the reason of the API.
function readFailureOf(err: unknown): string {
    const reason = messageOf(err, '')
    return !reason || reason === READ_FAILED ? READ_FAILED : `${READ_FAILED} ${reason}`
}

function noticeOf(refusal: PullRequestActionRefusal): VoteNotice {
    const newCommits = refusal.code === 'revision_changed'
    return {
        code: refusal.code,
        message: newCommits ? REVISION_CHANGED_MESSAGE : refusal.message,
        tone: newCommits || refusal.code === 'write_unconfirmed' ? 'notice' : 'error',
        settingsLink: offersVoteSettingsLink(refusal.code),
        newCommits,
    }
}

/**
 * The votes of the user on a pull request in a client: which votes the user can cast and with which token, the
 * readiness of the pull request, the one running vote, the draft of a change request, the notice of the last vote and
 * the vote that the provider confirmed but the readiness does not list yet. Another pull request or client drops all of
 * it.
 */
export function usePullRequestActions(options: ActionOptions) {
    const access = shallowRef<PullRequestActionAccess | null>(null)
    const loading = ref(false)
    const error = ref('')
    /** True while a read of the readiness from the provider runs, which the menu shows. */
    const checking = ref(false)
    /** The vote that runs: one at a time per pull request. */
    const writing = ref<string | null>(null)
    const notice = ref<VoteNotice | null>(null)
    /** Where the notice stands: below the header, or in the dialog of a change request that stays open. */
    const noticeInDialog = ref(false)
    const pending = ref<PendingVote | null>(null)
    /** True while the provider limits the requests of the user's account; the votes stay disabled until the wait has passed. */
    const throttled = ref(false)
    /** The vote whose dialog asks for its text, or null. */
    const textVote = ref<PullRequestVoteOption | null>(null)
    const draft = ref('')

    let sequence = 0
    /**
     * The generation of the access. A reset for another pull request or client and every vote that the provider
     * confirmed start a new generation, and an answer to a read or a vote of an earlier generation is dropped. A read
     * that started before a confirmed vote would otherwise replace the vote with the access from before it, and the
     * answer to a vote from an earlier visit of the pull request would replace the access and end the running vote of
     * the later visit.
     */
    let generation = 0
    /** The read of the access that runs, which a vote waits for, so the vote carries the head of the newest read. */
    let reading: Promise<boolean> | null = null
    /** Whether the newest read that ended showed its answer, for a read whose answer a newer read replaced. */
    let lastReadShown = false
    /** The vote that runs, so the answer to a dropped vote ends only its own running state. */
    let voteSequence = 0
    let loadedKey = ''
    let freshAt = 0
    let throttleTimer: ReturnType<typeof setTimeout> | null = null
    let followUpTimers: ReturnType<typeof setTimeout>[] = []
    let mounted = true

    const provider = computed<ScmProvider>(() => options.target()?.identity.provider ?? access.value?.provider ?? 'forgejo')
    /** Whether the user passed the checks of the write access, so the header shows the controls of the actions. */
    const canAct = computed(() => !!access.value && !access.value.code)
    /** Whether another action on the pull request runs, such as a merge, so the vote control is disabled. */
    const actionRunning = computed(() => options.actionRunning?.() ?? false)
    /** Whether the license of the installation does not cover pull request actions. The PR view then offers none. */
    const unlicensed = computed(() => access.value?.code === UNLICENSED_CODE)
    /** Whether the user passed the checks of the write access and the provider offers votes, so the user can vote. */
    const canVote = computed(() => canAct.value && (access.value?.votes.length ?? 0) > 0)
    /** The vote that the header shows: the pending vote, or the vote that the readiness lists. */
    const shownVote = computed<string | null>(() => (pending.value ? pending.value.vote : access.value?.currentVote ?? null))
    const votes = computed(() => menuVotes(access.value?.votes ?? [], shownVote.value))
    /** The head commit that a vote carries. */
    const headSha = computed(() => options.shownHead() ?? access.value?.readiness?.revision?.headSha ?? null)
    const textTooLong = computed(() => draft.value.length > COMMENT_TEXT_LIMIT)
    const pendingLabel = computed(() => (pending.value ? `Sent, waiting for ${providerLabel(pending.value.provider)}` : ''))

    // Whether an answer belongs to the access on screen: the same generation, and the same pull request and client.
    function isCurrent(started: number, key: string): boolean {
        return mounted && started === generation && keyOf(options.target()) === key
    }

    // A read that lists the pending vote, or a vote that the user cast since, ends the pending vote.
    function settlePending(read: PullRequestActionAccess | null, last = false): void {
        if (!pending.value) return
        if (last || (read && read.currentVote === pending.value.vote)) {
            pending.value = null
            stopFollowUps()
        }
    }

    /**
     * Reads the access. With `fresh`, ProPR reads the readiness from the provider again when it is older than ten seconds.
     * Returns whether the header shows an access from the read afterwards: false when the read failed, when the client
     * does not reach the pull request, and when the answer belongs to an earlier pull request, client or generation. When
     * a newer read replaced the answer, the result is that of the newer read.
     */
    async function loadAccess(fresh = false): Promise<boolean> {
        const run = readAccess(fresh)
        reading = run
        try {
            return await run
        } finally {
            if (reading === run) reading = null
        }
    }

    // The result of a read whose answer a newer read replaced: the result of the newer read.
    function newerRead(): Promise<boolean> | boolean {
        return reading ?? lastReadShown
    }

    async function readAccess(fresh: boolean): Promise<boolean> {
        const target = options.target()
        if (!target) return false
        const request = ++sequence
        const started = generation
        const key = keyOf(target)
        loading.value = true
        if (fresh) {
            freshAt = Date.now()
            checking.value = true
        }
        error.value = ''
        try {
            const result = await getPullRequestActionAccess(target.clientId, target.identity, fresh)
            if (request !== sequence) return await newerRead()
            if (!isCurrent(started, key)) return false
            access.value = result
            loadedKey = key
            if (!result) error.value = `${READ_FAILED} The client does not reach this pull request.`
            settlePending(result)
            lastReadShown = !!result
            return !!result
        } catch (err) {
            if (request !== sequence) return await newerRead()
            if (isCurrent(started, key)) {
                error.value = readFailureOf(err)
                lastReadShown = false
            }
            return false
        } finally {
            if (request === sequence) {
                loading.value = false
                checking.value = false
            }
        }
    }

    /** The action of the access with this name, such as `merge`, or null when the access lists no such action. */
    function actionOf(name: string): PullRequestActionEntry | null {
        return access.value?.actions.find((action) => action.name === name) ?? null
    }

    /**
     * Shows the access of the answer to an action, such as a merge, that the provider confirmed. The access starts a new
     * generation, so a read that started before the action cannot replace it.
     */
    function replaceAccess(next: PullRequestActionAccess): void {
        generation += 1
        access.value = next
        loadedKey = keyOf(options.target())
        settlePending(next)
        if (pending.value) scheduleFollowUps()
    }

    /** Reads the readiness from the provider when the vote menu opens, at most once in ten seconds. */
    function menuOpened(): void {
        if (writing.value || actionRunning.value || Date.now() - freshAt < FRESH_READ_INTERVAL_MS) return
        void loadAccess(true)
    }

    function throttle(seconds: number): void {
        if (throttleTimer) clearTimeout(throttleTimer)
        throttled.value = true
        throttleTimer = setTimeout(() => {
            throttleTimer = null
            throttled.value = false
            if (notice.value?.code === 'throttled') notice.value = null
        }, seconds * 1000)
    }

    function stopFollowUps(): void {
        followUpTimers.forEach((timer) => clearTimeout(timer))
        followUpTimers = []
    }

    // Reads the access again at the times of the follow-up reads while a vote waits for the readiness.
    function scheduleFollowUps(): void {
        stopFollowUps()
        const key = keyOf(options.target())
        const started = generation
        const last = VOTE_FOLLOW_UP_READS_MS.length - 1
        followUpTimers = VOTE_FOLLOW_UP_READS_MS.map((delay, index) => setTimeout(() => void followUp(started, key, index === last), delay))
    }

    // A follow-up read belongs to the vote that scheduled it; a later confirmed vote schedules its own.
    async function followUp(started: number, key: string, last: boolean): Promise<void> {
        if (!isCurrent(started, key) || !pending.value) return
        await loadAccess(true)
        if (isCurrent(started, key)) settlePending(access.value, last)
    }

    function showNotice(value: VoteNotice | null, inDialog: boolean): void {
        notice.value = value
        noticeInDialog.value = !!value && inDialog
    }

    // Applies the answer of a refused vote: the access is read again where the refusal changes it, a throttled account
    // waits, and a vote that the provider did not confirm reads the overview and the conversation again, so the user can
    // check whether it arrived.
    async function refused(refusal: PullRequestActionRefusal): Promise<void> {
        if (ACCESS_CODES.has(refusal.code)) void loadAccess(true)
        if (refusal.code === 'throttled') throttle(refusal.retryAfterSeconds ?? 60)
        if (refusal.code === 'write_unconfirmed') {
            void loadAccess(true)
            await options.onChanged()
        } else if (refusal.code === 'state_changed') {
            await options.onChanged()
        }
    }

    /**
     * Casts a vote of the menu. A vote that requires a text opens the dialog of the text instead. Every vote except the
     * reset carries the head commit that the user saw. Returns false when the vote is not possible now.
     */
    async function choose(name: string): Promise<boolean> {
        const vote = access.value?.votes.find((candidate) => candidate.name === name)
        if (!vote?.available || !canVote.value || writing.value || throttled.value || actionRunning.value) return false
        if (vote.requiresText) {
            textVote.value = vote
            if (noticeInDialog.value) showNotice(null, false)
            return true
        }
        await cast(vote, null)
        return true
    }

    /** Sends the change request of the dialog with its text. */
    async function submitText(): Promise<void> {
        const vote = textVote.value
        if (!vote || !draft.value.trim() || textTooLong.value) return
        await cast(vote, draft.value)
    }

    /** Closes the dialog of a change request and keeps its text for the next opening. */
    function closeText(): void {
        if (writing.value) return
        textVote.value = null
        if (noticeInDialog.value) showNotice(null, false)
    }

    function setDraft(text: string): void {
        if (!writing.value) draft.value = text
    }

    async function cast(vote: PullRequestVoteOption, text: string | null): Promise<void> {
        const target = options.target()
        if (!target || writing.value || throttled.value || actionRunning.value) return
        const inDialog = text !== null
        const key = keyOf(target)
        const started = generation
        const name = vote.name as PullRequestVoteName
        const running = ++voteSequence
        writing.value = name
        showNotice(null, false)
        // An answer that belongs to an earlier generation, such as after a merge that the provider confirmed meanwhile, is
        // dropped. The vote still ends its running state, unless a later vote runs already.
        const drop = () => {
            if (running === voteSequence) writing.value = null
        }
        // A read that runs, such as after new commits, may bring a newer head commit, so the vote waits for it.
        while (reading) await reading
        if (!isCurrent(started, key)) return drop()
        // The newer read may refuse the vote, such as for a pull request that was merged meanwhile; the menu shows why.
        if (!canVote.value || !access.value?.votes.some((candidate) => candidate.name === name && candidate.available)) {
            writing.value = null
            return
        }
        const head = name === 'reset' ? null : headSha.value
        let result: PullRequestActionResult
        try {
            result = await castPullRequestVote(target.clientId, target.identity, name, head, text)
        } catch (err) {
            if (isCurrent(started, key)) {
                writing.value = null
                showNotice({ code: null, message: messageOf(err, 'ProPR could not send the vote.'), tone: 'error', settingsLink: false, newCommits: false }, inDialog)
            } else {
                drop()
            }
            return
        }
        if (!isCurrent(started, key)) return drop()
        writing.value = null
        if (!result.applied) {
            showNotice(noticeOf(result), inDialog)
            await refused(result)
            return
        }
        // The confirmed vote starts a new generation, so a read that started before it cannot replace it.
        generation += 1
        const expected = name === 'reset' ? null : name
        pending.value = result.access?.currentVote === expected ? null : { vote: expected, provider: target.identity.provider }
        if (pending.value) scheduleFollowUps()
        else stopFollowUps()
        // Without an access in the answer, ProPR could not read the pull request again after the vote. The header keeps
        // the earlier access with the pending vote and reads the access again.
        if (result.access) access.value = result.access
        else void loadAccess(true)
        if (inDialog) {
            textVote.value = null
            draft.value = ''
        }
        await options.onChanged()
    }

    /** Removes the notice, such as after the user loaded the new commits. */
    function clearNotice(): void {
        showNotice(null, false)
    }

    function reset(): void {
        sequence += 1
        generation += 1
        voteSequence += 1
        // The read that runs belongs to the previous pull request, so neither a vote nor a later read waits for it.
        reading = null
        lastReadShown = false
        access.value = null
        loading.value = false
        checking.value = false
        error.value = ''
        loadedKey = ''
        freshAt = 0
        writing.value = null
        showNotice(null, false)
        pending.value = null
        throttled.value = false
        if (throttleTimer) clearTimeout(throttleTimer)
        throttleTimer = null
        stopFollowUps()
        textVote.value = null
        draft.value = ''
    }

    // An access that no longer lets the user vote, such as after a refused token, closes the dialog of a change request,
    // and its notice moves below the header, where the reason of the access stands as well. The text stays.
    watch(canVote, (can) => {
        if (can || !textVote.value) return
        textVote.value = null
        noticeInDialog.value = false
    })

    // Another pull request or client drops the access, the notice, the pending vote and the draft of a change request,
    // because they belong to the previous pull request.
    watch(() => keyOf(options.target()), (key) => {
        if (key === loadedKey) return
        reset()
        if (key) void loadAccess()
    }, { immediate: true })

    onBeforeUnmount(() => {
        mounted = false
        if (throttleTimer) clearTimeout(throttleTimer)
        stopFollowUps()
    })

    return {
        access,
        loading,
        error,
        checking,
        provider,
        canAct,
        unlicensed,
        actionRunning,
        canVote,
        shownVote,
        votes,
        headSha,
        writing,
        notice,
        noticeInDialog,
        pending,
        pendingLabel,
        throttled,
        textVote,
        draft,
        textTooLong,
        loadAccess,
        actionOf,
        replaceAccess,
        menuOpened,
        choose,
        submitText,
        closeText,
        setDraft,
        clearNotice,
    }
}

export type UsePullRequestActions = ReturnType<typeof usePullRequestActions>
