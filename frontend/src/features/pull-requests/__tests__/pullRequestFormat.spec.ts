// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { relativeTime, reviewersTitle } from '@/features/pull-requests/pullRequestFormat'

describe('relativeTime', () => {
  const now = new Date('2026-12-04T12:00:00Z')

  it('counts minutes, hours and days, and shows the date beyond 30 days', () => {
    expect(relativeTime('2026-12-04T11:59:30Z', now)).toBe('just now')
    expect(relativeTime('2026-12-04T11:55:00Z', now)).toBe('5 min ago')
    expect(relativeTime('2026-12-04T09:00:00Z', now)).toBe('3 h ago')
    expect(relativeTime('2026-12-03T10:00:00Z', now)).toBe('yesterday')
    expect(relativeTime('2026-11-24T12:00:00Z', now)).toBe('10 days ago')
    expect(relativeTime('2026-10-01T12:00:00Z', now)).toBe(new Date('2026-10-01T12:00:00Z').toLocaleDateString())
    expect(relativeTime(null, now)).toBe('—')
  })
})

describe('reviewersTitle', () => {
  it('lists each reviewer with the vote and marks required reviewers', () => {
    expect(reviewersTitle([
      { person: { login: 'bob', displayName: 'Bob' }, vote: 'approved', isRequired: true },
      { person: { login: 'eve', displayName: 'Eve' }, vote: 'none', isRequired: false },
    ])).toBe('Bob (required) approved\nEve has not voted')
    expect(reviewersTitle([])).toBe('No reviewers')
  })
})
