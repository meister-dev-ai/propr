// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h, ref } from 'vue'
import PullRequestAccountMenu from '@/features/pull-requests/components/PullRequestAccountMenu.vue'
import { usePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import { usePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'
import type { PullRequestActionAccess, PullRequestActionEntry, PullRequestReadiness } from '@/services/pullRequestActionsService'

const getAccess = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: vi.fn(),
    mergePullRequest: vi.fn(),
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

interface CommentState { code?: string | null; message?: string | null; statusNote?: string | null; error?: string }

// Hosts the menu with the access for actions that ProPR answers and, once a tab has read it, the access for comments.
async function mountMenu(commentState: CommentState | null = null) {
    const loadAccess = vi.fn()
    const comments = {
        access: ref(commentState && !commentState.error
            ? { token: commentState.code ? null : access().token, code: commentState.code ?? null, message: commentState.message ?? null, statusNote: commentState.statusNote ?? null }
            : null),
        accessError: ref(commentState?.error ?? ''),
        loadAccess,
    } as unknown as UsePullRequestComments
    const Host = defineComponent({
        setup() {
            const target = () => ({ clientId: 'client-a', identity })
            const actions = usePullRequestActions({ target, shownHead: () => null, onChanged: () => {} })
            const merge = usePullRequestMerge({
                actions, target, linkedWorkItems: () => false, shownHead: () => HEAD, shownHeadRead: () => null, onChanged: () => {}, onCompleted: () => {},
            })
            return () => h(PullRequestAccountMenu, { comments, actions, merge })
        },
    })
    const wrapper = mount(Host, {
        attachTo: document.body,
        global: { stubs: { RouterLink: { props: ['to'], template: '<a :data-to="JSON.stringify(to)"><slot /></a>' } } },
    })
    mounted.push(wrapper)
    await flushPromises()
    return { wrapper, loadAccess, open: () => wrapper.get('[data-testid="pr-account"]').trigger('click') }
}

describe('PullRequestAccountMenu', () => {
    beforeEach(() => {
        vi.clearAllMocks()
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
    })

    it('shows the account in the row, and the token and what limits the user in the panel', async () => {
        const reason = 'Forgejo does not let authors approve or reject their own pull requests.'
        const statusNote = 'Forgejo has no API to resolve a conversation. Resolve it in Forgejo.'
        getAccess.mockResolvedValue(access({
            votes: [{ name: 'approve', label: 'Approve', available: false, code: 'own_pull_request', message: reason, requiresText: false }],
        }))
        const { wrapper, open } = await mountMenu({ statusNote })

        expect(wrapper.text()).toBe('alice')
        await open()

        expect(wrapper.get('[data-testid="comment-access-account"]').text()).toBe('You act as alice with the token Azure DevOps work.')
        expect(wrapper.findAll('[data-testid="pr-account-notes"] li').map((note) => note.text())).toEqual([statusNote, reason])
        expect(wrapper.find('[data-testid="comment-settings-link"]').exists()).toBe(false)
    })

    it('offers the connection of an account with the link to the settings', async () => {
        const message = 'To vote on and change pull requests, add a source control account for acme on dev.azure.com in your settings.'
        getAccess.mockResolvedValue(access({ token: null, code: 'no_covering_token', message }))
        const { wrapper, open } = await mountMenu()

        expect(wrapper.get('[data-testid="pr-account"]').text()).toBe('Connect your account')
        await open()

        expect(wrapper.get('[data-testid="comment-access-reason"]').text()).toBe(message)
        expect(JSON.parse(wrapper.get('[data-testid="comment-settings-link"]').attributes('data-to')!))
            .toEqual({ path: '/settings', query: { tab: 'scm-accounts' } })
    })

    it('asks for another account when the token belongs to the account of ProPR', async () => {
        const message = 'ProPR itself posts with the account propr-bot in Acme Corp, and your token work uses the same account.'
        getAccess.mockResolvedValue(access({ token: null, code: 'same_account_as_connection', message }))
        const { wrapper, open } = await mountMenu()

        expect(wrapper.get('[data-testid="pr-account"]').text()).toBe('Check your account')
        await open()

        expect(wrapper.get('[data-testid="comment-access-reason"]').text()).toBe(message)
        expect(wrapper.find('[data-testid="comment-settings-link"]').exists()).toBe(true)
    })

    it('shows a Client viewer the reason without the settings link', async () => {
        const message = 'Your role in Acme Corp allows reading this pull request. Voting and changing it need the role Client user.'
        getAccess.mockResolvedValue(access({ token: null, code: 'action_role', message }))
        const { wrapper, open } = await mountMenu()

        expect(wrapper.get('[data-testid="pr-account"]').text()).toBe('Read only')
        await open()

        expect(wrapper.get('[data-testid="comment-access-reason"]').text()).toBe(message)
        expect(wrapper.find('[data-testid="comment-settings-link"]').exists()).toBe(false)
    })

    it('shows the note on the approval of the author on Azure DevOps', async () => {
        const note = 'Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes.'
        getAccess.mockResolvedValue(access({
            isAuthor: true,
            votes: [{ name: 'approve', label: 'Approve', available: true, code: null, message: note, requiresText: false }],
            readiness: readiness({ authorApprovalCounts: false }),
        }))
        const { wrapper, open } = await mountMenu()
        await open()

        expect(wrapper.get('[data-testid="pr-account-notes"]').text()).toBe(note)
    })

    it('shows why the user cannot merge where the readiness does not tell it', async () => {
        const message = 'This pull request is a draft. Publish it before you merge it.'
        getAccess.mockResolvedValue(access({
            readiness: readiness({ state: 'draft', mergeability: 'blocked' }),
            actions: [mergeEntry({ available: false, code: 'state_changed', message })],
        }))
        const { wrapper, open } = await mountMenu()
        await open()

        expect(wrapper.get('[data-testid="pr-account-notes"]').text()).toBe(message)
    })

    it('leaves out a reason against the merge that the blockers name already, and the votes of a merged pull request', async () => {
        getAccess.mockResolvedValue(access({
            votes: [{ name: 'approve', label: 'Approve', available: false, code: 'state_changed', message: 'The pull request is merged, so it takes no votes.', requiresText: false }],
            readiness: readiness({ state: 'merged', mergeability: 'unknown' }),
            actions: [mergeEntry({ available: false, code: 'merge_blocked', message: 'Azure DevOps does not merge the pull request now.' })],
        }))
        const { wrapper, open } = await mountMenu()
        await open()

        expect(wrapper.find('[data-testid="pr-account-notes"]').exists()).toBe(false)
    })

    it('is left out without a license for pull request actions', async () => {
        getAccess.mockResolvedValue(access({ token: null, code: 'unlicensed', message: 'Not in the license.' }))
        const { wrapper } = await mountMenu()

        expect(wrapper.find('[data-testid="pr-account"]').exists()).toBe(false)
    })

    it('offers the check of the account again after a failure', async () => {
        getAccess.mockResolvedValue(access())
        const { wrapper, open, loadAccess } = await mountMenu({ error: 'The server is not reachable.' })

        expect(wrapper.get('[data-testid="pr-account"]').text()).toBe('Account not checked')
        await open()
        expect(wrapper.get('[data-testid="comment-access-error"]').text()).toContain('The server is not reachable.')
        await wrapper.get('[data-testid="comment-access-retry"]').trigger('click')

        expect(loadAccess).toHaveBeenCalledOnce()
    })

    it('closes on Escape and on a click outside', async () => {
        getAccess.mockResolvedValue(access())
        const { wrapper, open } = await mountMenu()
        const panel = () => wrapper.find('[data-testid="pr-account-panel"]').exists()

        await open()
        expect(panel()).toBe(true)
        document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
        await flushPromises()
        expect(panel()).toBe(false)

        await open()
        document.body.click()
        await flushPromises()
        expect(panel()).toBe(false)
    })
})
