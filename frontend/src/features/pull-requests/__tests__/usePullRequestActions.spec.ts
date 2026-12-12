// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, nextTick, ref } from 'vue'
import {
    FRESH_READ_INTERVAL_MS,
    VOTE_FOLLOW_UP_READS_MS,
    usePullRequestActions,
    type UsePullRequestActions,
} from '@/features/pull-requests/usePullRequestActions'
import type { PullRequestActionAccess, PullRequestVoteOption } from '@/services/pullRequestActionsService'

const getAccess = vi.fn()
const castVote = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: (...args: unknown[]) => castVote(...args),
}))

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }
const HEAD = 'a'.repeat(40)
const SEEN = 'c'.repeat(40)

function vote(name: string, overrides: Partial<PullRequestVoteOption> = {}): PullRequestVoteOption {
    return { name, label: name, available: true, code: null, message: null, requiresText: false, ...overrides }
}

function access(overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
    return {
        provider: 'forgejo',
        token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: [vote('approve', { label: 'Approve' }), vote('requestChanges', { label: 'Request changes', requiresText: true })],
        readiness: {
            state: 'open',
            revision: { key: HEAD, headSha: HEAD, baseSha: null, iteration: null },
            authorLogin: 'bob',
            reviewers: [],
            mergeability: 'mergeable',
            blockers: [],
            sourceIsFork: false,
            completionQueued: false,
            autoCompleteSetBy: null,
            mergeFailureMessage: null,
            authorApprovalCounts: null,
            checksState: null,
            mergeOptions: null,
        },
        readinessReadAt: null,
        readinessFailure: null,
        actions: [],
        bypass: null,
        ...overrides,
    }
}

const applied = (current: string | null) => ({ applied: true, outcome: 'voted', access: access({ currentVote: current }) })
const refusal = (code: string, message: string, extra: Record<string, unknown> = {}) =>
    ({ applied: false, code, message, retryAfterSeconds: null, providerStatus: null, revision: null, state: null, ...extra })

const mounted: VueWrapper[] = []

// Hosts the composable in a component, so its watchers and its unmount hook run as in the PR view.
function setup(shownHead: string | null = null) {
    const clientId = ref('client-a')
    const head = ref<string | null>(shownHead)
    /** Whether another action on the pull request runs, such as a merge. */
    const running = ref(false)
    const onChanged = vi.fn(async () => {})
    let actions!: UsePullRequestActions
    const wrapper = mount(defineComponent({
        setup() {
            actions = usePullRequestActions({
                target: () => ({ clientId: clientId.value, identity }),
                shownHead: () => head.value,
                onChanged,
                actionRunning: () => running.value,
            })
            return () => null
        },
    }))
    mounted.push(wrapper)
    return { actions, clientId, head, running, onChanged }
}

