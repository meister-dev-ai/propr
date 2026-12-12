// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { diffHunks, newSideLines } from '@/features/reviews/unifiedDiff'

const DIFF = [
  'diff --git a/README.md b/README.md',
  '--- a/README.md',
  '+++ b/README.md',
  '@@ -1,3 +1,3 @@',
  ' # Shop',
  '-Old text.',
  '+New text.',
  ' ',
  '@@ -20,2 +20,3 @@',
  ' Last part.',
  '+Added line.',
  ' End',
  '\\ No newline at end of file',
].join('\n')

describe('diffHunks', () => {
  it('reads the lines of each hunk with their kind and their numbers on both sides', () => {
    const hunks = diffHunks(DIFF)

    expect(hunks).toHaveLength(2)
    expect(hunks[0]!.lines).toEqual([
      { kind: 'context', text: '# Shop', oldLine: 1, newLine: 1 },
      { kind: 'removed', text: 'Old text.', oldLine: 2, newLine: null },
      { kind: 'added', text: 'New text.', oldLine: null, newLine: 2 },
      { kind: 'context', text: '', oldLine: 3, newLine: 3 },
    ])
    expect(hunks[1]!.lines.map(line => line.text)).toEqual(['Last part.', 'Added line.', 'End'])
  })

  it('reads a diff that starts with its first hunk', () => {
    expect(diffHunks('@@ -1 +1 @@\n-a\n+b')[0]!.lines.map(line => line.kind)).toEqual(['removed', 'added'])
  })

  it('returns no hunk for an empty diff and for a hunk header without lines', () => {
    expect(diffHunks('')).toEqual([])
    expect(diffHunks(null)).toEqual([])
    expect(diffHunks('@@ -1 +1 @@')).toEqual([])
  })
})

describe('newSideLines', () => {
  it('maps the line numbers of the new side to their text', () => {
    const lines = newSideLines(diffHunks(DIFF))

    expect([...lines.entries()]).toEqual([
      [1, '# Shop'], [2, 'New text.'], [3, ''], [20, 'Last part.'], [21, 'Added line.'], [22, 'End'],
    ])
  })
})
