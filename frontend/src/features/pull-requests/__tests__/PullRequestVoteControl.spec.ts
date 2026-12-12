// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { DOMWrapper, flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import PullRequestVoteControl from '@/features/pull-requests/components/PullRequestVoteControl.vue'
import { usePullRequestActions, type UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { PullRequestActionAccess, PullRequestVoteOption } from '@/services/pullRequestActionsService'
import type { ScmProvider } from '@/services/pullRequestHubService'

const getAccess = vi.fn()
const castVote = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: (...args: unknown[]) => castVote(...args),
}))

const HEAD = 'a'.repeat(40)
const AUTHOR_NOTE = 'Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes.'

function vote(name: string, label: string, overrides: Partial<PullRequestVoteOption> = {}): PullRequestVoteOption {
    return { name, label, available: true, code: null, message: null, requiresText: false, ...overrides }
}

const VOTES: Record<ScmProvider, PullRequestVoteOption[]> = {
    azureDevOps: [
        vote('approve', 'Approve'),
        vote('approveWithSuggestions', 'Approve with suggestions'),
        vote('waitForAuthor', 'Wait for author'),
        vote('reject', 'Reject'),
        vote('reset', 'Reset feedback'),
    ],
    github: [vote('approve', 'Approve'), vote('requestChanges', 'Request changes', { requiresText: true })],
    gitLab: [vote('approve', 'Approve'), vote('requestChanges', 'Request changes'), vote('reset', 'Revoke approval')],
    forgejo: [vote('approve', 'Approve'), vote('requestChanges', 'Request changes', { requiresText: true })],
}

