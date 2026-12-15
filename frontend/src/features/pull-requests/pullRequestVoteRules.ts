// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { offersSettingsLink } from '@/features/pull-requests/pullRequestCommentRules'
import type {
    PullRequestActionAccess,
    PullRequestReadiness,
    PullRequestReadinessBlocker,
    PullRequestVoteOption,
} from '@/services/pullRequestActionsService'

/** The vote as the vote button shows it once the user has cast it. */
const CAST_LABELS: Record<string, string> = {
    approve: 'Approved',
    approveWithSuggestions: 'Approved with suggestions',
    waitForAuthor: 'Waiting for author',
    requestChanges: 'Changes requested',
    reject: 'Rejected',
}

const VOTE_ICONS: Record<string, string> = {
    approve: 'fi fi-rr-check',
    approveWithSuggestions: 'fi fi-rr-comment-check',
    waitForAuthor: 'fi fi-rr-user-time',
    requestChanges: 'fi fi-rr-comment-xmark',
    reject: 'fi fi-rr-cross-circle',
    reset: 'fi fi-rr-undo',
}

/** The statuses of a blocker as the readiness line names them. Another status appears as the provider names it. */
const STATUS_LABELS: Record<string, string> = {
    expected: 'not reported',
    failure: 'failed',
    failed: 'failed',
    error: 'error',
    rejected: 'rejected',
    running: 'running',
    pending: 'pending',
    queued: 'queued',
    broken: 'broken',
}

/** The combined state of the checks on GitHub and Forgejo as the readiness line names it. */
const CHECKS_LABELS: Record<string, { label: string; tone: ReadinessTone }> = {
    success: { label: 'Checks passed', tone: 'ready' },
    pending: { label: 'Checks pending', tone: 'waiting' },
    failure: { label: 'Checks failed', tone: 'failed' },
    error: { label: 'Checks failed', tone: 'failed' },
    warning: { label: 'Checks passed with warnings', tone: 'waiting' },
}

/** The vote whose button the user can press without the menu while the user has not voted. */
const FIRST_VOTE = 'approve'

/** The look of a part of the readiness line. */
export type ReadinessTone = 'ready' | 'waiting' | 'blocked' | 'failed' | 'neutral'

/** The first part of the readiness line: whether the provider can merge the pull request now. */
export interface ReadinessSummary {
    label: string
    tone: ReadinessTone
    icon: string
    /** The reasons that block the merge, as the merge status lists them. */
    blockers: string[]
    /** The blockers counted by their status, such as "1 rejected, 3 queued", or empty without a blocker. */
    counts: string
}

/** The vote as the vote button shows it once the user has cast it, such as Approved. */
export function castVoteLabel(vote: string): string {
    return CAST_LABELS[vote] ?? vote
}

/** The icon of a vote in the vote button and the menu. */
export function voteIcon(vote: string): string {
    return VOTE_ICONS[vote] ?? 'fi fi-rr-check'
}

/**
 * The votes of the menu in the order of the provider. The reset withdraws a vote, so the menu lists it only while the
 * user has voted.
 */
export function menuVotes(votes: readonly PullRequestVoteOption[], shownVote: string | null): PullRequestVoteOption[] {
    return votes.filter((vote) => vote.name !== 'reset' || shownVote !== null)
}

/**
 * The reason that applies to the whole menu: when no vote of the menu is available and every vote carries the same
 * message, such as on a merged pull request or on the user's own pull request on GitHub and Forgejo, the menu shows the
 * message once.
 */
export function sharedVoteReason(votes: readonly PullRequestVoteOption[]): string | null {
    if (votes.length === 0 || votes.some((vote) => vote.available)) return null
    const message = votes[0]!.message
    return message && votes.every((vote) => vote.message === message) ? message : null
}

/**
 * Why the user can cast none of the votes of the menu, such as on an Azure DevOps draft or on the user's own pull request
 * on GitHub and Forgejo, or null while a vote is available. The vote button is disabled then, and the readiness line
 * shows the reason.
 */
export function unavailableVoteReason(votes: readonly PullRequestVoteOption[]): string | null {
    if (votes.length === 0 || votes.some((vote) => vote.available)) return null
    return sharedVoteReason(votes) ?? votes.find((vote) => vote.message)?.message ?? 'You cannot vote on this pull request now.'
}

