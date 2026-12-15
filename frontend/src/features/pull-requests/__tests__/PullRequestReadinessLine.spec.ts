// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import PullRequestReadinessLine from '@/features/pull-requests/components/PullRequestReadinessLine.vue'
import { usePullRequestActions, type UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import { usePullRequestMerge, type UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'
import type { PullRequestActionAccess, PullRequestActionEntry, PullRequestReadiness } from '@/services/pullRequestActionsService'

const getAccess = vi.fn()
const castVote = vi.fn()
const mergePullRequest = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: (...args: unknown[]) => castVote(...args),
    mergePullRequest: (...args: unknown[]) => mergePullRequest(...args),
}))

const HEAD = 'a'.repeat(40)
const identity = { provider: 'azureDevOps' as const, host: 'https://dev.azure.com', repository: 'repo-propr', number: 1187 }

function readiness(overrides: Partial<PullRequestReadiness> = {}): PullRequestReadiness {
    return {
        state: 'open',
        revision: { key: HEAD, headSha: HEAD, baseSha: null, iteration: null },
        authorLogin: 'andreas',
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
        ...overrides,
    }
}

function access(overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
    return {
        provider: 'azureDevOps',
        token: { credentialId: 'c1', displayName: 'Azure DevOps work', accountLogin: 'alice' },
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: [
            { name: 'approve', label: 'Approve', available: true, code: null, message: null, requiresText: false },
            { name: 'reject', label: 'Reject', available: true, code: null, message: null, requiresText: false },
        ],
        readiness: readiness(),
        readinessReadAt: '2026-12-06T10:00:00Z',
        readinessFailure: null,
        actions: [],
        bypass: null,
        ...overrides,
    }
}

function mergeEntry(overrides: Partial<PullRequestActionEntry> = {}): PullRequestActionEntry {
    return { name: 'merge', label: 'Complete', available: true, code: null, message: null, ...overrides }
}

const mounted: VueWrapper[] = []

// Hosts the votes of the PR view and the readiness line below the meta row, with the merge of the header on request.
async function mountLine(withMerge = false) {
    let actions!: UsePullRequestActions
    let merge: UsePullRequestMerge | undefined
    const Host = defineComponent({
        setup() {
            const target = () => ({ clientId: 'client-a', identity })
            actions = usePullRequestActions({ target, shownHead: () => null, onChanged: () => {} })
            if (withMerge) {
                merge = usePullRequestMerge({
                    actions,
                    target,
                    linkedWorkItems: () => false,
                    shownHead: () => HEAD,
                    shownHeadRead: () => null,
                    onChanged: () => {},
                    onCompleted: () => {},
                })
            }
            return () => h(PullRequestReadinessLine, { actions, merge })
        },
    })
    const wrapper = mount(Host, { global: { stubs: { RouterLink: { props: ['to'], template: '<a :data-to="JSON.stringify(to)"><slot /></a>' } } } })
    mounted.push(wrapper)
    await flushPromises()
    return { wrapper, actions, merge: merge! }
}

