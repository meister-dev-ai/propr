// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { offersVoteSettingsLink } from '@/features/pull-requests/pullRequestVoteRules'
import type { ConversationTarget } from '@/features/pull-requests/usePullRequestConversation'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import {
    changePullRequestState,
    type PullRequestActionEntry,
    type PullRequestActionRefusal,
    type PullRequestActionResult,
    type PullRequestStateActionName,
} from '@/services/pullRequestActionsService'
import type { ScmProvider } from '@/services/pullRequestHubService'

export interface StateActionOptions {
    /** The votes and the access of the header, whose access lists the actions and which an action replaces. */
    actions: UsePullRequestActions
    /** The pull request and client, or null while the view shows no overview. */
    target: () => ConversationTarget | null
    /** Called after an action and after a refusal that changed the state, so the view reads the pull request again. */
    onChanged: () => Promise<void> | void
}

/** The confirmation that an action asks for before ProPR sends it. */
export interface StateActionQuestion {
    action: PullRequestStateActionName
    message: string
    /** The label of the button that sends the action: the label of the provider, such as Abandon. */
    confirmLabel: string
}

/** A refusal or a failed request of an action, shown below the header. */
export interface StateActionNotice {
    code: string | null
    message: string
    /** `notice` for an action that the provider did not confirm, `error` for a refusal or a failed request. */
    tone: 'error' | 'notice'
    /** Whether the link to the Source control accounts of the settings follows the message. */
    settingsLink: boolean
}

const STATE_ACTIONS = new Set<string>(['close', 'reopen', 'ready', 'draft'])

function keyOf(target: ConversationTarget | null): string {
    if (!target) return ''
    const { provider, host, repository, number } = target.identity
    return `${target.clientId}|${provider}|${host.toLowerCase()}|${repository.toLowerCase()}|${number}`
}

function messageOf(err: unknown, fallback: string): string {
    return err instanceof Error && err.message ? err.message : fallback
}

/**
 * The confirmation of an action, or null for an action that ProPR sends at once. A close or an abandonment asks on every
 * provider. A conversion to a draft asks on Azure DevOps, which removes all votes of the pull request. Reopen and
 * Publish undo another action with one click, so they ask nothing.
 */
export function stateActionQuestion(provider: ScmProvider, entry: PullRequestActionEntry, number: number): StateActionQuestion | null {
    const action = entry.name as PullRequestStateActionName
    if (action === 'close') {
        const message = provider === 'azureDevOps'
            ? `Abandon pull request #${number}? You can reactivate it later.`
            : `Close pull request #${number}? ${providerLabel(provider)} closes it without merging. You can reopen it later.`
        return { action, message, confirmLabel: entry.label }
    }
    if (action === 'draft' && provider === 'azureDevOps') {
        return { action, message: `Mark pull request #${number} as a draft? Azure DevOps removes all votes of the pull request.`, confirmLabel: entry.label }
    }
    return null
}

/** The status line while an action runs. */
export function stateActionRunningText(provider: ScmProvider, action: PullRequestStateActionName): string {
    const azureDevOps = provider === 'azureDevOps'
    switch (action) {
        case 'close':
            return azureDevOps ? 'Abandoning the pull request…' : 'Closing the pull request…'
        case 'reopen':
            return azureDevOps ? 'Reactivating the pull request…' : 'Reopening the pull request…'
        case 'ready':
            return 'Publishing the pull request…'
        case 'draft':
            return 'Converting the pull request to a draft…'
    }
}

function noticeOf(refusal: PullRequestActionRefusal): StateActionNotice {
    return {
        code: refusal.code,
        message: refusal.message,
        tone: refusal.code === 'write_unconfirmed' ? 'notice' : 'error',
        settingsLink: offersVoteSettingsLink(refusal.code),
    }
}

