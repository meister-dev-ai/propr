// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { activityText, EMPTY_CONVERSATION_FILTERS, matchesDraft, statusGroup } from '@/features/pull-requests/pullRequestConversation'

describe('statusGroup', () => {
  it('counts active and pending threads as open and every other status as resolved', () => {
    expect(['Active', 'active', 'Pending'].map(statusGroup)).toEqual(['open', 'open', 'open'])
    expect(['Fixed', 'WontFix', 'Closed', 'ByDesign'].map(statusGroup)).toEqual(['resolved', 'resolved', 'resolved', 'resolved'])
  })

  it('places a thread without a status in neither group', () => {
    expect(statusGroup(null)).toBeNull()
    expect(statusGroup('')).toBeNull()
  })
})

describe('matchesDraft', () => {
  const matches = (filters: Partial<typeof EMPTY_CONVERSATION_FILTERS> = {}, place: Parameters<typeof matchesDraft>[3] = { kind: 'all' }) =>
    matchesDraft('Good work overall.', 'alice', { ...EMPTY_CONVERSATION_FILTERS, ...filters }, place)

  it('shows a general draft as an open comment of the user in the general discussion', () => {
    expect([matches(), matches({ selection: 'open' }), matches({ author: 'people' }), matches({ query: 'good' })]).toEqual([true, true, true, true])
    expect(matches({}, { kind: 'general' })).toBe(true)
  })

  it('leaves the draft out of another selection, author, search or place', () => {
    expect([matches({ selection: 'activity' }), matches({ selection: 'resolved' }), matches({ author: 'propr' }), matches({ query: 'rounding' })]).toEqual([false, false, false, false])
    expect(matches({}, { kind: 'file', path: 'src/cart.ts' })).toBe(false)
  })
})

describe('activityText', () => {
  it('writes the votes of Azure DevOps as words', () => {
    const text = (vote: string) => activityText({ body: `Bob Example voted ${vote}`, authorDisplayName: 'Bob Example' })

    expect(['10', '5', '0', '-5', '-10'].map(text)).toEqual([
      'Bob Example approved',
      'Bob Example approved with suggestions',
      'Bob Example reset the vote',
      'Bob Example is waiting for the author',
      'Bob Example rejected',
    ])
    expect(text('7')).toBe('Bob Example voted 7')
  })

  it('puts the author in front of a text that does not name it and escapes markdown in the name', () => {
    expect(activityText({ body: 'added 1 commit', authorDisplayName: 'Alice Example' })).toBe('Alice Example added 1 commit')
    expect(activityText({ body: 'approved this merge request', authorDisplayName: 'dev_ops*' })).toBe('dev\\_ops\\* approved this merge request')
    expect(activityText({ body: 'Alice Example merged the branch', authorDisplayName: 'Alice Example' })).toBe('Alice Example merged the branch')
    expect(activityText({ body: 'closed', authorDisplayName: '' })).toBe('closed')
  })
})
