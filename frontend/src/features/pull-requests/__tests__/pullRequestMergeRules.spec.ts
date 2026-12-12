// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import {
    BYPASS_REASON_LIMIT,
    defaultMergeForm,
    MERGE_MESSAGE_LIMIT,
    mergeFields,
    mergeFormComplete,
    mergeRequestOf,
    normalizeMergeForm,
    shortSha,
} from '@/features/pull-requests/pullRequestMergeRules'
import type { PullRequestActionAccess, PullRequestMergeOptions } from '@/services/pullRequestActionsService'

const HEAD = 'b'.repeat(40)

function options(overrides: Partial<PullRequestMergeOptions> = {}): PullRequestMergeOptions {
    return {
        strategies: [
            { name: 'merge', label: 'Create a merge commit' },
            { name: 'squash', label: 'Squash and merge' },
        ],
        defaultStrategy: 'squash',
        squash: null,
        deleteSourceBranch: { available: true, default: false, fixed: false },
        takesMessage: true,
        transitionWorkItems: false,
        note: null,
        ...overrides,
    }
}

function access(provider: PullRequestActionAccess['provider'], mergeOptions: PullRequestMergeOptions | null, bypass = false): PullRequestActionAccess {
    return {
        provider,
        token: null,
        code: null,
        message: null,
        isAuthor: false,
        currentVote: null,
        votes: [],
        readiness: mergeOptions
            ? {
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
            }
            : null,
        readinessReadAt: null,
        readinessFailure: null,
        actions: [],
        bypass: provider === 'azureDevOps' ? { available: bypass, code: bypass ? null : 'bypass_role', message: null } : null,
    }
}