/**
 * The vote that the main part of the vote button casts: Approve while the user has not voted, when the provider offers
 * it and the user can cast it. Otherwise the main part opens the menu, and null is returned.
 */
export function directVote(votes: readonly PullRequestVoteOption[], shownVote: string | null): PullRequestVoteOption | null {
    if (shownVote !== null) return null
    const first = votes.find((vote) => vote.name === FIRST_VOTE)
    return first?.available && !first.requiresText ? first : null
}

/** Whether a refusal of a vote comes with the link to the Source control accounts of the settings. */
export function offersVoteSettingsLink(code: string | null | undefined): boolean {
    return offersSettingsLink(code) || code === 'token_permission'
}

/**
 * The note on the approval of the author, such as an approval that the branch policy of Azure DevOps does not count.
 * The access carries it as the message of the available approval.
 */
export function authorNote(access: Pick<PullRequestActionAccess, 'votes'> | null): string | null {
    const approve = access?.votes.find((vote) => vote.name === FIRST_VOTE)
    return approve?.available && approve.message ? approve.message : null
}

/** A blocker as the readiness line lists it: its text without a closing period, with the status of the provider. */
export function blockerText(blocker: PullRequestReadinessBlocker): string {
    const name = blocker.name.trim().replace(/\.$/, '')
    if (!blocker.status) return name
    return `${name} (${STATUS_LABELS[blocker.status.toLowerCase()] ?? blocker.status})`
}

/**
 * Whether the provider can merge the pull request now, with the blockers. A merged or closed pull request has no such
 * part, because the state badge of the header shows its state. A conflict is named by the label, so the list of
 * blockers leaves the conflict out. The list also leaves out the kinds in `omitted`, because another part of the
 * readiness line shows them, such as the draft in the reason against the merge.
 */
export function readinessSummary(readiness: PullRequestReadiness | null, omitted: readonly string[] = []): ReadinessSummary | null {
    if (!readiness || readiness.state === 'merged' || readiness.state === 'closed') return null
    const part = (label: string, tone: ReadinessTone, icon: string, kinds: (blocker: PullRequestReadinessBlocker) => boolean): ReadinessSummary => {
        const shown = readiness.blockers.filter((blocker) => !omitted.includes(blocker.kind) && kinds(blocker))
        return { label, tone, icon, blockers: shown.map(blockerText), counts: blockerCounts(shown) }
    }
    switch (readiness.mergeability) {
        case 'mergeable':
            return part('Ready to merge', 'ready', 'fi fi-rr-check-circle', () => false)
        case 'conflicts':
            return part('Merge conflicts', 'failed', 'fi fi-rr-code-merge', (blocker) => blocker.kind !== 'conflicts')
        case 'checking':
            return part('Checking mergeability', 'waiting', 'fi fi-rr-hourglass-start', () => true)
        case 'blocked':
            return part('Blocked', 'blocked', 'fi fi-rr-ban', () => true)
        default:
            return part('Mergeability not reported', 'neutral', 'fi fi-rr-info', () => true)
    }
}

/**
 * The blockers counted by their status, such as "1 rejected, 3 queued". Blockers without a status are counted as
 * "other" beside blockers with a status, and as blockers when no blocker has a status.
 */
export function blockerCounts(blockers: readonly PullRequestReadinessBlocker[]): string {
    const counts = new Map<string, number>()
    let withoutStatus = 0
    for (const blocker of blockers) {
        if (!blocker.status) {
            withoutStatus += 1
            continue
        }
        const label = STATUS_LABELS[blocker.status.toLowerCase()] ?? blocker.status
        counts.set(label, (counts.get(label) ?? 0) + 1)
    }
    const parts = [...counts.entries()].map(([label, count]) => `${count} ${label}`)
    if (withoutStatus > 0) {
        parts.push(parts.length > 0 ? `${withoutStatus} other` : `${withoutStatus} ${withoutStatus === 1 ? 'blocker' : 'blockers'}`)
    }
    return parts.join(', ')
}

/** The combined state of the checks of the head commit as the readiness line names it, or null without one. */
export function checksSummary(checksState: string | null | undefined): { label: string; tone: ReadinessTone } | null {
    if (!checksState) return null
    return CHECKS_LABELS[checksState.toLowerCase()] ?? { label: `Checks ${checksState}`, tone: 'neutral' }
}