/**
 * The actions of the "More actions" menu of the PR view that change the state of a pull request in a client: close or
 * abandon, reopen or reactivate, publish, and convert to a draft. One action runs at a time, and no action starts while
 * a vote or a merge runs. Another pull request or client drops the confirmation, the running action and the notice.
 */
export function usePullRequestStateActions(options: StateActionOptions) {
    const { actions } = options
    const running = ref<PullRequestStateActionName | null>(null)
    const question = ref<StateActionQuestion | null>(null)
    const notice = ref<StateActionNotice | null>(null)

    /** Another pull request or client starts a new generation, and an answer of an earlier one is dropped. */
    let generation = 0
    let mounted = true

    /** The actions of the access other than the merge, in the order of the access. */
    const entries = computed(() => (actions.access.value?.actions ?? []).filter((entry) => STATE_ACTIONS.has(entry.name)))
    /** Whether the menu lists the actions: the user passed the write access, and the provider offers them. */
    const shown = computed(() => actions.canAct.value && entries.value.length > 0)
    const runningText = computed(() => (running.value ? stateActionRunningText(actions.provider.value, running.value) : ''))
    /**
     * Whether the entries are disabled because an action, a vote or another action on the pull request, such as a merge,
     * runs. The answer of each of them replaces the access of the header, so they run one at a time.
     */
    const busy = computed(() => !!running.value || !!actions.writing.value || actions.actionRunning.value)

    function isCurrent(started: number, key: string): boolean {
        return mounted && started === generation && keyOf(options.target()) === key
    }

    /** Takes an action of the menu, or asks for its confirmation first. */
    async function request(name: string): Promise<void> {
        const target = options.target()
        const entry = entries.value.find((candidate) => candidate.name === name)
        if (!target || !shown.value || !entry?.available || busy.value) return
        const asked = stateActionQuestion(actions.provider.value, entry, target.identity.number)
        if (asked) {
            question.value = asked
            return
        }
        await run(entry.name as PullRequestStateActionName)
    }

    /** Sends the action of the confirmation. */
    async function confirm(): Promise<void> {
        const asked = question.value
        question.value = null
        if (asked) await run(asked.action)
    }

    function cancel(): void {
        question.value = null
    }

    // Applies the answer of a refused action. Every refusal can follow a change at the provider, so the access is read
    // again; a state that changed and an action that the provider did not confirm read the pull request again as well.
    async function refused(refusal: PullRequestActionRefusal): Promise<void> {
        void actions.loadAccess(true)
        if (refusal.code === 'state_changed' || refusal.code === 'write_unconfirmed') await options.onChanged()
    }

    async function run(action: PullRequestStateActionName): Promise<void> {
        const target = options.target()
        if (!target || busy.value) return
        const started = generation
        const key = keyOf(target)
        running.value = action
        notice.value = null
        let result: PullRequestActionResult
        try {
            result = await changePullRequestState(target.clientId, target.identity, action)
        } catch (err) {
            if (isCurrent(started, key)) {
                running.value = null
                notice.value = { code: null, message: messageOf(err, 'ProPR could not send the change of the pull request.'), tone: 'error', settingsLink: false }
            }
            return
        }
        if (!isCurrent(started, key)) return
        running.value = null
        if (!result.applied) {
            notice.value = noticeOf(result)
            await refused(result)
            return
        }
        // Without an access in the answer, ProPR could not read the pull request again after the action. The header keeps
        // the earlier access and reads it again.
        if (result.access) actions.replaceAccess(result.access)
        else void actions.loadAccess(true)
        await options.onChanged()
    }

    function clearNotice(): void {
        notice.value = null
    }

    watch(() => keyOf(options.target()), () => {
        generation += 1
        running.value = null
        question.value = null
        notice.value = null
    })

    onBeforeUnmount(() => {
        mounted = false
    })

    return { entries, shown, running, runningText, busy, question, notice, request, confirm, cancel, clearNotice }
}

export type UsePullRequestStateActions = ReturnType<typeof usePullRequestStateActions>