describe('PullRequestReadinessLine', () => {
    beforeEach(() => {
        vi.clearAllMocks()
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
    })

    it('states that the provider can merge the pull request, with the checks', async () => {
        getAccess.mockResolvedValue(access({ readiness: readiness({ checksState: 'success' }) }))
        const { wrapper } = await mountLine()

        expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Ready to merge')
        expect(wrapper.get('[data-testid="pr-readiness-checks"]').text()).toBe('Checks passed')
        expect(wrapper.find('[data-testid="pr-readiness-blocker"]').exists()).toBe(false)
    })

    it('lists the blockers with their status and an auto-complete that someone set at the provider', async () => {
        getAccess.mockResolvedValue(access({
            readiness: readiness({
                mergeability: 'blocked',
                blockers: [
                    { kind: 'approvals', name: 'Minimum number of reviewers', status: 'rejected' },
                    { kind: 'checks', name: 'Build propr-ci', status: 'running' },
                ],
                autoCompleteSetBy: 'Dana Ops',
                completionQueued: true,
            }),
        }))
        const { wrapper } = await mountLine()

        expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Blocked')
        expect(wrapper.findAll('[data-testid="pr-readiness-blocker"]').map((blocker) => blocker.text()))
            .toEqual(['Minimum number of reviewers (rejected)', 'Build propr-ci (running)'])
        expect(wrapper.get('[data-testid="pr-readiness-auto-complete"]').text()).toBe('Auto-complete set by Dana Ops')
        expect(wrapper.get('[data-testid="pr-readiness-completion"]').text()).toBe('Completion requested')
    })

    it('sums up the blockers by status in one chip whose panel lists every policy', async () => {
        getAccess.mockResolvedValue(access({
            readiness: readiness({
                mergeability: 'blocked',
                blockers: [
                    { kind: 'comments', name: 'Comment requirements', status: 'rejected' },
                    { kind: 'checks', name: 'Build and Test', status: 'queued' },
                    { kind: 'approvals', name: 'Minimum number of reviewers', status: 'queued' },
                    { kind: 'workItems', name: 'Work items must be linked', status: null },
                ],
            }),
        }))
        const { wrapper } = await mountLine()

        const status = wrapper.get('[data-testid="pr-readiness-status"]')
        expect(status.get('[data-testid="pr-readiness-summary"]').text()).toBe('Blocked')
        expect(status.get('[data-testid="pr-readiness-counts"]').text()).toBe('· 1 rejected, 2 queued, 1 other')
        expect(status.attributes('aria-expanded')).toBe('false')
        const details = () => (wrapper.get('[data-testid="pr-readiness-details"]').element as HTMLElement).style.display
        expect(details()).toBe('none')

        await status.trigger('click')
        expect(status.attributes('aria-expanded')).toBe('true')
        expect(details()).toBe('')
        expect(wrapper.findAll('[data-testid="pr-readiness-blocker"]').map((blocker) => blocker.text())).toEqual([
            'Comment requirements (rejected)',
            'Build and Test (queued)',
            'Minimum number of reviewers (queued)',
            'Work items must be linked',
        ])

        document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
        await flushPromises()
        expect(status.attributes('aria-expanded')).toBe('false')

        await status.trigger('click')
        document.body.click()
        await flushPromises()
        expect(status.attributes('aria-expanded')).toBe('false')
    })

    it.each([
        ['mergeable', 'No policy blocks the merge.'],
        ['conflicts', 'No policy blocks the merge besides the conflicts.'],
        ['checking', 'The provider has reported no blocker.'],
        ['unknown', 'The provider has reported no blocker.'],
    ] as const)('states for the mergeability %s without a blocker what the provider reported', async (mergeability, expected) => {
        getAccess.mockResolvedValue(access({ readiness: readiness({ mergeability }) }))
        const { wrapper } = await mountLine()

        expect(wrapper.get('[data-testid="pr-readiness-empty"]').text()).toBe(expected)
    })

    it('places the panel of the chip within the viewport', async () => {
        getAccess.mockResolvedValue(access({ readiness: readiness({ mergeability: 'blocked', blockers: [{ kind: 'approvals', name: 'Required approvals are missing', status: null }] }) }))
        const { wrapper } = await mountLine()
        const status = wrapper.get('[data-testid="pr-readiness-status"]')
        status.element.getBoundingClientRect = () => ({ left: 900, top: 40, right: 1000, bottom: 70, width: 100, height: 30, x: 900, y: 40, toJSON: () => ({}) }) as DOMRect
        const details = wrapper.get('[data-testid="pr-readiness-details"]')
        Object.defineProperty(details.element, 'offsetWidth', { configurable: true, value: 300 })
        Object.defineProperty(document.documentElement, 'clientWidth', { configurable: true, value: 1024 })
        Object.defineProperty(document.documentElement, 'clientHeight', { configurable: true, value: 768 })
        try {
            await status.trigger('click')
            await flushPromises()
            expect(details.attributes('style')).toContain('left: 700px')
            expect(details.attributes('style')).toContain('top: 76px')

            window.dispatchEvent(new Event('resize'))
            await flushPromises()
            expect(details.attributes('style')).toContain('left: 700px')
        } finally {
            delete (document.documentElement as unknown as Record<string, unknown>).clientWidth
            delete (document.documentElement as unknown as Record<string, unknown>).clientHeight
        }
    })

    it('names the checks and a requested completion in the chip when no blocker stands', async () => {
        getAccess.mockResolvedValue(access({ readiness: readiness({ checksState: 'success', completionQueued: true, autoCompleteSetBy: 'Dana Ops' }) }))
        const { wrapper } = await mountLine()

        expect(wrapper.get('[data-testid="pr-readiness-counts"]').text()).toBe('· checks passed, completion requested, auto-complete set')
    })

    it('names merge conflicts without repeating the conflict as a blocker', async () => {
        getAccess.mockResolvedValue(access({
            readiness: readiness({
                mergeability: 'conflicts',
                blockers: [
                    { kind: 'conflicts', name: 'The branch has conflicts with the target branch.', status: null },
                    { kind: 'approvals', name: 'Required approvals are missing', status: null },
                ],
            }),
        }))
        const { wrapper } = await mountLine()

        expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Merge conflicts')
        expect(wrapper.findAll('[data-testid="pr-readiness-blocker"]').map((blocker) => blocker.text())).toEqual(['Required approvals are missing'])
    })

    it('keeps the readiness without a license for pull request actions, and reports the votes and the merge as not offered', async () => {
        const message = "This installation's license does not cover pull request actions. A license that includes them is required."
        getAccess.mockResolvedValue(access({
            token: null,
            code: 'unlicensed',
            message,
            votes: [{ name: 'approve', label: 'Approve', available: false, code: 'unlicensed', message, requiresText: false }],
            actions: [mergeEntry({ available: false, code: 'unlicensed', message })],
            readiness: readiness({ checksState: 'success' }),
        }))
        const { wrapper, actions, merge } = await mountLine(true)

        expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Ready to merge')
        expect(wrapper.get('[data-testid="pr-readiness-checks"]').text()).toBe('Checks passed')
        expect(wrapper.text()).not.toContain('license')
        expect(actions.canVote.value).toBe(false)
        expect(merge.shown.value).toBe(false)
    })
    it('leaves out the line of a merged pull request without checks', async () => {
        const message = 'The pull request is merged, so it takes no votes.'
        getAccess.mockResolvedValue(access({
            votes: [{ name: 'approve', label: 'Approve', available: false, code: 'state_changed', message, requiresText: false }],
            readiness: readiness({ state: 'merged', mergeability: 'unknown' }),
        }))
        const { wrapper } = await mountLine()

        expect(wrapper.find('[data-testid="pr-readiness"]').exists()).toBe(false)
    })

    it('shows the notice of a vote on an earlier head commit with the button that loads the new commits', async () => {
        getAccess.mockResolvedValue(access())
        castVote.mockResolvedValue({
            applied: false, code: 'revision_changed', message: 'New commits arrived.', retryAfterSeconds: null, providerStatus: null,
            revision: { key: 'b', headSha: 'b'.repeat(40), baseSha: null, iteration: null }, state: null,
        })
        const { wrapper, actions } = await mountLine()

        await actions.choose('approve')
        await flushPromises()

        expect(wrapper.get('[data-testid="pr-vote-notice"]').text())
            .toContain('The pull request has new commits. Load them and check the changes before you vote.')
        await wrapper.get('[data-testid="pr-vote-load-new-commits"]').trigger('click')
        expect(wrapper.findComponent(PullRequestReadinessLine).emitted('load-new-commits')).toHaveLength(1)
    })

    it('shows a failed read of the access with Retry', async () => {
        getAccess.mockRejectedValueOnce(new Error('The client is not active.'))
        const { wrapper } = await mountLine()

        expect(wrapper.get('[data-testid="pr-readiness-error"]').text()).toContain('ProPR could not check which actions you can take on this pull request. The client is not active.')
        getAccess.mockResolvedValue(access())
        await wrapper.get('[data-testid="pr-readiness-retry"]').trigger('click')
        await flushPromises()

        expect(wrapper.find('[data-testid="pr-readiness-error"]').exists()).toBe(false)
        expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Ready to merge')
    })

    // The badge beside the title shows the draft, so the row lists the other blockers. A blocking check stands there by name.
    it('leaves out the draft and keeps the other blockers of a draft', async () => {
        getAccess.mockResolvedValue(access({
            readiness: readiness({
                state: 'draft',
                mergeability: 'blocked',
                checksState: 'pending',
                blockers: [
                    { kind: 'draft', name: 'The pull request is a draft.', status: null },
                    { kind: 'checks', name: 'Build propr-ci', status: 'running' },
                ],
            }),
            actions: [mergeEntry({ available: false, code: 'state_changed', message: 'This pull request is a draft. Publish it before you merge it.' })],
        }))
        const { wrapper } = await mountLine(true)

        expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Blocked')
        expect(wrapper.findAll('[data-testid="pr-readiness-blocker"]').map((blocker) => blocker.text())).toEqual(['Build propr-ci (running)'])
        expect(wrapper.find('[data-testid="pr-readiness-checks"]').exists()).toBe(false)
        expect(wrapper.get('[data-testid="pr-readiness-line"]').text()).not.toContain('The pull request is a draft')
    })

    it('shows the reason of an Azure DevOps completion that failed', async () => {
        getAccess.mockResolvedValue(access({ readiness: readiness({ mergeFailureMessage: 'The merge commit could not be created.' }) }))
        const { wrapper } = await mountLine(true)

        expect(wrapper.get('[data-testid="pr-readiness-merge-failure"]').text())
            .toBe('Azure DevOps could not complete the pull request: The merge commit could not be created.')
    })

    it('shows the completion that a merge requested before the readiness lists it', async () => {
        getAccess.mockResolvedValue(access({ actions: [mergeEntry()] }))
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: null, note: null })
        const { wrapper, merge } = await mountLine(true)
        expect(wrapper.find('[data-testid="pr-readiness-completion"]').exists()).toBe(false)

        await merge.open()
        await merge.submit()
        await flushPromises()

        expect(wrapper.get('[data-testid="pr-readiness-completion"]').text()).toBe('Completion requested')
    })

    it('shows the note of the last merge on the merged pull request', async () => {
        getAccess.mockResolvedValue(access({ actions: [mergeEntry()] }))
        const note = 'Azure DevOps completed the pull request but did not delete the branch feature/delivery-date.'
        mergePullRequest.mockResolvedValue({
            applied: true,
            outcome: 'merged',
            access: access({ readiness: readiness({ state: 'merged', mergeability: 'unknown' }), actions: [mergeEntry({ available: false, code: 'state_changed' })] }),
            note,
        })
        const { wrapper, merge } = await mountLine(true)

        await merge.open()
        await merge.submit()
        await flushPromises()

        expect(wrapper.get('[data-testid="pr-merge-note"]').text()).toBe(note)
        expect(wrapper.find('[data-testid="pr-readiness-summary"]').exists()).toBe(false)
    })

    it('shows the note of the last merge also when the read of the access after the merge fails', async () => {
        getAccess.mockResolvedValue(access({ actions: [mergeEntry()] }))
        const note = 'GitHub merged the pull request but did not delete the branch feature/delivery-date (HTTP 403).'
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note })
        const { wrapper, merge } = await mountLine(true)
        await merge.open()

        getAccess.mockRejectedValue(new Error('The provider did not answer.'))
        await merge.submit()
        await flushPromises()

        expect(wrapper.get('[data-testid="pr-readiness-error"]').text()).toContain('ProPR could not check which actions you can take on this pull request.')
        expect(wrapper.get('[data-testid="pr-merge-note"]').text()).toBe(note)
    })
})
