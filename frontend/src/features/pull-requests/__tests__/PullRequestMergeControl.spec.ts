// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { DOMWrapper, flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import PullRequestMergeControl from '@/features/pull-requests/components/PullRequestMergeControl.vue'
import { usePullRequestActions, type UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import { usePullRequestMerge, type UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'
import type {
    PullRequestActionAccess,
    PullRequestActionEntry,
    PullRequestMergeOptions,
    PullRequestReadiness,
} from '@/services/pullRequestActionsService'
import type { ScmProvider } from '@/services/pullRequestHubService'

const getAccess = vi.fn()
const castVote = vi.fn()
const mergePullRequest = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
    getPullRequestActionAccess: (...args: unknown[]) => getAccess(...args),
    castPullRequestVote: (...args: unknown[]) => castVote(...args),
    mergePullRequest: (...args: unknown[]) => mergePullRequest(...args),
}))

const HEAD = '3f2a9c1d'.padEnd(40, '0')
const LABELS: Record<ScmProvider, string> = { azureDevOps: 'Complete', github: 'Merge', gitLab: 'Merge', forgejo: 'Merge' }

function options(overrides: Partial<PullRequestMergeOptions> = {}): PullRequestMergeOptions {
    return {
        strategies: [{ name: 'merge', label: 'Create merge commit' }, { name: 'squash', label: 'Create squash commit' }],
        defaultStrategy: 'merge',
        squash: null,
        deleteSourceBranch: { available: true, default: false, fixed: false },
        takesMessage: true,
        transitionWorkItems: false,
        note: null,
        ...overrides,
    }
}

function readiness(mergeOptions: PullRequestMergeOptions, overrides: Partial<PullRequestReadiness> = {}): PullRequestReadiness {
    return {
        state: 'open',
        revision: { key: 'rev-1', headSha: HEAD, baseSha: null, iteration: null },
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
        mergeOptions,
        ...overrides,
    }
}

function access(provider: ScmProvider, mergeOptions: PullRequestMergeOptions, overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
    const merge: PullRequestActionEntry = { name: 'merge', label: LABELS[provider], available: true, code: null, message: null }
    return {
        provider,
        token: { credentialId: 'c1', displayName: 'Work', accountLogin: 'alice' },
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: [{ name: 'approve', label: 'Approve', available: true, code: null, message: null, requiresText: false }],
        readiness: readiness(mergeOptions),
        readinessReadAt: null,
        readinessFailure: null,
        actions: [merge],
        bypass: provider === 'azureDevOps' ? { available: false, code: 'bypass_role', message: 'Bypassing branch policies needs your membership.' } : null,
        ...overrides,
    }
}

const mounted: VueWrapper[] = []

// Hosts the access and the merge of the PR view with the merge control of the header for a pull request of the provider.
async function mountControl(provider: ScmProvider, answer: PullRequestActionAccess, linkedWorkItems = false) {
    getAccess.mockResolvedValue(answer)
    let actions!: UsePullRequestActions
    let merge!: UsePullRequestMerge
    const identity = { provider, host: 'https://example.com', repository: '7', number: 12 }
    const Host = defineComponent({
        setup() {
            const target = () => ({ clientId: 'client-a', identity })
            actions = usePullRequestActions({ target, shownHead: () => null, onChanged: () => {} })
            merge = usePullRequestMerge({
                actions,
                target,
                linkedWorkItems: () => linkedWorkItems,
                shownHead: () => HEAD,
                shownHeadRead: () => null,
                onChanged: () => {},
                onCompleted: () => {},
            })
            return () => h(PullRequestMergeControl, { merge, number: 12, sourceBranch: 'feature/cart', targetBranch: 'main' })
        },
    })
    const wrapper = mount(Host, { attachTo: document.body })
    mounted.push(wrapper)
    await flushPromises()
    return { wrapper, actions, merge }
}

function dialog(): DOMWrapper<Element> {
    const element = document.body.querySelector('[data-testid="pr-merge-dialog"]')
    if (!element) throw new Error('The merge dialog is not open.')
    return new DOMWrapper(element)
}

async function openDialog(wrapper: VueWrapper): Promise<DOMWrapper<Element>> {
    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    return dialog()
}

const optionTexts = (select: Pick<DOMWrapper<Element>, 'findAll'>) => select.findAll('option').map((option) => option.text())

