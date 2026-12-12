// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, nextTick, ref } from 'vue'
import { STATE_POLL_INTERVAL_MS } from '@/features/pull-requests/usePullRequestConversation'
import { usePullRequestActions, type UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import { COMPLETION_POLL_MS, usePullRequestMerge, type UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'
import type { PullRequestActionAccess, PullRequestActionEntry, PullRequestReadiness } from '@/services/pullRequestActionsService'

const getAccess = vi.fn()
const castVote = vi.fn()
const mergePullRequest = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: (...args: unknown[]) => castVote(...args),
    mergePullRequest: (...args: unknown[]) => mergePullRequest(...args),
}))

const identity = { provider: 'azureDevOps' as const, host: 'https://dev.azure.com', repository: 'repo-propr', number: 1201 }
const HEAD = 'a'.repeat(40)
const NEWER = 'b'.repeat(40)
const revision = (headSha: string) => ({ key: `rev-${headSha.slice(0, 1)}`, headSha, baseSha: null, iteration: null })
const pushed = () => access({ readiness: readiness({ revision: revision(NEWER) }) })

function mergeEntry(overrides: Partial<PullRequestActionEntry> = {}): PullRequestActionEntry {
    return { name: 'merge', label: 'Complete', available: true, code: null, message: null, ...overrides }
}

function readiness(overrides: Partial<PullRequestReadiness> = {}): PullRequestReadiness {
    return {
        state: 'open',
        revision: { key: 'rev-2', headSha: HEAD, baseSha: null, iteration: 2 },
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
        mergeOptions: {
            strategies: [
                { name: 'noFastForward', label: 'Merge (no fast forward)' },
                { name: 'squash', label: 'Squash commit' },
            ],
            defaultStrategy: 'squash',
            squash: null,
            deleteSourceBranch: { available: true, default: true, fixed: false },
            takesMessage: true,
            transitionWorkItems: true,
            note: null,
        },
        ...overrides,
    }
}

// The access of alice to a pull request on Azure DevOps that she can complete.
function access(overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
    return {
        provider: 'azureDevOps',
        token: { credentialId: 'c1', displayName: 'Azure DevOps work', accountLogin: 'alice' },
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: [{ name: 'approve', label: 'Approve', available: true, code: null, message: null, requiresText: false }],
        readiness: readiness(),
        readinessReadAt: null,
        readinessFailure: null,
        actions: [mergeEntry(), { name: 'close', label: 'Abandon', available: true, code: null, message: null }],
        bypass: { available: false, code: 'no_blocking_policy', message: 'No branch policy blocks the completion, so it needs no bypass.' },
        ...overrides,
    }
}

const queued = () => access({ readiness: readiness({ completionQueued: true }), actions: [mergeEntry({ available: false, code: 'completion_queued', message: 'The completion is queued.' })] })
const merged = () => access({ readiness: readiness({ state: 'merged', mergeability: 'unknown' }), actions: [mergeEntry({ available: false, code: 'state_changed', message: 'This pull request is already merged.' })] })
const refusal = (code: string, message: string, extra: Record<string, unknown> = {}) =>
    ({ applied: false, code, message, retryAfterSeconds: null, providerStatus: null, revision: null, state: null, blockers: null, ...extra })

const mounted: VueWrapper[] = []

// Hosts the votes and the merge in a component, so their watchers and unmount hooks run as in the PR view.
function setup() {
    const clientId = ref('client-a')
    const linked = ref(true)
    /** Whether a change of the state of the pull request, such as a close, runs. */
    const stateChanging = ref(false)
    /** The head commit that the view shows. */
    const shownHead = ref<string | null>(HEAD)
    /** The running reads of the view that change the head commit that the view shows. */
    const shownHeadRead = ref<Promise<void> | null>(null)
    const onChanged = vi.fn(async () => {})
    const onCompleted = vi.fn(async () => {})
    let actions!: UsePullRequestActions
    let merge!: UsePullRequestMerge
    const wrapper = mount(defineComponent({
        setup() {
            const target = () => ({ clientId: clientId.value, identity })
            actions = usePullRequestActions({ target, shownHead: () => null, onChanged: () => {} })
            merge = usePullRequestMerge({
                actions,
                target,
                linkedWorkItems: () => linked.value,
                shownHead: () => shownHead.value,
                shownHeadRead: () => shownHeadRead.value,
                onChanged,
                onCompleted,
                stateChanging: () => stateChanging.value,
            })
            return () => null
        },
    }))
    mounted.push(wrapper)
    return { actions, merge, clientId, shownHead, shownHeadRead, stateChanging, onChanged, onCompleted }
}