describe('usePullRequestActions', () => {
    beforeEach(() => {
        vi.clearAllMocks()
        getAccess.mockResolvedValue(access())
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
        vi.useRealTimers()
    })

    it('reads the access when the view opens, and again for another client', async () => {
        const { actions, clientId } = setup()
        await flushPromises()
        expect(getAccess).toHaveBeenCalledWith('client-a', identity, false)
        expect(actions.canVote.value).toBe(true)

        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        clientId.value = 'client-b'
        await nextTick()
        expect(actions.access.value).toBeNull()
        expect(getAccess).toHaveBeenLastCalledWith('client-b', identity, false)
        answer(access())
        await flushPromises()
        expect(actions.canVote.value).toBe(true)
    })

    it('offers no vote control to a user whom the access refuses', async () => {
        getAccess.mockResolvedValue(access({ code: 'action_role', message: 'Your role in Acme allows reading this pull request.' }))
        const { actions } = setup()
        await flushPromises()

        expect(actions.canVote.value).toBe(false)
        expect(actions.access.value?.readiness?.mergeability).toBe('mergeable')
    })

    it('casts a vote with the head of the shown changes and shows the vote that the answer lists', async () => {
        castVote.mockResolvedValue(applied('approve'))
        const { actions, onChanged } = setup(SEEN)
        await flushPromises()

        await actions.choose('approve')

        expect(castVote).toHaveBeenCalledWith('client-a', identity, 'approve', SEEN, null)
        expect(actions.shownVote.value).toBe('approve')
        expect(actions.pending.value).toBeNull()
        expect(onChanged).toHaveBeenCalledTimes(1)
    })

    it('casts a vote with the head of the readiness while the Changes tab shows no changes, and a reset without a head', async () => {
        castVote.mockResolvedValue(applied('approve'))
        const { actions } = setup()
        await flushPromises()
        await actions.choose('approve')
        expect(castVote).toHaveBeenLastCalledWith('client-a', identity, 'approve', HEAD, null)

        getAccess.mockResolvedValue(access({ currentVote: 'approve', votes: [vote('approve'), vote('reset', { label: 'Revoke approval' })] }))
        await actions.loadAccess()
        castVote.mockResolvedValue(applied(null))
        await actions.choose('reset')
        expect(castVote).toHaveBeenLastCalledWith('client-a', identity, 'reset', null, null)
        expect(actions.shownVote.value).toBeNull()
    })

    it('lists the reset only while the user has voted', async () => {
        getAccess.mockResolvedValue(access({ votes: [vote('approve'), vote('reset', { available: false, code: 'state_changed' })] }))
        const { actions } = setup()
        await flushPromises()
        expect(actions.votes.value.map((entry) => entry.name)).toEqual(['approve'])

        getAccess.mockResolvedValue(access({ currentVote: 'approve', votes: [vote('approve'), vote('reset')] }))
        await actions.loadAccess()
        expect(actions.votes.value.map((entry) => entry.name)).toEqual(['approve', 'reset'])
    })

    it('shows a vote that the readiness does not list yet as pending until a later read lists it', async () => {
        vi.useFakeTimers()
        castVote.mockResolvedValue(applied(null))
        const { actions } = setup()
        await flushPromises()

        await actions.choose('approve')
        expect(actions.shownVote.value).toBe('approve')
        expect(actions.pending.value).toEqual({ vote: 'approve', provider: 'forgejo' })
        expect(actions.pendingLabel.value).toBe('Sent, waiting for Forgejo')

        getAccess.mockResolvedValue(access({ currentVote: 'approve' }))
        await vi.advanceTimersByTimeAsync(VOTE_FOLLOW_UP_READS_MS[0])
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
        expect(actions.pending.value).toBeNull()
        expect(actions.shownVote.value).toBe('approve')
    })

    it('ends a pending vote after the last follow-up read with the vote that the provider lists', async () => {
        vi.useFakeTimers()
        castVote.mockResolvedValue(applied(null))
        const { actions } = setup()
        await flushPromises()

        await actions.choose('approve')
        await vi.advanceTimersByTimeAsync(VOTE_FOLLOW_UP_READS_MS[1])

        expect(actions.pending.value).toBeNull()
        expect(actions.shownVote.value).toBeNull()
    })

    it('asks for the text of a vote that requires one and sends it from the dialog', async () => {
        castVote.mockResolvedValue(applied('requestChanges'))
        const { actions } = setup()
        await flushPromises()

        await actions.choose('requestChanges')
        expect(castVote).not.toHaveBeenCalled()
        expect(actions.textVote.value?.name).toBe('requestChanges')

        await actions.submitText()
        expect(castVote).not.toHaveBeenCalled()

        actions.setDraft('Please split the change.')
        await actions.submitText()
        expect(castVote).toHaveBeenCalledWith('client-a', identity, 'requestChanges', HEAD, 'Please split the change.')
        expect(actions.textVote.value).toBeNull()
        expect(actions.draft.value).toBe('')
    })

    it('keeps the dialog with its text and shows the refusal in it', async () => {
        castVote.mockResolvedValue(refusal('write_refused', 'Forgejo refused the review (HTTP 500).'))
        const { actions } = setup()
        await flushPromises()

        await actions.choose('requestChanges')
        actions.setDraft('Please split the change.')
        await actions.submitText()

        expect(actions.textVote.value?.name).toBe('requestChanges')
        expect(actions.draft.value).toBe('Please split the change.')
        expect(actions.notice.value).toMatchObject({ code: 'write_refused', tone: 'error' })
        expect(actions.noticeInDialog.value).toBe(true)
    })

    it('answers new commits with the notice that offers to load them, and reads the access again', async () => {
        castVote.mockResolvedValue(refusal('revision_changed', 'New commits arrived.', { revision: { key: 'b', headSha: 'b'.repeat(40), baseSha: null, iteration: null } }))
        const { actions } = setup(SEEN)
        await flushPromises()

        await actions.choose('approve')

        expect(actions.notice.value).toEqual({
            code: 'revision_changed',
            message: 'The pull request has new commits. Load them and check the changes before you vote.',
            tone: 'notice',
            settingsLink: false,
            newCommits: true,
        })
        expect(actions.noticeInDialog.value).toBe(false)
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
    })

    it('offers the settings link for a refusal of the token', async () => {
        castVote.mockResolvedValue(refusal('token_permission', 'Forgejo refused to review the pull request with your token (HTTP 403).'))
        const { actions } = setup()
        await flushPromises()

        await actions.choose('approve')

        expect(actions.notice.value).toMatchObject({ code: 'token_permission', settingsLink: true, newCommits: false })
    })

    it('runs one vote at a time and waits after a limit of the provider', async () => {
        vi.useFakeTimers()
        let finish!: (value: unknown) => void
        castVote.mockReturnValueOnce(new Promise((resolve) => { finish = resolve }))
        const { actions } = setup()
        await flushPromises()

        const first = actions.choose('approve')
        expect(actions.writing.value).toBe('approve')
        await actions.choose('approve')
        expect(castVote).toHaveBeenCalledTimes(1)
        finish(refusal('throttled', 'Forgejo limits the requests of your account.', { retryAfterSeconds: 30 }))
        await first

        expect(actions.throttled.value).toBe(true)
        await actions.choose('approve')
        expect(castVote).toHaveBeenCalledTimes(1)
        await vi.advanceTimersByTimeAsync(30_000)
        expect(actions.throttled.value).toBe(false)
        expect(actions.notice.value).toBeNull()
    })

    it('reads the readiness from the provider when the menu opens, at most once in ten seconds', async () => {
        vi.useFakeTimers()
        const { actions } = setup()
        await flushPromises()

        actions.menuOpened()
        await flushPromises()
        actions.menuOpened()
        await flushPromises()
        expect(getAccess.mock.calls.filter((call) => call[2] === true)).toHaveLength(1)

        await vi.advanceTimersByTimeAsync(FRESH_READ_INTERVAL_MS)
        actions.menuOpened()
        await flushPromises()
        expect(getAccess.mock.calls.filter((call) => call[2] === true)).toHaveLength(2)
    })

    it('waits for a running read of the access and casts the vote with the head commit of that read', async () => {
        castVote.mockResolvedValue(applied('approve'))
        const { actions } = setup()
        await flushPromises()
        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        void actions.loadAccess(true)

        const voting = actions.choose('approve')
        expect(actions.writing.value).toBe('approve')
        expect(castVote).not.toHaveBeenCalled()
        const newer = 'd'.repeat(40)
        answer(access({ readiness: { ...access().readiness!, revision: { key: newer, headSha: newer, baseSha: null, iteration: null } } }))
        await voting

        expect(castVote).toHaveBeenCalledWith('client-a', identity, 'approve', newer, null)
    })

    it('casts no vote that the running read refuses, such as on a pull request merged meanwhile', async () => {
        const { actions } = setup()
        await flushPromises()
        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        void actions.loadAccess(true)

        const voting = actions.choose('approve')
        const message = 'The pull request is merged, so it takes no votes.'
        answer(access({ votes: [vote('approve', { available: false, code: 'state_changed', message })] }))
        await voting

        expect(castVote).not.toHaveBeenCalled()
        expect(actions.writing.value).toBeNull()
    })

    it('casts no vote that the access marks unavailable, such as on an Azure DevOps draft', async () => {
        const message = 'Azure DevOps disables voting while the pull request is a draft.'
        getAccess.mockResolvedValue(access({ provider: 'azureDevOps', votes: [vote('approve', { available: false, code: 'state_changed', message })] }))
        const { actions } = setup()
        await flushPromises()

        await actions.choose('approve')

        expect(castVote).not.toHaveBeenCalled()
    })

    it('drops a read that started before a confirmed vote, so the header keeps the vote', async () => {
        const { actions } = setup()
        await flushPromises()
        let answerVote!: (value: unknown) => void
        castVote.mockReturnValueOnce(new Promise((resolve) => { answerVote = resolve }))
        const voting = actions.choose('approve')
        await flushPromises()

        // The user presses Refresh while the vote runs, and the provider answers the read with the access from before it.
        let answerRead!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answerRead = resolve }))
        const refresh = actions.loadAccess(true)
        answerVote(applied('approve'))
        await voting
        answerRead(access({ currentVote: null }))
        await refresh

        expect(actions.shownVote.value).toBe('approve')
        expect(actions.access.value?.currentVote).toBe('approve')
        expect(actions.pending.value).toBeNull()
        expect(actions.loading.value).toBe(false)
    })

    it('drops the answer to a vote of an earlier visit of the pull request, which leaves the running vote alone', async () => {
        const { actions, clientId } = setup()
        await flushPromises()
        let answerFirst!: (value: unknown) => void
        castVote.mockReturnValueOnce(new Promise((resolve) => { answerFirst = resolve }))
        const first = actions.choose('approve')
        await flushPromises()

        clientId.value = 'client-b'
        await flushPromises()
        clientId.value = 'client-a'
        await flushPromises()
        let answerSecond!: (value: unknown) => void
        castVote.mockReturnValueOnce(new Promise((resolve) => { answerSecond = resolve }))
        const second = actions.choose('approve')
        await flushPromises()
        expect(actions.writing.value).toBe('approve')

        answerFirst(refusal('revision_changed', 'New commits arrived.'))
        await first
        expect(actions.writing.value).toBe('approve')
        expect(actions.notice.value).toBeNull()

        answerSecond(applied('approve'))
        await second
        expect(actions.writing.value).toBeNull()
        expect(actions.shownVote.value).toBe('approve')
    })

    it('keeps the access and reads it again when the answer to a vote carries none', async () => {
        castVote.mockResolvedValue({ applied: true, outcome: 'voted', access: null, note: null })
        const { actions, onChanged } = setup()
        await flushPromises()
        const before = actions.access.value
        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))

        await actions.choose('approve')

        expect(actions.access.value).toBe(before)
        expect(actions.shownVote.value).toBe('approve')
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
        expect(onChanged).toHaveBeenCalled()
        answer(access({ currentVote: 'approve' }))
        await flushPromises()
        expect(actions.pending.value).toBeNull()
        expect(actions.shownVote.value).toBe('approve')
    })

    it('lists the actions of the access and replaces the access with the answer to an action', async () => {
        const merge = { name: 'merge', label: 'Merge', available: true, code: null, message: null }
        getAccess.mockResolvedValue(access({ votes: [], actions: [merge] }))
        const { actions } = setup()
        await flushPromises()
        expect(actions.canAct.value).toBe(true)
        expect(actions.canVote.value).toBe(false)
        expect(actions.actionOf('merge')).toEqual(merge)
        expect(actions.actionOf('close')).toBeNull()

        // A read that started before the action is dropped, so it cannot replace the access of the answer.
        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const read = actions.loadAccess(true)
        const next = access({ votes: [], actions: [{ ...merge, available: false, code: 'state_changed', message: 'This pull request is already merged.' }] })
        actions.replaceAccess(next)
        answer(access())
        await read
        expect(actions.access.value).toBe(next)
    })

    it('reports whether a read of the access succeeded, and keeps the earlier access after a failed read', async () => {
        const { actions } = setup()
        await flushPromises()
        const before = actions.access.value

        getAccess.mockRejectedValueOnce(new Error('The provider did not answer.'))
        expect(await actions.loadAccess(true)).toBe(false)
        expect(actions.access.value).toBe(before)

        getAccess.mockResolvedValueOnce(null)
        expect(await actions.loadAccess(true)).toBe(false)

        getAccess.mockResolvedValueOnce(access())
        expect(await actions.loadAccess(true)).toBe(true)
    })

    it('reports the result of the newer read for a read whose answer the newer read replaced', async () => {
        const { actions } = setup()
        await flushPromises()
        const answers: ((value: unknown) => void)[] = []
        getAccess.mockImplementation(() => new Promise((resolve) => { answers.push(resolve) }))

        const earlier = actions.loadAccess(true)
        const newer = actions.loadAccess(true)
        answers[0]!(access())
        answers[1]!(access({ currentVote: 'approve' }))

        expect(await Promise.all([earlier, newer])).toEqual([true, true])
        expect(actions.access.value?.currentVote).toBe('approve')
    })

    it('ends the running state of a vote whose answer a confirmed action dropped', async () => {
        const { actions } = setup()
        await flushPromises()
        let answer!: (value: unknown) => void
        castVote.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))

        const voting = actions.choose('approve')
        await flushPromises()
        expect(actions.writing.value).toBe('approve')
        const merged = access({ votes: [], actions: [{ name: 'merge', label: 'Merge', available: false, code: 'state_changed', message: 'This pull request is already merged.' }] })
        actions.replaceAccess(merged)
        answer(applied('approve'))
        await voting

        expect(actions.writing.value).toBeNull()
        expect(actions.access.value).toBe(merged)
    })

    it('starts no vote while another action on the pull request runs', async () => {
        const { actions, running } = setup()
        await flushPromises()
        running.value = true

        expect(actions.actionRunning.value).toBe(true)
        await actions.choose('approve')
        expect(castVote).not.toHaveBeenCalled()

        running.value = false
        castVote.mockResolvedValue(applied('approve'))
        await actions.choose('approve')
        expect(castVote).toHaveBeenCalledTimes(1)
    })
})