describe('PullRequestMergeControl', () => {
    beforeEach(() => {
        vi.clearAllMocks()
    })

    afterEach(() => {
        mounted.splice(0).forEach((wrapper) => wrapper.unmount())
    })

    it('offers the strategies that the merge strategy policy of Azure DevOps allows, with the default of the repository', async () => {
        const policy = options({
            strategies: [{ name: 'squash', label: 'Squash commit' }, { name: 'rebaseMerge', label: 'Semi-linear merge' }],
            defaultStrategy: 'rebaseMerge',
            transitionWorkItems: true,
        })
        const { wrapper } = await mountControl('azureDevOps', access('azureDevOps', policy), true)
        expect(wrapper.get('[data-testid="pr-merge-button"]').text()).toBe('Complete')

        const opened = await openDialog(wrapper)
        expect(opened.get('[data-testid="pr-merge-title"]').text()).toBe('Complete pull request #12')
        expect(opened.get('[data-testid="pr-merge-branches"]').text()).toBe('feature/cart → main')
        expect(opened.get('[data-testid="pr-merge-head"]').text()).toBe('Merges the head commit 3f2a9c1')
        const select = opened.get('[data-testid="pr-merge-strategy"]')
        expect(optionTexts(select)).toEqual(['Squash commit', 'Semi-linear merge'])
        expect((select.element as HTMLSelectElement).value).toBe('rebaseMerge')
        expect((opened.get('[data-testid="pr-merge-delete-branch"]').element as HTMLInputElement).checked).toBe(false)
        expect((opened.get('[data-testid="pr-merge-work-items"]').element as HTMLInputElement).checked).toBe(false)
        expect(opened.find('[data-testid="pr-merge-bypass"]').exists()).toBe(false)
    })

    it('offers the transition of work items on Azure DevOps only when the overview lists linked work items', async () => {
        const { wrapper } = await mountControl('azureDevOps', access('azureDevOps', options({ transitionWorkItems: true })), false)
        const opened = await openDialog(wrapper)

        expect(opened.find('[data-testid="pr-merge-work-items"]').exists()).toBe(false)
    })

    it('shows the squash of a GitLab project as a checkbox when the project makes it optional, without a selector', async () => {
        const project = options({ strategies: [{ name: 'merge', label: 'Merge commit' }], squash: { mode: 'optional', default: true } })
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note: null })
        const { wrapper } = await mountControl('gitLab', access('gitLab', project))
        const opened = await openDialog(wrapper)

        expect(opened.find('[data-testid="pr-merge-strategy"]').exists()).toBe(false)
        expect(opened.get('[data-testid="pr-merge-method"]').text()).toBe('Merge method of the project: Merge commit')
        const squash = opened.get('[data-testid="pr-merge-squash"]')
        expect((squash.element as HTMLInputElement).checked).toBe(true)
        await squash.setValue(false)
        await opened.get('form').trigger('submit')
        await flushPromises()

        expect(mergePullRequest).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'gitLab' }), {
            headSha: HEAD, squash: false, deleteSourceBranch: false,
        })
    })

    it('shows a squash that the GitLab project requires or forbids as a line', async () => {
        const always = await mountControl('gitLab', access('gitLab', options({ strategies: [], squash: { mode: 'always', default: true } })))
        expect((await openDialog(always.wrapper)).get('[data-testid="pr-merge-squash-fixed"]').text()).toBe('The project squashes the commits of every merge.')
        expect(dialog().find('[data-testid="pr-merge-squash"]').exists()).toBe(false)
        always.wrapper.unmount()

        const never = await mountControl('gitLab', access('gitLab', options({ strategies: [], squash: { mode: 'never', default: false } })))
        expect((await openDialog(never.wrapper)).get('[data-testid="pr-merge-squash-fixed"]').text()).toBe('The project does not squash commits.')
    })

    it('checks and disables the branch deletion of a GitHub repository that deletes merged branches, and sends no choice for it', async () => {
        const repository = options({
            strategies: [{ name: 'merge', label: 'Create a merge commit' }, { name: 'squash', label: 'Squash and merge' }],
            deleteSourceBranch: { available: true, default: true, fixed: true },
        })
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note: null })
        const { wrapper } = await mountControl('github', access('github', repository))
        const opened = await openDialog(wrapper)

        const box = opened.get('[data-testid="pr-merge-delete-branch"]').element as HTMLInputElement
        expect(box.checked).toBe(true)
        expect(box.disabled).toBe(true)
        expect(opened.get('[data-testid="pr-merge-delete-fixed"]').text()).toBe('The repository deletes merged branches itself.')
        await opened.get('form').trigger('submit')
        await flushPromises()
        expect(mergePullRequest).toHaveBeenCalledWith('client-a', expect.anything(), { headSha: HEAD, strategy: 'merge' })
    })

    it('offers no branch deletion for a pull request from a fork', async () => {
        const fork = options({ deleteSourceBranch: { available: false, default: false, fixed: false } })
        const { wrapper } = await mountControl('github', access('github', fork))
        const opened = await openDialog(wrapper)

        expect(opened.find('[data-testid="pr-merge-delete-branch"]').exists()).toBe(false)
    })

    it('sends no message while the message field is empty, and the message once it holds text', async () => {
        mergePullRequest.mockResolvedValue({ applied: false, code: 'write_refused', message: 'Forgejo refused the merge.', retryAfterSeconds: null, providerStatus: 500, revision: null, state: null, blockers: null })
        const { wrapper } = await mountControl('forgejo', access('forgejo', options()))
        const opened = await openDialog(wrapper)

        await opened.get('[data-testid="pr-merge-message"]').setValue('   ')
        await opened.get('form').trigger('submit')
        await flushPromises()
        expect(mergePullRequest).toHaveBeenLastCalledWith('client-a', expect.anything(), { headSha: HEAD, strategy: 'merge', deleteSourceBranch: false })
        expect(dialog().get('[data-testid="pr-merge-notice"]').text()).toBe('Forgejo refused the merge.')

        await dialog().get('[data-testid="pr-merge-message"]').setValue('Validate the cart total')
        await dialog().get('form').trigger('submit')
        await flushPromises()
        expect(mergePullRequest).toHaveBeenLastCalledWith('client-a', expect.anything(), expect.objectContaining({ message: 'Validate the cart total' }))
    })

    it('offers the bypass of branch policies only when the access offers it, and needs a reason for it', async () => {
        const blocked = access('azureDevOps', options({ transitionWorkItems: true }), {
            readiness: readiness(options(), { mergeability: 'blocked', blockers: [{ kind: 'policy', name: 'Minimum number of reviewers', status: 'rejected' }] }),
            actions: [{ name: 'merge', label: 'Complete', available: true, code: null, message: 'Blocking branch policies keep the completion back. You can complete the pull request with a bypass of the branch policies and a reason.' }],
            bypass: { available: true, code: null, message: null },
        })
        mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: null, note: null })
        const { wrapper } = await mountControl('azureDevOps', blocked)
        const opened = await openDialog(wrapper)

        expect(opened.get('[data-testid="pr-merge-blocker"]').text()).toBe('Minimum number of reviewers (rejected)')
        expect(opened.get('[data-testid="pr-merge-action-message"]').text()).toContain('You can complete the pull request with a bypass')
        expect(opened.find('[data-testid="pr-merge-bypass-reason"]').exists()).toBe(false)
        await opened.get('[data-testid="pr-merge-bypass"]').setValue(true)
        expect(dialog().get('[data-testid="pr-merge-bypass-note"]').text())
            .toBe('Azure DevOps records the bypass and the reason in the pull request. ProPR records it in the audit history of the tenant.')
        expect((dialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(true)

        await dialog().get('[data-testid="pr-merge-bypass-reason"]').setValue('The hotfix cannot wait for the second reviewer.')
        expect((dialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(false)
        await dialog().get('form').trigger('submit')
        await flushPromises()
        expect(mergePullRequest).toHaveBeenCalledWith('client-a', expect.anything(), expect.objectContaining({
            bypassPolicies: true, bypassReason: 'The hotfix cannot wait for the second reviewer.',
        }))
    })

    it('keeps the dialog open with the notice and the button that loads the new commits after new commits', async () => {
        mergePullRequest.mockResolvedValue({
            applied: false, code: 'revision_changed', message: 'New commits arrived.', retryAfterSeconds: null, providerStatus: null,
            revision: { key: 'rev-2', headSha: 'b'.repeat(40), baseSha: null, iteration: null }, state: null, blockers: null,
        })
        const { wrapper } = await mountControl('forgejo', access('forgejo', options()))
        const opened = await openDialog(wrapper)
        await opened.get('[data-testid="pr-merge-strategy"]').setValue('squash')
        await opened.get('form').trigger('submit')
        await flushPromises()

        const notice = dialog().get('[data-testid="pr-merge-notice"]')
        expect(notice.text()).toContain('The pull request has new commits. Load them and check the changes before you merge.')
        expect((dialog().get('[data-testid="pr-merge-strategy"]').element as HTMLSelectElement).value).toBe('squash')
        expect((dialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(true)
        await notice.get('[data-testid="pr-merge-load-new-commits"]').trigger('click')
        expect(wrapper.findComponent(PullRequestMergeControl).emitted('load-new-commits')).toHaveLength(1)
    })

    it('keeps the dialog open with the blockers of a refused merge', async () => {
        mergePullRequest.mockResolvedValue({
            applied: false, code: 'merge_blocked', message: 'Forgejo refused the merge: Does not have enough approvals.', retryAfterSeconds: null,
            providerStatus: 405, revision: null, state: null, blockers: [{ kind: 'approvals', name: '0 of 1 required approvals', status: null }],
        })
        const { wrapper } = await mountControl('forgejo', access('forgejo', options()))
        const opened = await openDialog(wrapper)
        await opened.get('form').trigger('submit')
        await flushPromises()

        expect(dialog().get('[data-testid="pr-merge-notice"]').text()).toContain('Forgejo refused the merge: Does not have enough approvals.')
        expect(dialog().get('[data-testid="pr-merge-notice-blocker"]').text()).toBe('0 of 1 required approvals')
    })

    it('disables the button with the reason when the merge is not available', async () => {
        const draft = access('forgejo', options(), {
            actions: [{ name: 'merge', label: 'Merge', available: false, code: 'state_changed', message: 'This pull request is a draft. Publish it before you merge it.' }],
        })
        const { wrapper } = await mountControl('forgejo', draft)

        const button = wrapper.get('[data-testid="pr-merge-button"]')
        expect(button.attributes('disabled')).toBeDefined()
        expect(button.attributes('title')).toBe('This pull request is a draft. Publish it before you merge it.')
    })

    it('shows no button without a license for pull request actions, and opens no dialog', async () => {
        const message = "This installation's license does not cover pull request actions. A license that includes them is required."
        const unlicensed = access('azureDevOps', options(), {
            code: 'unlicensed',
            message,
            votes: [{ name: 'approve', label: 'Approve', available: false, code: 'unlicensed', message, requiresText: false }],
            actions: [{ name: 'merge', label: 'Complete', available: false, code: 'unlicensed', message }],
            bypass: { available: false, code: 'unlicensed', message },
        })
        const { wrapper, merge } = await mountControl('azureDevOps', unlicensed)

        expect(wrapper.find('[data-testid="pr-merge-button"]').exists()).toBe(false)
        await merge.open()
        await flushPromises()
        expect(document.body.querySelector('[data-testid="pr-merge-dialog"]')).toBeNull()
        expect(merge.lineReason.value).toBeNull()
    })

    it('keeps the open dialog with the refusal when the access read after it hides the button, and does not open it again', async () => {
        const answer = access('forgejo', options())
        mergePullRequest.mockResolvedValue({
            applied: false, code: 'token_refused', message: 'Forgejo no longer accepts your token Work.', retryAfterSeconds: null,
            providerStatus: 401, revision: null, state: null, blockers: null,
        })
        const { wrapper, actions } = await mountControl('forgejo', answer)
        const opened = await openDialog(wrapper)
        getAccess.mockResolvedValue(access('forgejo', options(), { code: 'token_refused', message: 'Forgejo no longer accepts your token Work.', actions: [] }))
        await opened.get('form').trigger('submit')
        await flushPromises()

        expect(wrapper.find('[data-testid="pr-merge-button"]').exists()).toBe(false)
        expect(dialog().get('[data-testid="pr-merge-notice"]').text()).toContain('Forgejo no longer accepts your token Work.')
        expect((dialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(true)
        await dialog().get('[data-testid="pr-merge-cancel"]').trigger('click')
        expect(document.body.querySelector('[data-testid="pr-merge-dialog"]')).toBeNull()

        // An access that offers the merge again shows the button and leaves the dialog closed.
        getAccess.mockResolvedValue(answer)
        await actions.loadAccess(true)
        await flushPromises()
        expect(wrapper.find('[data-testid="pr-merge-button"]').exists()).toBe(true)
        expect(document.body.querySelector('[data-testid="pr-merge-dialog"]')).toBeNull()
    })

    it('disables the button while a vote runs', async () => {
        let answer!: (value: unknown) => void
        castVote.mockReturnValue(new Promise((resolve) => { answer = resolve }))
        const { wrapper, actions } = await mountControl('forgejo', access('forgejo', options()))

        const voting = actions.choose('approve')
        await flushPromises()
        expect(wrapper.get('[data-testid="pr-merge-button"]').attributes('disabled')).toBeDefined()
        answer({ applied: true, outcome: 'voted', access: access('forgejo', options(), { currentVote: 'approve' }) })
        await voting
        await flushPromises()
        expect(wrapper.get('[data-testid="pr-merge-button"]').attributes('disabled')).toBeUndefined()
    })

    it('closes the dialog on Cancel and keeps the choices for the next opening', async () => {
        const { wrapper } = await mountControl('forgejo', access('forgejo', options()))
        const opened = await openDialog(wrapper)
        await opened.get('[data-testid="pr-merge-strategy"]').setValue('squash')
        await opened.get('[data-testid="pr-merge-cancel"]').trigger('click')
        expect(document.body.querySelector('[data-testid="pr-merge-dialog"]')).toBeNull()

        const again = await openDialog(wrapper)
        expect((again.get('[data-testid="pr-merge-strategy"]').element as HTMLSelectElement).value).toBe('squash')
    })
})