describe('pullRequestMergeRules', () => {
    it('offers no fields while ProPR has no readiness', () => {
        const fields = mergeFields(access('github', null), true)

        expect(fields.strategies).toEqual([])
        expect(fields.deletion).toBe(false)
        expect(defaultMergeForm(access('github', null), fields).strategy).toBeNull()
    })

    it('opens with the default strategy and branch deletion of the repository and an empty message', () => {
        const current = access('github', options({ deleteSourceBranch: { available: true, default: true, fixed: false } }))
        const form = defaultMergeForm(current, mergeFields(current, false))

        expect(form).toEqual({
            strategy: 'squash',
            squash: false,
            deleteSourceBranch: true,
            message: '',
            transitionWorkItems: false,
            bypass: false,
            bypassReason: '',
        })
    })

    it('falls back to the first strategy when the repository does not allow its default', () => {
        const current = access('forgejo', options({ defaultStrategy: 'rebase' }))

        expect(defaultMergeForm(current, mergeFields(current, false)).strategy).toBe('merge')
    })

    it('names the merge method of a GitLab project instead of a selector and sends no strategy', () => {
        const current = access('gitLab', options({
            strategies: [{ name: 'ff', label: 'Fast-forward merge' }],
            defaultStrategy: 'ff',
            squash: { mode: 'optional', default: true },
        }))
        const fields = mergeFields(current, false)
        const form = defaultMergeForm(current, fields)

        expect(fields.strategies).toEqual([])
        expect(fields.method).toBe('Fast-forward merge')
        expect(form.squash).toBe(true)
        expect(mergeRequestOf(form, fields, HEAD)).toEqual({ headSha: HEAD, squash: true, deleteSourceBranch: false })
    })

    it('sends no squash setting when the GitLab project fixes it', () => {
        const current = access('gitLab', options({ strategies: [{ name: 'merge', label: 'Merge commit' }], squash: { mode: 'always', default: true } }))
        const fields = mergeFields(current, false)
        const form = defaultMergeForm(current, fields)

        expect(form.squash).toBe(true)
        expect(mergeRequestOf({ ...form, squash: false }, fields, HEAD)).not.toHaveProperty('squash')
    })

    it('checks the branch deletion that the repository fixes and leaves it out of the request', () => {
        const current = access('github', options({ deleteSourceBranch: { available: true, default: true, fixed: true } }))
        const fields = mergeFields(current, false)
        const form = defaultMergeForm(current, fields)

        expect(fields.deletionFixed).toBe(true)
        expect(form.deleteSourceBranch).toBe(true)
        expect(mergeRequestOf(form, fields, HEAD)).toEqual({ headSha: HEAD, strategy: 'squash' })
    })

    it('offers no branch deletion for a fork', () => {
        const current = access('github', options({ deleteSourceBranch: { available: false, default: true, fixed: false } }))
        const fields = mergeFields(current, false)

        expect(fields.deletion).toBe(false)
        expect(defaultMergeForm(current, fields).deleteSourceBranch).toBe(false)
        expect(mergeRequestOf(defaultMergeForm(current, fields), fields, HEAD)).not.toHaveProperty('deleteSourceBranch')
    })

    it('sends the message only when it holds text', () => {
        const current = access('github', options())
        const fields = mergeFields(current, false)
        const form = defaultMergeForm(current, fields)

        expect(mergeRequestOf({ ...form, message: '   ' }, fields, HEAD)).not.toHaveProperty('message')
        expect(mergeRequestOf({ ...form, message: 'Ship the delivery date' }, fields, HEAD).message).toBe('Ship the delivery date')
    })

    it('offers the transition of work items on Azure DevOps only when the pull request lists linked items', () => {
        const current = access('azureDevOps', options({ transitionWorkItems: true }))

        expect(mergeFields(current, false).workItems).toBe(false)
        const fields = mergeFields(current, true)
        const form = { ...defaultMergeForm(current, fields), transitionWorkItems: true }
        expect(mergeRequestOf(form, fields, HEAD).transitionWorkItems).toBe(true)
    })

    it('requires a reason of at most the limit for a bypass and sends it trimmed', () => {
        const current = access('azureDevOps', options(), true)
        const fields = mergeFields(current, false)
        const form = { ...defaultMergeForm(current, fields), bypass: true }

        expect(mergeFormComplete({ ...form, bypassReason: '  ' }, fields)).toBe(false)
        expect(mergeFormComplete({ ...form, bypassReason: 'x'.repeat(BYPASS_REASON_LIMIT + 1) }, fields)).toBe(false)
        expect(mergeFormComplete({ ...form, bypassReason: ' Hotfix for the outage ' }, fields)).toBe(true)
        expect(mergeRequestOf({ ...form, bypassReason: ' Hotfix for the outage ' }, fields, HEAD)).toMatchObject({
            bypassPolicies: true,
            bypassReason: 'Hotfix for the outage',
        })
    })

    it('refuses a message above the limit', () => {
        const current = access('github', options())
        const fields = mergeFields(current, false)

        expect(mergeFormComplete({ ...defaultMergeForm(current, fields), message: 'x'.repeat(MERGE_MESSAGE_LIMIT + 1) }, fields)).toBe(false)
    })

    it('keeps the choices that the new merge options still allow and resets the others', () => {
        const before = access('azureDevOps', options({ transitionWorkItems: true }), true)
        const form = { ...defaultMergeForm(before, mergeFields(before, true)), strategy: 'merge', message: 'Kept', transitionWorkItems: true, bypass: true }
        const after = access('azureDevOps', options({
            strategies: [{ name: 'squash', label: 'Squash commit' }],
            deleteSourceBranch: { available: true, default: false, fixed: true },
            transitionWorkItems: true,
        }), false)

        expect(normalizeMergeForm(form, after, mergeFields(after, true))).toMatchObject({
            strategy: 'squash',
            message: 'Kept',
            deleteSourceBranch: true,
            transitionWorkItems: true,
            bypass: false,
        })
    })

    it('keeps the choices as the user set them while the merge options are unknown', () => {
        const before = access('azureDevOps', options({ transitionWorkItems: true }), true)
        const form = { ...defaultMergeForm(before, mergeFields(before, true)), strategy: 'merge', squash: true, transitionWorkItems: true, bypass: true }
        const unknown = access('azureDevOps', null)

        expect(normalizeMergeForm(form, unknown, mergeFields(unknown, true))).toBe(form)
    })

    it('names a commit by its first seven characters', () => {
        expect(shortSha('3f2a9c1d00')).toBe('3f2a9c1')
    })
})
