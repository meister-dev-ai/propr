// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { draftPlace, reviewVotes, submitLabel } from '@/features/pull-requests/pullRequestReviewRules'
import type { PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'

const anchor = (overrides: object) => ({ path: 'src/cart.ts', side: 'new', line: 12, ...overrides }) as PullRequestReviewDraft['anchor']

describe('pull request review rules', () => {
  it('describes the place of each kind of draft', () => {
    expect(draftPlace({ kind: 'line', anchor: anchor({}) })).toBe('src/cart.ts, line 12')
    expect(draftPlace({ kind: 'line', anchor: anchor({ side: 'old', startLine: 10 }) })).toBe('src/cart.ts, old lines 10 to 12')
    expect(draftPlace({ kind: 'reply', anchor: null })).toBe('Reply to a thread')
    expect(draftPlace({ kind: 'status', anchor: null })).toBe('Status of a thread')
    expect(draftPlace({ kind: 'comment', anchor: null })).toBe('General comment')
  })

  it('counts the comments on the submit button and gives no number without a comment', () => {
    expect([0, 1, 3].map(submitLabel)).toEqual(['Post comments', 'Post 1 comment', 'Post 3 comments'])
  })

  it('offers the available votes without the removal of a vote', () => {
    const vote = (name: string, available = true) => ({ name, available }) as Parameters<typeof reviewVotes>[0][number]
    expect(reviewVotes([vote('approve'), vote('reject', false), vote('reset')]).map(({ name }) => name)).toEqual(['approve'])
  })
})
