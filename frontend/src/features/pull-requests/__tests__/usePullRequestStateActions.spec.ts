// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, ref } from 'vue'
import { usePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import { usePullRequestStateActions, type UsePullRequestStateActions } from '@/features/pull-requests/usePullRequestStateActions'
import type { PullRequestActionAccess, PullRequestActionEntry, PullRequestVoteOption } from '@/services/pullRequestActionsService'
import type { ScmProvider } from '@/services/pullRequestHubService'

const getAccess = vi.fn()
const castVote = vi.fn()
const changeState = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: (...args: unknown[]) => castVote(...args),
    changePullRequestState: (...args: unknown[]) => changeState(...args),
}))

const entry = (name: string, label: string, overrides: Partial<PullRequestActionEntry> = {}): PullRequestActionEntry =>
    ({ name, label, available: true, code: null, message: null, ...overrides })

const LABELS: Record<ScmProvider, string[]> = {
    azureDevOps: ['Complete', 'Abandon', 'Reactivate', 'Publish', 'Mark as draft'],
    github: ['Merge', 'Close', 'Reopen', 'Ready for review', 'Convert to draft'],
    gitLab: ['Merge', 'Close', 'Reopen', 'Mark as ready', 'Mark as draft'],
    forgejo: ['Merge', 'Close', 'Reopen', 'Mark as ready', 'Mark as draft'],
}

// The actions of an open pull request: a merge, a close and a conversion to a draft, no reopening and no publishing.
function openActions(provider: ScmProvider): PullRequestActionEntry[] {
    const [merge, close, reopen, ready, draft] = LABELS[provider]
    return [
        entry('merge', merge!),
        entry('close', close!),
        entry('reopen', reopen!, { available: false, code: 'state_changed', message: 'This pull request is open.' }),
        entry('ready', ready!, { available: false, code: 'state_changed', message: 'This pull request is not a draft.' }),
        entry('draft', draft!, provider === 'forgejo' ? { message: 'Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.' } : {}),
    ]
}

function access(provider: ScmProvider = 'forgejo', overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
    return {
        provider,
        token: { credentialId: 'c1', displayName: 'Work token', accountLogin: 'alice' },
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: [],
        readiness: null,
        readinessReadAt: null,
        readinessFailure: null,
        actions: openActions(provider),
        bypass: null,
        ...overrides,
    }
}

const APPROVE: PullRequestVoteOption = { name: 'approve', label: 'Approve', available: true, code: null, message: null, requiresText: false }

// The actions of a draft: a close, a publishing and no conversion to a draft.
const draftAccess = (provider: ScmProvider) => access(provider, {
    actions: openActions(provider).map((action) => {
        if (action.name === 'ready') return { ...action, available: true, code: null, message: null }
        if (action.name === 'draft') return { ...action, available: false, code: 'state_changed', message: 'This pull request is already a draft.' }
        return action
    }),
})

const closedAccess = (provider: ScmProvider = 'forgejo') => access(provider, {
    actions: openActions(provider).map((action) => (action.name === 'reopen' ? { ...action, available: true, code: null, message: null } : action)),
})
const refusal = (code: string, message: string) =>
    ({ applied: false, code, message, retryAfterSeconds: null, providerStatus: null, revision: null, state: null, blockers: null })

const mounted: VueWrapper[] = []

function setup(provider: ScmProvider = 'forgejo') {
    const clientId = ref('client-a')
    /** Whether another action on the pull request, such as a merge, runs. */
    const otherAction = ref(false)
    const identity = { provider, host: 'https://scm.example.com', repository: 'acme/shop', number: 12 }
    const onChanged = vi.fn(async () => {})
    let states!: UsePullRequestStateActions
    let replaced!: ReturnType<typeof usePullRequestActions>
    mounted.push(mount(defineComponent({
        setup() {
            const target = () => ({ clientId: clientId.value, identity })
            replaced = usePullRequestActions({ target, shownHead: () => null, onChanged: () => {}, actionRunning: () => otherAction.value })
            states = usePullRequestStateActions({ actions: replaced, target, onChanged })
            return () => null
        },
    })))
    return { states, actions: replaced, clientId, identity, onChanged, otherAction }
}