function access(provider: ScmProvider, overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
    return {
        provider,
        token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: VOTES[provider],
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

const applied = (provider: ScmProvider, current: string | null) => ({ applied: true, outcome: 'voted', access: access(provider, { currentVote: current }) })

const mounted: VueWrapper[] = []

// Hosts the votes of the PR view and the vote control of the header for a pull request of the provider.
async function mountControl(provider: ScmProvider) {
    let actions!: UsePullRequestActions
    const identity = { provider, host: 'https://git.example.com', repository: '7', number: 42 }
    const Host = defineComponent({
        setup() {
            actions = usePullRequestActions({ target: () => ({ clientId: 'client-a', identity }), shownHead: () => null, onChanged: () => {} })
            return () => h(PullRequestVoteControl, { actions, number: 42 })
        },
    })
    const wrapper = mount(Host, { attachTo: document.body })
    mounted.push(wrapper)
    await flushPromises()
    return { wrapper, actions }
}

async function openMenu(wrapper: VueWrapper) {
    await wrapper.get('[data-testid="pr-vote-menu-toggle"]').trigger('click')
    await flushPromises()
    return wrapper.findAll('[data-testid="pr-vote-choice"]')
}

function dialog(): DOMWrapper<Element> | null {
    const element = document.body.querySelector('[data-testid="pr-change-request-dialog"]')
    return element ? new DOMWrapper(element) : null
}

describe('PullRequestVoteControl', () => {
    beforeEach(() => {
        vi.clearAllMocks()
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
    })

    it('lists the votes of Azure DevOps in the order of the provider, with the account and the token', async () => {
        getAccess.mockResolvedValue(access('azureDevOps', { token: { credentialId: 'c1', displayName: 'Azure DevOps work', accountLogin: 'alice' } }))
        const { wrapper } = await mountControl('azureDevOps')

        expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approve')
        const choices = await openMenu(wrapper)

        expect(choices.map((choice) => choice.text())).toEqual(['Approve', 'Approve with suggestions', 'Wait for author', 'Reject'])
        expect(wrapper.get('[data-testid="pr-vote-account"]').text()).toBe('Voting as alice with the token Azure DevOps work.')
        expect(getAccess).toHaveBeenLastCalledWith('client-a', expect.objectContaining({ provider: 'azureDevOps' }), true)
    })

    it('marks the current vote and ends the menu with the reset of the provider', async () => {
        getAccess.mockResolvedValue(access('azureDevOps', { currentVote: 'approveWithSuggestions' }))
        const { wrapper } = await mountControl('azureDevOps')

        expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approved with suggestions')
        const choices = await openMenu(wrapper)

        expect(choices.map((choice) => choice.attributes('data-vote'))).toEqual(['approve', 'approveWithSuggestions', 'waitForAuthor', 'reject', 'reset'])
        expect(choices[1]!.attributes('aria-pressed')).toBe('true')
        expect(choices[1]!.get('[data-testid="pr-vote-current"]').text()).toBe('Your vote')
        expect(choices[0]!.attributes('aria-pressed')).toBe('false')
    })

    it('casts a vote of the menu without a confirmation and shows it on the button', async () => {
        getAccess.mockResolvedValue(access('azureDevOps'))
        castVote.mockResolvedValue(applied('azureDevOps', 'approveWithSuggestions'))
        const { wrapper } = await mountControl('azureDevOps')

        const choices = await openMenu(wrapper)
        await choices[1]!.trigger('click')
        await flushPromises()

        expect(castVote).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'azureDevOps' }), 'approveWithSuggestions', HEAD, null)
        expect(wrapper.find('[data-testid="pr-vote-menu"]').exists()).toBe(false)
        expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approved with suggestions')
    })

    it('approves from the main part of the button while the user has not voted', async () => {
        getAccess.mockResolvedValue(access('gitLab'))
        castVote.mockResolvedValue(applied('gitLab', 'approve'))
        const { wrapper } = await mountControl('gitLab')

        await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
        await flushPromises()

        expect(castVote).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'gitLab' }), 'approve', HEAD, null)
        expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approved')
    })

    it('shows a vote that the readiness does not list yet as pending', async () => {
        getAccess.mockResolvedValue(access('github'))
        castVote.mockResolvedValue(applied('github', null))
        const { wrapper } = await mountControl('github')

        await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
        await flushPromises()

        expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approved')
        expect(wrapper.get('[data-testid="pr-vote-pending"]').text()).toBe('Sent, waiting for GitHub')
    })

    it('disables a vote that the rules of the provider refuse to the author and shows its message', async () => {
        const message = 'This GitLab project does not let authors approve their own merge requests.'
        getAccess.mockResolvedValue(access('gitLab', {
            isAuthor: true,
            votes: [vote('approve', 'Approve', { available: false, code: 'own_pull_request', message }), vote('requestChanges', 'Request changes'), vote('reset', 'Revoke approval')],
        }))
        const { wrapper } = await mountControl('gitLab')

        const choices = await openMenu(wrapper)

        expect(choices.map((choice) => choice.text())).toEqual(['Approve', 'Request changes'])
        expect(choices[0]!.attributes('disabled')).toBeDefined()
        expect(choices[1]!.attributes('disabled')).toBeUndefined()
        expect(wrapper.get('[data-testid="pr-vote-choice-message"]').text()).toBe(message)
    })

    it('names the main part Vote and opens the menu with it when the author cannot approve but can request changes', async () => {
        const message = 'This GitLab project does not let authors approve their own merge requests.'
        getAccess.mockResolvedValue(access('gitLab', {
            isAuthor: true,
            votes: [vote('approve', 'Approve', { available: false, code: 'own_pull_request', message }), vote('requestChanges', 'Request changes'), vote('reset', 'Revoke approval')],
        }))
        const { wrapper } = await mountControl('gitLab')

        const main = wrapper.get('[data-testid="pr-vote-main"]')
        expect(main.text()).toBe('Vote')
        expect(main.find('i').classes()).toContain('fi-rr-list-check')
        await main.trigger('click')
        await flushPromises()

        expect(wrapper.find('[data-testid="pr-vote-menu"]').exists()).toBe(true)
        expect(castVote).not.toHaveBeenCalled()
    })

    it('returns the focus to the toggle once a vote of the menu has ended', async () => {
        getAccess.mockResolvedValue(access('azureDevOps'))
        let answer!: (value: unknown) => void
        castVote.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
        const { wrapper } = await mountControl('azureDevOps')

        const choices = await openMenu(wrapper)
        await choices[1]!.trigger('click')
        await flushPromises()
        const toggle = wrapper.get('[data-testid="pr-vote-menu-toggle"]')
        expect(toggle.attributes('disabled')).toBeDefined()
        expect(document.activeElement).not.toBe(toggle.element)

        answer(applied('azureDevOps', 'approveWithSuggestions'))
        await flushPromises()

        expect(toggle.attributes('disabled')).toBeUndefined()
        expect(document.activeElement).toBe(toggle.element)
    })

    it('shows the note on the approval of the author on Azure DevOps with the votes that it applies to', async () => {
        getAccess.mockResolvedValue(access('azureDevOps', {
            isAuthor: true,
            votes: VOTES.azureDevOps.map((entry) => (entry.name.startsWith('approve') ? { ...entry, message: AUTHOR_NOTE } : entry)),
        }))
        const { wrapper } = await mountControl('azureDevOps')

        await openMenu(wrapper)

        expect(wrapper.findAll('[data-testid="pr-vote-choice-message"]').map((note) => note.text())).toEqual([AUTHOR_NOTE, AUTHOR_NOTE])
    })

    it('disables the vote button on the own pull request on GitHub with the reason', async () => {
        const message = 'GitHub does not let authors review their own pull requests.'
        getAccess.mockResolvedValue(access('github', {
            isAuthor: true,
            votes: VOTES.github.map((entry) => ({ ...entry, available: false, code: 'own_pull_request', message })),
        }))
        const { wrapper } = await mountControl('github')

        const main = wrapper.get('[data-testid="pr-vote-main"]')
        expect(main.attributes('disabled')).toBeDefined()
        expect(main.attributes('title')).toBe(message)
        expect(wrapper.get('[data-testid="pr-vote-menu-toggle"]').attributes('disabled')).toBeDefined()
    })

    it('disables the votes on an Azure DevOps draft', async () => {
        const message = 'Azure DevOps disables voting while the pull request is a draft.'
        getAccess.mockResolvedValue(access('azureDevOps', {
            votes: VOTES.azureDevOps.map((entry) => ({ ...entry, available: false, code: 'state_changed', message })),
        }))
        const { wrapper } = await mountControl('azureDevOps')

        await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
        await flushPromises()

        expect(wrapper.get('[data-testid="pr-vote-main"]').attributes('title')).toBe(message)
        expect(wrapper.find('[data-testid="pr-vote-menu"]').exists()).toBe(false)
        expect(castVote).not.toHaveBeenCalled()
    })

    it('shows no vote control to a Client viewer', async () => {
        getAccess.mockResolvedValue(access('forgejo', {
            token: null,
            code: 'action_role',
            message: 'Your role in Acme Corp allows reading this pull request. Voting and changing it need the role Client user.',
        }))
        const { wrapper } = await mountControl('forgejo')

        expect(wrapper.find('[data-testid="pr-vote-control"]').exists()).toBe(false)
    })

    it('shows no vote control without a license for pull request actions', async () => {
        const message = "This installation's license does not cover pull request actions. A license that includes them is required."
        getAccess.mockResolvedValue(access('forgejo', {
            code: 'unlicensed',
            message,
            votes: VOTES.forgejo.map((entry) => ({ ...entry, available: false, code: 'unlicensed', message })),
        }))
        const { wrapper } = await mountControl('forgejo')

        expect(wrapper.find('[data-testid="pr-vote-control"]').exists()).toBe(false)
    })

    it('asks for the text of a change request on Forgejo and sends it with Ctrl+Enter', async () => {
        getAccess.mockResolvedValue(access('forgejo'))
        castVote.mockResolvedValue(applied('forgejo', 'requestChanges'))
        const { wrapper } = await mountControl('forgejo')

        const choices = await openMenu(wrapper)
        expect(choices[1]!.text()).toBe('Request changes…')
        await choices[1]!.trigger('click')
        await flushPromises()

        const opened = dialog()
        expect(opened?.get('h3').text()).toBe('Request changes on #42')
        expect(opened?.get('[data-testid="comment-composer-submit"]').attributes('disabled')).toBeDefined()
        const text = opened!.get('[data-testid="comment-composer-text"]')
        await text.setValue('Please split the change.')
        await text.trigger('keydown', { key: 'Enter', ctrlKey: true })
        await flushPromises()

        expect(castVote).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'forgejo' }), 'requestChanges', HEAD, 'Please split the change.')
        expect(dialog()).toBeNull()
        expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Changes requested')
    })

    it('leaves Escape to the input method while it composes text in the dialog of a change request', async () => {
        getAccess.mockResolvedValue(access('forgejo'))
        const { wrapper } = await mountControl('forgejo')

        await (await openMenu(wrapper))[1]!.trigger('click')
        await flushPromises()
        const text = dialog()!.get('[data-testid="comment-composer-text"]')
        await text.trigger('keydown', { key: 'Escape', isComposing: true })
        await flushPromises()
        expect(dialog()).not.toBeNull()

        await text.trigger('keydown', { key: 'Escape' })
        await flushPromises()
        expect(dialog()).toBeNull()
    })

    it('keeps the dialog with the notice and the button that loads the new commits after new commits', async () => {
        getAccess.mockResolvedValue(access('github'))
        castVote.mockResolvedValue({
            applied: false, code: 'revision_changed', message: 'New commits arrived.', retryAfterSeconds: null, providerStatus: null,
            revision: { key: 'b', headSha: 'b'.repeat(40), baseSha: null, iteration: null }, state: null,
        })
        const { wrapper } = await mountControl('github')

        await (await openMenu(wrapper))[1]!.trigger('click')
        await flushPromises()
        await dialog()!.get('[data-testid="comment-composer-text"]').setValue('Please split the change.')
        await dialog()!.get('form').trigger('submit')
        await flushPromises()

        expect(dialog()?.get('[data-testid="comment-composer-notice"]').text())
            .toContain('The pull request has new commits. Load them and check the changes before you vote.')
        await dialog()!.get('[data-testid="pr-vote-load-new-commits"]').trigger('click')
        expect(wrapper.findComponent(PullRequestVoteControl).emitted('load-new-commits')).toHaveLength(1)
    })
})
