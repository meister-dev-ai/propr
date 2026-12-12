// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import {
    getPullRequestViewState,
    getPullRequestViewThreads,
    refreshPullRequestView,
    type PullRequestViewConversation,
    type PullRequestViewState,
} from '@/services/pullRequestViewService'

/** While the page is visible, the PR view reads the state of the pull request at this interval. */
export const STATE_POLL_INTERVAL_MS = 60_000

/** The pull request and the client whose conversation the view shows. */
export interface ConversationTarget {
    clientId: string
    identity: PullRequestViewIdentity
}

export interface ConversationOptions {
    /** The pull request and client, or null while the view shows no overview. */
    target: () => ConversationTarget | null
    /** Whether the conversation is read; the view reads it once the Conversation tab has been opened. */
    enabled: () => boolean
    /** Called when the state of the pull request has changed or a refresh has read it again, so the overview is read again. */
    onChanged: () => void
}

function keyOf(target: ConversationTarget | null): string {
    if (!target) return ''
    const { provider, host, repository, number } = target.identity
    return `${target.clientId}|${provider}|${host.toLowerCase()}|${repository.toLowerCase()}|${number}`
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

/**
 * Reads the conversation of a pull request in a client and keeps it current. After a read, the state of the pull
 * request is read every minute while the page is visible, and at once when the page becomes visible again. The state
 * carries a stamp that changes with the overview, the review jobs and the conversation, so a changed stamp reads the
 * conversation again and asks the view to read the overview. A hidden page and an unmounted view read nothing.
 */
export function usePullRequestConversation(options: ConversationOptions) {
    const conversation = shallowRef<PullRequestViewConversation | null>(null)
    /** The state read together with the conversation on screen, for example to tell that the pull request has a new head commit. */
    const latestState = shallowRef<PullRequestViewState | null>(null)
    const loading = ref(false)
    const error = ref('')
    const refreshing = ref(false)
    const refreshMessage = ref('')
    /** True while ProPR refuses another refresh; the Refresh button is disabled until the wait has passed. */
    const refreshBlocked = ref(false)

    let stamp: string | null = null
    let sequence = 0
    let loadedKey = ''
    let pollTimer: ReturnType<typeof setTimeout> | null = null
    let blockTimer: ReturnType<typeof setTimeout> | null = null
    let mounted = true

    function stopPoll(): void {
        if (pollTimer) clearTimeout(pollTimer)
        pollTimer = null
    }

    function schedulePoll(): void {
        stopPoll()
        if (!mounted || document.visibilityState === 'hidden' || !options.enabled() || !options.target()) return
        pollTimer = setTimeout(() => {
            pollTimer = null
            void poll()
        }, STATE_POLL_INTERVAL_MS)
    }

    // The state is read before the threads. A change between the two reads then changes the stamp after the stamp
    // that the view keeps, so the next poll reads the conversation again and does not miss the change. The view keeps
    // the stamp only after the threads were read, so the next poll repeats a failed read of the threads.
    async function load(): Promise<void> {
        const target = options.target()
        if (!target) return
        const request = ++sequence
        stopPoll()
        loading.value = true
        error.value = ''
        try {
            const state = await getPullRequestViewState(target.clientId, target.identity)
            if (request !== sequence) return
            const result = await getPullRequestViewThreads(target.clientId, target.identity)
            if (request !== sequence) return
            stamp = state?.stamp ?? null
            conversation.value = result
            latestState.value = state
            loadedKey = keyOf(target)
            if (!result) error.value = 'ProPR does not know this pull request in this client.'
        } catch (err) {
            if (request === sequence) error.value = messageOf(err, 'The conversation of the pull request could not be loaded.')
        } finally {
            if (request === sequence) {
                loading.value = false
                schedulePoll()
            }
        }
    }

    async function poll(): Promise<void> {
        const target = options.target()
        if (!target || !mounted) return
        const request = sequence
        try {
            const state = await getPullRequestViewState(target.clientId, target.identity)
            if (request !== sequence || !mounted) return
            // A stamp that differs from the kept one, or no kept stamp after a failed read, reads the conversation again.
            if (state && state.stamp !== stamp) {
                if (stamp !== null) options.onChanged()
                void load()
                return
            }
        } catch {
            // The conversation on screen stays, and the next read follows at the interval.
        }
        if (request === sequence) schedulePoll()
    }

    function unblockAfter(seconds: number): void {
        if (blockTimer) clearTimeout(blockTimer)
        refreshBlocked.value = true
        blockTimer = setTimeout(() => {
            blockTimer = null
            refreshBlocked.value = false
            refreshMessage.value = ''
        }, seconds * 1000)
    }

    /**
     * Makes ProPR read the overview and the conversation from the provider again. ProPR accepts one refresh every
     * 10 seconds; an earlier refresh shows the seconds to wait and keeps the button disabled until then.
     */
    async function refresh(): Promise<void> {
        const target = options.target()
        if (!target || refreshing.value || refreshBlocked.value) return
        refreshing.value = true
        refreshMessage.value = ''
        try {
            const result = await refreshPullRequestView(target.clientId, target.identity)
            if (!mounted || keyOf(options.target()) !== keyOf(target)) return
            if (!result) {
                refreshMessage.value = 'ProPR does not know this pull request in this client.'
            } else if (!result.refreshed) {
                const seconds = result.retryAfterSeconds
                refreshMessage.value = `ProPR refreshed this pull request a moment ago. Refresh again in ${seconds === 1 ? '1 second' : `${seconds} seconds`}.`
                unblockAfter(seconds)
            } else {
                options.onChanged()
                if (options.enabled()) await load()
            }
        } catch (err) {
            if (mounted && keyOf(options.target()) === keyOf(target)) refreshMessage.value = messageOf(err, 'The pull request could not be refreshed.')
        } finally {
            refreshing.value = false
        }
    }

    function handleVisibilityChange(): void {
        if (document.visibilityState === 'hidden') stopPoll()
        else if (!pollTimer && !loading.value && (conversation.value || error.value)) void poll()
    }

    // Another pull request or client clears the conversation at once, so no thread of the previous one stays on screen.
    watch(() => keyOf(options.target()), (key) => {
        if (key === loadedKey) return
        sequence += 1
        stopPoll()
        conversation.value = null
        latestState.value = null
        stamp = null
        error.value = ''
        loading.value = false
        loadedKey = ''
        refreshMessage.value = ''
    })

    watch(() => [keyOf(options.target()), options.enabled()] as const, ([key, enabled]) => {
        if (key && enabled && key !== loadedKey && !loading.value) void load()
    }, { immediate: true })

    onMounted(() => document.addEventListener('visibilitychange', handleVisibilityChange))
    onBeforeUnmount(() => {
        mounted = false
        sequence += 1
        stopPoll()
        if (blockTimer) clearTimeout(blockTimer)
        document.removeEventListener('visibilitychange', handleVisibilityChange)
    })

    return { conversation, state: latestState, loading, error, refreshing, refreshMessage, refreshBlocked, load, refresh }
}