describe('usePullRequestStateActions', () => {
    beforeEach(() => {
        vi.clearAllMocks()
        getAccess.mockResolvedValue(access())
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
    })

    it('lists the actions of the access other than the merge, in the order of the access', async () => {
        const { states } = setup()
        await flushPromises()

        expect(states.shown.value).toBe(true)
        expect(states.entries.value.map((action) => action.label)).toEqual(['Close', 'Reopen', 'Mark as ready', 'Mark as draft'])
    })

    it('lists no actions for a user who did not pass the write access', async () => {
        getAccess.mockResolvedValue(access('forgejo', { code: 'action_role', message: 'Your role allows reading this pull request.' }))
        const { states } = setup()
        await flushPromises()

        expect(states.shown.value).toBe(false)
    })

    it('asks before a close on Forgejo and closes after the confirmation with the access of the answer', async () => {
        changeState.mockResolvedValue({ applied: true, outcome: 'closed', access: closedAccess(), note: null })
        const { states, actions, identity, onChanged } = setup()
        await flushPromises()

        await states.request('close')
        expect(states.question.value).toEqual({
            action: 'close',
            message: 'Close pull request #12? Forgejo closes it without merging. You can reopen it later.',
            confirmLabel: 'Close',
        })
        expect(changeState).not.toHaveBeenCalled()

        await states.confirm()

        expect(changeState).toHaveBeenCalledWith('client-a', identity, 'close')
        expect(states.question.value).toBeNull()
        expect(actions.actionOf('reopen')?.available).toBe(true)
        expect(onChanged).toHaveBeenCalledTimes(1)
    })

    it('asks before an abandonment and a conversion to a draft on Azure DevOps', async () => {
        getAccess.mockResolvedValue(access('azureDevOps'))
        const { states } = setup('azureDevOps')
        await flushPromises()

        await states.request('close')
        expect(states.question.value).toMatchObject({ message: 'Abandon pull request #12? You can reactivate it later.', confirmLabel: 'Abandon' })
        states.cancel()
        await states.request('draft')
        expect(states.question.value).toMatchObject({
            message: 'Mark pull request #12 as a draft? Azure DevOps removes all votes of the pull request.',
            confirmLabel: 'Mark as draft',
        })
        states.cancel()

        expect(states.question.value).toBeNull()
        expect(changeState).not.toHaveBeenCalled()
    })

    it('converts to a draft on GitHub and reopens without a confirmation', async () => {
        getAccess.mockResolvedValue(access('github'))
        changeState.mockResolvedValue({ applied: true, outcome: 'drafted', access: null, note: null })
        const { states, identity, onChanged } = setup('github')
        await flushPromises()

        getAccess.mockResolvedValue(closedAccess('github'))
        await states.request('draft')
        expect(states.question.value).toBeNull()
        expect(changeState).toHaveBeenLastCalledWith('client-a', identity, 'draft')
        // Without an access in the answer, the access is read again from the provider.
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
        await flushPromises()

        changeState.mockResolvedValue({ applied: true, outcome: 'reopened', access: access('github'), note: null })
        await states.request('reopen')
        expect(states.question.value).toBeNull()
        expect(changeState).toHaveBeenLastCalledWith('client-a', identity, 'reopen')
        expect(onChanged).toHaveBeenCalledTimes(2)
    })

    it('publishes a GitHub draft without a confirmation and shows the access of the answer', async () => {
        let answer!: (value: unknown) => void
        getAccess.mockResolvedValue(draftAccess('github'))
        changeState.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const { states, actions, identity, onChanged } = setup('github')
        await flushPromises()
        expect(states.entries.value.find((action) => action.name === 'ready')).toMatchObject({ label: 'Ready for review', available: true })

        const publishing = states.request('ready')
        expect(states.question.value).toBeNull()
        expect(states.runningText.value).toBe('Publishing the pull request…')
        answer({ applied: true, outcome: 'ready', access: access('github'), note: null })
        await publishing

        expect(changeState).toHaveBeenCalledWith('client-a', identity, 'ready')
        expect(states.running.value).toBeNull()
        expect(actions.actionOf('ready')?.available).toBe(false)
        expect(actions.actionOf('draft')?.available).toBe(true)
        expect(onChanged).toHaveBeenCalledTimes(1)
    })

    it('starts no action while a vote runs', async () => {
        let voted!: (value: unknown) => void
        getAccess.mockResolvedValue(access('forgejo', { votes: [APPROVE] }))
        castVote.mockReturnValueOnce(new Promise((resolve) => { voted = resolve }))
        changeState.mockResolvedValue({ applied: true, outcome: 'drafted', access: access('forgejo', { votes: [APPROVE] }), note: null })
        const { states, actions } = setup()
        await flushPromises()

        const voting = actions.choose('approve')
        await flushPromises()
        expect(actions.writing.value).toBe('approve')
        expect(states.busy.value).toBe(true)
        await states.request('draft')
        expect(changeState).not.toHaveBeenCalled()
        voted({ applied: true, outcome: 'voted', access: access('forgejo', { votes: [APPROVE], currentVote: 'approve' }), note: null })
        await voting

        expect(states.busy.value).toBe(false)
        await states.request('draft')
        expect(changeState).toHaveBeenCalledTimes(1)
    })

    it('starts no action while a merge runs', async () => {
        changeState.mockResolvedValue({ applied: true, outcome: 'drafted', access: access(), note: null })
        const { states, otherAction } = setup()
        await flushPromises()

        otherAction.value = true
        expect(states.busy.value).toBe(true)
        await states.request('draft')
        expect(changeState).not.toHaveBeenCalled()

        otherAction.value = false
        await states.request('draft')
        expect(changeState).toHaveBeenCalledTimes(1)
    })

    it('sends no unavailable action and one action at a time, and shows the progress', async () => {
        let answer!: (value: unknown) => void
        changeState.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const { states } = setup()
        await flushPromises()

        await states.request('reopen')
        expect(changeState).not.toHaveBeenCalled()

        const drafting = states.request('draft')
        expect(states.running.value).toBe('draft')
        expect(states.runningText.value).toBe('Converting the pull request to a draft…')
        await states.request('close')
        expect(states.question.value).toBeNull()
        answer({ applied: true, outcome: 'drafted', access: access(), note: null })
        await drafting

        expect(changeState).toHaveBeenCalledTimes(1)
        expect(states.running.value).toBeNull()
    })

    it('shows a refusal with the link to the settings and reads the access again', async () => {
        changeState.mockResolvedValue(refusal('token_permission', 'Forgejo refused to change the pull request with your token (HTTP 403).'))
        const { states, identity, onChanged } = setup()
        await flushPromises()

        await states.request('draft')

        expect(states.notice.value).toEqual({
            code: 'token_permission',
            message: 'Forgejo refused to change the pull request with your token (HTTP 403).',
            tone: 'error',
            settingsLink: true,
        })
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
        expect(onChanged).not.toHaveBeenCalled()
    })

    it('reads the pull request again after a state that changed meanwhile', async () => {
        changeState.mockResolvedValue(refusal('state_changed', 'This pull request is already closed.'))
        const { states, onChanged } = setup()
        await flushPromises()

        await states.request('close')
        await states.confirm()

        expect(states.notice.value).toMatchObject({ code: 'state_changed', tone: 'error', settingsLink: false })
        expect(onChanged).toHaveBeenCalledTimes(1)
    })

    it('drops the confirmation and the answer of the previous client', async () => {
        let answer!: (value: unknown) => void
        changeState.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const { states, clientId, onChanged } = setup()
        await flushPromises()
        await states.request('close')

        const closing = states.confirm()
        clientId.value = 'client-b'
        await flushPromises()
        answer(refusal('write_refused', 'Forgejo refused the change.'))
        await closing

        expect(states.running.value).toBeNull()
        expect(states.notice.value).toBeNull()
        expect(onChanged).not.toHaveBeenCalled()
    })
})
