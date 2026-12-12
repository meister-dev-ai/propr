// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { lineCommentLabel } from '@/features/pull-requests/pullRequestCommentRules'
import type { PullRequestVoteOption } from '@/services/pullRequestActionsService'
import type { PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'

/** The refusals of a comment on lines that a general comment avoids. */
export const LINE_REFUSALS: ReadonlySet<string> = new Set(['revision_changed', 'line_outside_diff', 'anchor_refused'])

/** The place of a draft as the dialog names it, such as "src/cart.ts, line 12", "Reply to a thread" or "General comment". */
export function draftPlace(draft: Pick<PullRequestReviewDraft, 'kind' | 'anchor'>): string {
    const anchor = draft.anchor
    if (draft.kind === 'line' && anchor?.path && anchor.line) {
        const lines = lineCommentLabel({ side: anchor.side === 'old' ? 'old' : 'new', line: anchor.line, startLine: anchor.startLine ?? null })
        return `${anchor.path}, ${lines}`
    }
    if (draft.kind === 'reply') return 'Reply to a thread'
    if (draft.kind === 'status') return 'Status of a thread'
    return 'General comment'
}

/**
 * The label of the button that submits the review, with the number of drafts that ProPR posts. Without such a draft, the
 * button is disabled and names no number.
 */
export function submitLabel(count: number): string {
    if (count === 0) return 'Post comments'
    return count === 1 ? 'Post 1 comment' : `Post ${count} comments`
}

/** The votes that the user can cast together with the review. Revoking a vote is no part of a review. */
export function reviewVotes(votes: readonly PullRequestVoteOption[]): PullRequestVoteOption[] {
    return votes.filter((vote) => vote.available && vote.name !== 'reset')
}

/** Why a review with an open editor waits: ProPR would post the stored text and not the text of the editor. */
export const OPEN_EDIT_REASON = 'Save or cancel the open edit of a draft first.'
