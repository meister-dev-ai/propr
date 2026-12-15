// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import {
    authorNote,
    blockerCounts,
    blockerText,
    castVoteLabel,
    checksSummary,
    directVote,
    menuVotes,
    offersVoteSettingsLink,
    readinessSummary,
    sharedVoteReason,
    unavailableVoteReason,
} from '@/features/pull-requests/pullRequestVoteRules'
import type { PullRequestReadiness, PullRequestVoteOption } from '@/services/pullRequestActionsService'

function vote(name: string, overrides: Partial<PullRequestVoteOption> = {}): PullRequestVoteOption {
    return { name, label: name, available: true, code: null, message: null, requiresText: false, ...overrides }
}

function readiness(overrides: Partial<PullRequestReadiness> = {}): PullRequestReadiness {
    return {
        state: 'open',
        revision: null,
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
        ...overrides,
    }
}

describe('pull request vote rules', () => {
    it('names a cast vote as the vote button shows it', () => {
        expect(castVoteLabel('approve')).toBe('Approved')
        expect(castVoteLabel('approveWithSuggestions')).toBe('Approved with suggestions')
        expect(castVoteLabel('waitForAuthor')).toBe('Waiting for author')
        expect(castVoteLabel('requestChanges')).toBe('Changes requested')
        expect(castVoteLabel('reject')).toBe('Rejected')
    })

    it('lists the reset of the provider only after a vote', () => {
        const votes = [vote('approve'), vote('requestChanges'), vote('reset')]

        expect(menuVotes(votes, null).map((entry) => entry.name)).toEqual(['approve', 'requestChanges'])
        expect(menuVotes(votes, 'approve').map((entry) => entry.name)).toEqual(['approve', 'requestChanges', 'reset'])
    })

    it('casts Approve from the main part of the button only while the user has not voted', () => {
        const votes = [vote('approve'), vote('requestChanges', { requiresText: true })]

        expect(directVote(votes, null)?.name).toBe('approve')
        expect(directVote(votes, 'approve')).toBeNull()
        expect(directVote([vote('approve', { available: false, code: 'own_pull_request' })], null)).toBeNull()
    })

    it('states one reason for the menu when every vote is unavailable for the same reason', () => {
        const message = 'GitHub does not let authors review their own pull requests.'
        const own = [vote('approve', { available: false, code: 'own_pull_request', message }), vote('requestChanges', { available: false, code: 'own_pull_request', message })]

        expect(sharedVoteReason(own)).toBe(message)
        expect(unavailableVoteReason(own)).toBe(message)
        expect(sharedVoteReason([vote('approve'), own[1]!])).toBeNull()
        expect(unavailableVoteReason([vote('approve'), own[1]!])).toBeNull()
    })

    it('takes the first reason when the unavailable votes carry different reasons', () => {
        const gitLab = [
            vote('approve', { available: false, code: 'own_pull_request', message: 'This GitLab project does not let authors approve their own merge requests.' }),
            vote('requestChanges', { available: false, code: 'throttled', message: 'Wait a moment.' }),
        ]

        expect(sharedVoteReason(gitLab)).toBeNull()
        expect(unavailableVoteReason(gitLab)).toBe('This GitLab project does not let authors approve their own merge requests.')
    })

    it('offers the link to the Source control accounts for the refusals of the token', () => {
        expect(offersVoteSettingsLink('no_covering_token')).toBe(true)
        expect(offersVoteSettingsLink('token_refused')).toBe(true)
        expect(offersVoteSettingsLink('token_permission')).toBe(true)
        expect(offersVoteSettingsLink('action_role')).toBe(false)
        expect(offersVoteSettingsLink(null)).toBe(false)
    })

    it('reads the note on the approval of the author from the available approval', () => {
        const note = 'Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes.'

        expect(authorNote({ votes: [vote('approve', { message: note })] })).toBe(note)
        expect(authorNote({ votes: [vote('approve', { available: false, message: 'Refused.' })] })).toBeNull()
        expect(authorNote(null)).toBeNull()
    })

    it('lists a blocker with the status of the provider and without its closing period', () => {
        expect(blockerText({ kind: 'conflicts', name: 'The branch has conflicts with the target branch.', status: null }))
            .toBe('The branch has conflicts with the target branch')
        expect(blockerText({ kind: 'policy', name: 'Build propr-ci', status: 'running' })).toBe('Build propr-ci (running)')
        expect(blockerText({ kind: 'checks', name: 'ci/build', status: 'expected' })).toBe('ci/build (not reported)')
        expect(blockerText({ kind: 'checks', name: 'ci/lint', status: 'cancelled' })).toBe('ci/lint (cancelled)')
    })

    it('states whether the provider can merge the pull request, with the blockers', () => {
        expect(readinessSummary(readiness())).toMatchObject({ label: 'Ready to merge', tone: 'ready', blockers: [] })
        expect(readinessSummary(readiness({
            mergeability: 'blocked',
            blockers: [{ kind: 'approvals', name: '0 of 1 required approvals', status: null }, { kind: 'checks', name: 'ci/build', status: 'failure' }],
        }))).toMatchObject({ label: 'Blocked', tone: 'blocked', blockers: ['0 of 1 required approvals', 'ci/build (failed)'] })
        expect(readinessSummary(readiness({
            mergeability: 'conflicts',
            blockers: [{ kind: 'conflicts', name: 'The branch has conflicts.', status: null }, { kind: 'approvals', name: 'Required approvals are missing', status: null }],
        }))).toMatchObject({ label: 'Merge conflicts', tone: 'failed', blockers: ['Required approvals are missing'] })
        expect(readinessSummary(readiness({ mergeability: 'checking' }))).toMatchObject({ label: 'Checking mergeability', tone: 'waiting' })
        expect(readinessSummary(readiness({ mergeability: 'unknown' }))).toMatchObject({ label: 'Mergeability not reported', tone: 'neutral' })
    })

    it('counts the blockers by their status for the merge status chip', () => {
        expect(blockerCounts([])).toBe('')
        expect(blockerCounts([
            { kind: 'policy', name: 'Comment requirements', status: 'rejected' },
            { kind: 'checks', name: 'Build and Test', status: 'queued' },
            { kind: 'approvals', name: 'Minimum number of reviewers', status: 'Queued' },
            { kind: 'checks', name: 'ci/lint', status: 'cancelled' },
            { kind: 'other', name: 'Work items', status: null },
        ])).toBe('1 rejected, 2 queued, 1 cancelled, 1 other')
        expect(blockerCounts([{ kind: 'approvals', name: '0 of 1 required approvals', status: null }])).toBe('1 blocker')
        expect(readinessSummary(readiness({
            mergeability: 'blocked',
            blockers: [{ kind: 'approvals', name: 'a', status: null }, { kind: 'discussions', name: 'b', status: null }],
        }))?.counts).toBe('2 blockers')
    })

    it('leaves out the blockers of the kinds that another part of the line states', () => {
        const draft = readiness({
            state: 'draft',
            mergeability: 'blocked',
            blockers: [{ kind: 'draft', name: 'The pull request is a draft.', status: null }, { kind: 'checks', name: 'ci/build', status: 'pending' }],
        })

        expect(readinessSummary(draft)?.blockers).toEqual(['The pull request is a draft', 'ci/build (pending)'])
        expect(readinessSummary(draft, ['draft'])).toMatchObject({ label: 'Blocked', blockers: ['ci/build (pending)'] })
    })

    it('leaves the mergeability of a merged or closed pull request to the state badge', () => {
        expect(readinessSummary(readiness({ state: 'merged' }))).toBeNull()
        expect(readinessSummary(readiness({ state: 'closed' }))).toBeNull()
        expect(readinessSummary(null)).toBeNull()
    })

    it('names the combined state of the checks', () => {
        expect(checksSummary('success')).toEqual({ label: 'Checks passed', tone: 'ready' })
        expect(checksSummary('pending')).toEqual({ label: 'Checks pending', tone: 'waiting' })
        expect(checksSummary('failure')).toEqual({ label: 'Checks failed', tone: 'failed' })
        expect(checksSummary('skipped')).toEqual({ label: 'Checks skipped', tone: 'neutral' })
        expect(checksSummary(null)).toBeNull()
    })
})