async function opened() {
    const context = setup()
    await flushPromises()
    await context.merge.open()
    return context
}

describe('usePullRequestMerge', () => {
    beforeEach(() => {
        vi.clearAllMocks()
        getAccess.mockResolvedValue(access())
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
        vi.useRealTimers()
    })

    it('reads the readiness from the provider when the dialog opens and starts with the defaults of the repository', async () => {
        const { merge } = setup()
        await flushPromises()
        expect(merge.shown.value).toBe(true)

        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const opening = merge.open()
        expect(merge.isOpen.value).toBe(true)
        expect(merge.preparing.value).toBe(true)
        expect(merge.headSha.value).toBeNull()
        expect(merge.canSubmit.value).toBe(false)
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
        answer(access())
        await opening

        expect(merge.preparing.value).toBe(false)
        expect(merge.headSha.value).toBe(HEAD)
        expect(merge.canSubmit.value).toBe(true)
        expect(merge.form.value).toEqual({
            strategy: 'squash', squash: false, deleteSourceBranch: true, message: '', transitionWorkItems: false, bypass: false, bypassReason: '',
        })
    })

    it('completes with the head commit of the readiness and the choices, closes the dialog and reads the view again', async () => {
        const note = 'GitHub merged the pull request but did not delete the branch feature/x (HTTP 403).'
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: merged(), note })
        const { actions, merge, onChanged } = await opened()
        merge.form.value!.transitionWorkItems = true

        await merge.submit()

        expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, {
            headSha: HEAD, strategy: 'squash', deleteSourceBranch: true, transitionWorkItems: true,
        })
        expect(merge.isOpen.value).toBe(false)
        expect(merge.note.value).toBe(note)
        expect(actions.access.value?.readiness?.state).toBe('merged')
        expect(merge.shown.value).toBe(false)
        expect(onChanged).toHaveBeenCalledTimes(1)
    })

    it('keeps the access and reads it again when the answer to a merge carries none', async () => {
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note: null })
        const { actions, merge, onChanged } = await opened()
        const before = actions.access.value
        getAccess.mockClear()
        let answer!: (value: unknown) => void
        getAccess.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))

        await merge.submit()

        expect(merge.isOpen.value).toBe(false)
        expect(actions.access.value).toBe(before)
        expect(getAccess).toHaveBeenCalledWith('client-a', identity, true)
        expect(onChanged).toHaveBeenCalledTimes(1)
        answer(merged())
        await flushPromises()
        expect(actions.access.value?.readiness?.state).toBe('merged')
        expect(merge.shown.value).toBe(false)
    })

    it('keeps the dialog and its choices open after new commits, and merges the loaded head after the next opening', async () => {
        mergePullRequest.mockResolvedValueOnce(refusal('revision_changed', 'New commits arrived.', { revision: revision(NEWER) }))
        const { merge, shownHead } = await opened()
        merge.form.value!.strategy = 'noFastForward'
        merge.form.value!.message = 'Ship the vote menu'
        getAccess.mockResolvedValue(pushed())

        await merge.submit()
        await flushPromises()

        expect(mergePullRequest).toHaveBeenLastCalledWith('client-a', identity, expect.objectContaining({ headSha: HEAD }))
        expect(merge.isOpen.value).toBe(true)
        expect(merge.notice.value).toMatchObject({
            code: 'revision_changed',
            message: 'The pull request has new commits. Load them and check the changes before you merge.',
            newCommits: true,
            tone: 'notice',
        })
        expect(merge.headSha.value).toBe(HEAD)
        expect(merge.canSubmit.value).toBe(false)
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)

        // The user loads the new commits, so the overview shows the new head, and opens the dialog again.
        merge.close()
        shownHead.value = NEWER
        mergePullRequest.mockResolvedValueOnce({ applied: true, outcome: 'merged', access: merged(), note: null })
        await merge.open()
        expect(merge.notice.value).toBeNull()
        expect(merge.headSha.value).toBe(NEWER)
        expect(merge.form.value).toMatchObject({ strategy: 'noFastForward', message: 'Ship the vote menu' })
        expect(merge.canSubmit.value).toBe(true)
        await merge.submit()
        expect(mergePullRequest).toHaveBeenLastCalledWith('client-a', identity, expect.objectContaining({ headSha: NEWER, strategy: 'noFastForward' }))
    })

    it('keeps the head that the dialog read when a later read brings another head, and merges the new head only after the next opening', async () => {
        const { actions, merge, shownHead } = await opened()
        expect(merge.canSubmit.value).toBe(true)

        // A read in the background, such as a follow-up read of a vote, brings a new head commit.
        getAccess.mockResolvedValue(pushed())
        await actions.loadAccess(true)
        await nextTick()

        expect(merge.headSha.value).toBe(HEAD)
        expect(merge.notice.value).toMatchObject({ code: 'revision_changed', newCommits: true })
        expect(merge.canSubmit.value).toBe(false)
        await merge.submit()
        expect(mergePullRequest).not.toHaveBeenCalled()

        merge.close()
        shownHead.value = NEWER
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: merged(), note: null })
        await merge.open()
        expect(merge.canSubmit.value).toBe(true)
        await merge.submit()
        expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, expect.objectContaining({ headSha: NEWER }))
    })

    it('offers to load new commits when the fresh read brings another head than the overview that the view shows', async () => {
        const { merge, shownHead } = setup()
        await flushPromises()
        getAccess.mockResolvedValue(pushed())

        await merge.open()

        expect(merge.headSha.value).toBe(NEWER)
        expect(merge.notice.value).toMatchObject({ code: 'revision_changed', newCommits: true })
        expect(merge.canSubmit.value).toBe(false)

        merge.close()
        shownHead.value = NEWER
        await merge.open()
        expect(merge.notice.value).toBeNull()
        expect(merge.canSubmit.value).toBe(true)
    })

    it('compares the head commits after the running reads of the view', async () => {
        const { merge, shownHead, shownHeadRead } = setup()
        await flushPromises()
        getAccess.mockResolvedValue(pushed())
        let readsEnded!: () => void
        shownHeadRead.value = new Promise((resolve) => { readsEnded = resolve })

        const opening = merge.open()
        await flushPromises()
        expect(merge.preparing.value).toBe(true)
        expect(merge.notice.value).toBeNull()
        expect(merge.canSubmit.value).toBe(false)

        shownHead.value = NEWER
        readsEnded()
        await opening
        expect(merge.preparing.value).toBe(false)
        expect(merge.notice.value).toBeNull()
        expect(merge.headSha.value).toBe(NEWER)
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: merged(), note: null })
        await merge.submit()
        expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, expect.objectContaining({ headSha: NEWER }))
    })

    it('shows the notice of new commits when the view still shows another head commit after its reads', async () => {
        const { merge, shownHeadRead } = setup()
        await flushPromises()
        getAccess.mockResolvedValue(pushed())
        shownHeadRead.value = Promise.resolve()

        await merge.open()

        expect(merge.headSha.value).toBe(NEWER)
        expect(merge.notice.value).toMatchObject({ code: 'revision_changed', newCommits: true })
        expect(merge.canSubmit.value).toBe(false)
    })

    it('shows the failure of the opening read in the dialog and offers the merge only after a read that succeeds', async () => {
        const { merge } = setup()
        await flushPromises()
        getAccess.mockRejectedValueOnce(new Error('The provider did not answer.'))

        await merge.open()

        expect(merge.preparing.value).toBe(false)
        expect(merge.notice.value).toMatchObject({
            tone: 'error',
            message: 'ProPR could not check which actions you can take on this pull request. The provider did not answer.',
        })
        expect(merge.headSha.value).toBeNull()
        expect(merge.canSubmit.value).toBe(false)

        merge.close()
        await merge.open()
        expect(merge.notice.value).toBeNull()
        expect(merge.canSubmit.value).toBe(true)
    })

    it('lets the read of an earlier opening end neither the preparation nor the head of a later opening', async () => {
        const { merge } = setup()
        await flushPromises()
        const answers: ((value: unknown) => void)[] = []
        getAccess.mockImplementation(() => new Promise((resolve) => { answers.push(resolve) }))

        const first = merge.open()
        merge.close()
        const second = merge.open()
        answers[0]!(access())
        await flushPromises()
        expect(merge.preparing.value).toBe(true)
        expect(merge.headSha.value).toBeNull()
        expect(merge.canSubmit.value).toBe(false)

        answers[1]!(pushed())
        await Promise.all([first, second])
        expect(merge.preparing.value).toBe(false)
        expect(merge.headSha.value).toBe(NEWER)
    })

    it('keeps the choices while a read brings no merge options, and keeps them for the options of the next read', async () => {
        const { actions, merge } = await opened()
        merge.form.value!.strategy = 'noFastForward'
        merge.form.value!.deleteSourceBranch = false

        getAccess.mockResolvedValue(access({ readiness: null, readinessFailure: 'failed' }))
        await actions.loadAccess(true)
        await nextTick()
        expect(merge.form.value).toMatchObject({ strategy: 'noFastForward', deleteSourceBranch: false })

        getAccess.mockResolvedValue(access())
        await actions.loadAccess(true)
        await nextTick()
        expect(merge.form.value).toMatchObject({ strategy: 'noFastForward', deleteSourceBranch: false })
    })

    it('opens no dialog while a vote runs', async () => {
        let answer!: (value: unknown) => void
        castVote.mockReturnValue(new Promise((resolve) => { answer = resolve }))
        const { actions, merge } = setup()
        await flushPromises()

        const voting = actions.choose('approve')
        await flushPromises()
        expect(merge.blocked.value).toBe(true)
        await merge.open()
        expect(merge.isOpen.value).toBe(false)

        answer({ applied: true, outcome: 'voted', access: access({ currentVote: 'approve' }) })
        await voting
        expect(merge.blocked.value).toBe(false)
    })

    it('opens no dialog and sends no merge while a change of the state runs', async () => {
        const { merge, stateChanging } = setup()
        await flushPromises()

        stateChanging.value = true
        expect(merge.blocked.value).toBe(true)
        await merge.open()
        expect(merge.isOpen.value).toBe(false)

        stateChanging.value = false
        await merge.open()
        expect(merge.canSubmit.value).toBe(true)
        stateChanging.value = true
        expect(merge.canSubmit.value).toBe(false)
        await merge.submit()
        expect(mergePullRequest).not.toHaveBeenCalled()
    })

    it('shows the blockers of a refused merge in the open dialog', async () => {
        mergePullRequest.mockResolvedValue(refusal('merge_blocked', 'Azure DevOps refused the completion because of the branch policies.', {
            blockers: [{ kind: 'policy', name: 'Minimum number of reviewers', status: 'rejected' }, { kind: 'checks', name: 'Build propr-ci', status: 'running' }],
        }))
        const { merge } = await opened()

        await merge.submit()

        expect(merge.isOpen.value).toBe(true)
        expect(merge.notice.value).toMatchObject({
            code: 'merge_blocked',
            tone: 'error',
            blockers: ['Minimum number of reviewers (rejected)', 'Build propr-ci (running)'],
        })
    })

    it('shows a refusal with the link to the settings and a failed request inside the open dialog', async () => {
        mergePullRequest.mockResolvedValueOnce(refusal('token_permission', 'Azure DevOps refused the completion with your token (HTTP 403).'))
        const { merge } = await opened()
        await merge.submit()
        expect(merge.notice.value).toMatchObject({ code: 'token_permission', settingsLink: true, tone: 'error' })

        mergePullRequest.mockRejectedValueOnce(new Error('The request is not valid.'))
        await merge.submit()
        expect(merge.isOpen.value).toBe(true)
        expect(merge.notice.value).toMatchObject({ code: null, message: 'The request is not valid.' })
    })

    it('reads the view again after a refusal for a state that changed', async () => {
        mergePullRequest.mockResolvedValue(refusal('state_changed', 'This pull request is already merged.', { state: 'merged' }))
        const { merge, onChanged } = await opened()

        await merge.submit()

        expect(merge.isOpen.value).toBe(true)
        expect(onChanged).toHaveBeenCalledTimes(1)
    })

    it('keeps the merge disabled for the wait of a throttled merge, also after the dialog opens again', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue(refusal('throttled', 'Azure DevOps limited the requests of your account.', { retryAfterSeconds: 30 }))
        const { merge } = await opened()

        await merge.submit()
        expect(merge.notice.value).toMatchObject({ code: 'throttled' })
        expect(merge.canSubmit.value).toBe(false)

        merge.close()
        await merge.open()
        expect(merge.notice.value).toMatchObject({ code: 'throttled' })
        expect(merge.canSubmit.value).toBe(false)
        await vi.advanceTimersByTimeAsync(29_000)
        expect(merge.canSubmit.value).toBe(false)

        await vi.advanceTimersByTimeAsync(1_000)
        expect(merge.notice.value).toBeNull()
        expect(merge.canSubmit.value).toBe(true)
    })

    it('ends the wait of a throttled merge for another client and when the view unmounts', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue(refusal('throttled', 'Azure DevOps limited the requests of your account.', { retryAfterSeconds: 30 }))
        const { merge, clientId } = await opened()
        await merge.submit()
        expect(merge.throttled.value).toBe(true)

        clientId.value = 'client-b'
        await nextTick()
        expect(merge.throttled.value).toBe(false)
        expect(vi.getTimerCount()).toBe(0)

        await merge.open()
        await merge.submit()
        expect(merge.throttled.value).toBe(true)
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
        expect(vi.getTimerCount()).toBe(0)
    })

    it('shows the notice of new commits that arrived while the merge ran, after a failed request and after a refusal', async () => {
        let fail!: (reason: unknown) => void
        mergePullRequest.mockReturnValueOnce(new Promise((_, reject) => { fail = reject }))
        const { actions, merge, shownHead } = await opened()

        const failing = merge.submit()
        shownHead.value = NEWER
        await nextTick()
        fail(new Error('The request is not valid.'))
        await failing
        expect(merge.notice.value).toMatchObject({ code: 'revision_changed', newCommits: true })
        expect(merge.canSubmit.value).toBe(false)

        merge.close()
        shownHead.value = HEAD
        await merge.open()
        let answer!: (value: unknown) => void
        mergePullRequest.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const refused = merge.submit()
        getAccess.mockResolvedValue(pushed())
        await actions.loadAccess(true)
        await nextTick()
        answer(refusal('merge_blocked', 'Azure DevOps refused the completion because of the branch policies.'))
        await refused
        expect(merge.notice.value).toMatchObject({ code: 'revision_changed', newCommits: true })
        expect(merge.canSubmit.value).toBe(false)
        expect(mergePullRequest).toHaveBeenCalledTimes(2)
    })

    it('needs a reason for a checked bypass and sends it with the completion', async () => {
        getAccess.mockResolvedValue(access({
            readiness: readiness({ mergeability: 'blocked', blockers: [{ kind: 'policy', name: 'Minimum number of reviewers', status: 'rejected' }] }),
            bypass: { available: true, code: null, message: null },
        }))
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: merged(), note: null })
        const { merge } = await opened()

        merge.form.value!.bypass = true
        expect(merge.canSubmit.value).toBe(false)
        merge.form.value!.bypassReason = '  The release needs the fix today.  '
        expect(merge.canSubmit.value).toBe(true)
        await merge.submit()

        expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, expect.objectContaining({
            bypassPolicies: true, bypassReason: 'The release needs the fix today.',
        }))
    })

    it('reads the access every five seconds after a queued completion until the pull request is merged', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: queued(), note: null })
        const { merge, onChanged, onCompleted } = await opened()

        getAccess.mockClear()
        getAccess.mockResolvedValueOnce(queued()).mockResolvedValueOnce(merged())
        await merge.submit()
        expect(merge.isOpen.value).toBe(false)
        expect(merge.completionRequested.value).toBe(true)
        expect(onChanged).toHaveBeenCalledTimes(1)

        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS)
        expect(getAccess).toHaveBeenCalledTimes(1)
        expect(getAccess).toHaveBeenLastCalledWith('client-a', identity, true)
        expect(merge.completionRequested.value).toBe(true)

        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS)
        expect(getAccess).toHaveBeenCalledTimes(2)
        expect(merge.completionRequested.value).toBe(false)
        expect(onChanged).toHaveBeenCalledTimes(1)
        expect(onCompleted).toHaveBeenCalledTimes(1)

        await vi.advanceTimersByTimeAsync(STATE_POLL_INTERVAL_MS * 2)
        expect(getAccess).toHaveBeenCalledTimes(2)
    })

    it('keeps reading a queued completion after failed reads, also when the answer to the merge carries no access', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: null, note: null })
        const { merge, onCompleted } = await opened()
        getAccess.mockClear()
        getAccess.mockRejectedValueOnce(new Error('timeout')).mockRejectedValueOnce(new Error('timeout')).mockResolvedValueOnce(merged())

        await merge.submit()
        await flushPromises()
        expect(merge.completionRequested.value).toBe(true)

        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS)
        expect(getAccess).toHaveBeenCalledTimes(2)
        expect(merge.completionRequested.value).toBe(true)
        expect(onCompleted).not.toHaveBeenCalled()

        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS)
        expect(getAccess).toHaveBeenCalledTimes(3)
        expect(merge.completionRequested.value).toBe(false)
        expect(onCompleted).toHaveBeenCalledTimes(1)
    })

    it('reads a queued completion at the interval of the state poll after the first minute', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: queued(), note: null })
        const { merge } = await opened()
        getAccess.mockClear()
        getAccess.mockResolvedValue(queued())
        await merge.submit()

        await vi.advanceTimersByTimeAsync(60_000)
        expect(getAccess).toHaveBeenCalledTimes(12)
        await vi.advanceTimersByTimeAsync(STATE_POLL_INTERVAL_MS - 1)
        expect(getAccess).toHaveBeenCalledTimes(12)
        await vi.advanceTimersByTimeAsync(1)
        expect(getAccess).toHaveBeenCalledTimes(13)
        expect(merge.completionRequested.value).toBe(true)
    })

    it('ends a queued completion that failed, and the readiness keeps the message of the provider', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: queued(), note: null })
        const { actions, merge } = await opened()
        getAccess.mockClear()
        getAccess.mockResolvedValue(access({ readiness: readiness({ mergeFailureMessage: 'The merge failed because of a conflict in src/cart.ts.' }) }))
        await merge.submit()

        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS)
        expect(merge.completionRequested.value).toBe(false)
        expect(actions.access.value?.readiness?.mergeFailureMessage).toBe('The merge failed because of a conflict in src/cart.ts.')
        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS * 4)
        expect(getAccess).toHaveBeenCalledTimes(1)
    })

    it('drops the dialog, its choices and a queued completion for another client', async () => {
        vi.useFakeTimers()
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: queued(), note: 'A note.' })
        const { merge, clientId } = await opened()
        await merge.submit()
        expect(merge.completionRequested.value).toBe(true)

        getAccess.mockClear()
        getAccess.mockResolvedValue(access())
        clientId.value = 'client-b'
        await nextTick()
        expect(merge.completionRequested.value).toBe(false)
        expect(merge.note.value).toBeNull()
        expect(merge.form.value).toBeNull()

        await vi.advanceTimersByTimeAsync(COMPLETION_POLL_MS * 3)
        expect(getAccess.mock.calls.every(([client]) => client === 'client-b')).toBe(true)
        expect(getAccess).toHaveBeenCalledTimes(1)
    })

    it('names the reason against a merge for the readiness line unless the line shows it through its other parts', async () => {
        const draft = 'This pull request is a draft. Publish it before you merge it.'
        getAccess.mockResolvedValue(access({ actions: [mergeEntry({ available: false, code: 'state_changed', message: draft })] }))
        const first = setup()
        await flushPromises()
        expect(first.merge.available.value).toBe(false)
        expect(first.merge.lineReason.value).toBe(draft)

        getAccess.mockResolvedValue(access({ actions: [mergeEntry({ available: false, code: 'merge_blocked', message: 'Azure DevOps does not merge the pull request now.' })] }))
        const second = setup()
        await flushPromises()
        expect(second.merge.lineReason.value).toBeNull()
    })

    it('offers no merge to a user whom the access refuses', async () => {
        getAccess.mockResolvedValue(access({ code: 'action_role', message: 'Your role in Acme allows reading this pull request.' }))
        const { merge } = setup()
        await flushPromises()

        expect(merge.shown.value).toBe(false)
        await merge.open()
        expect(merge.isOpen.value).toBe(false)
    })
})
