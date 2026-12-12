// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { replacedLines, replacedRange, suggestionLineHtml, suggestionRows } from '@/features/reviews/suggestedChange'

describe('replacedRange', () => {
  it('replaces the line of the thread, or the lines of its range', () => {
    expect(replacedRange('suggestion', { line: 12 })).toEqual({ first: 12, last: 12 })
    expect(replacedRange('suggestion', { line: 12, startLine: 10 })).toEqual({ first: 10, last: 12 })
    expect(replacedRange('Suggestion', { line: 12, startLine: 12 })).toEqual({ first: 12, last: 12 })
  })

  it('adds the lines above and below that a GitLab range names', () => {
    expect(replacedRange('suggestion:-1+2', { line: 12 })).toEqual({ first: 11, last: 14 })
    expect(replacedRange('suggestion:-5+0', { line: 3 })).toEqual({ first: 1, last: 3 })
  })

  it('returns null without a line on the new side and for a fence in a language', () => {
    expect(replacedRange('suggestion', { line: null })).toBeNull()
    expect(replacedRange('suggestion', {})).toBeNull()
    expect(replacedRange('typescript', { line: 12 })).toBeNull()
  })
})

describe('replacedLines', () => {
  const lines = new Map([[10, 'a'], [11, 'b'], [13, 'd']])

  it('returns the text of the replaced lines', () => {
    expect(replacedLines({ first: 10, last: 11 }, lines)).toEqual(['a', 'b'])
  })

  it('returns null when the diff does not hold every replaced line', () => {
    expect(replacedLines({ first: 11, last: 13 }, lines)).toBeNull()
    expect(replacedLines(null, lines)).toBeNull()
  })
})

describe('suggestionRows', () => {
  it('marks the changed words of a replaced line and keeps the unchanged lines as context', () => {
    const rows = suggestionRows(['const a = 1', 'return total'], ['const a = 1', 'return Math.abs(sum)'])

    expect(rows.map(row => [row.kind, row.text])).toEqual([
      ['context', 'const a = 1'],
      ['removed', 'return total'],
      ['added', 'return Math.abs(sum)'],
    ])
    expect(rows[0]!.segments).toBeNull()
    expect(rows[1]!.segments?.filter(segment => segment.changed).map(segment => segment.text)).toEqual(['total'])
    expect(rows[2]!.segments?.filter(segment => segment.changed).map(segment => segment.text)).toEqual(['Math.abs(sum)'])
    expect(rows[2]!.segments?.map(segment => segment.text).join('')).toBe('return Math.abs(sum)')
  })

  it('pairs removed and added lines by position and leaves the remaining lines without word marks', () => {
    const rows = suggestionRows(['one', 'two'], ['uno', 'dos', 'tres'])

    expect(rows.map(row => row.kind)).toEqual(['removed', 'removed', 'added', 'added', 'added'])
    expect(rows.map(row => row.segments !== null)).toEqual([true, true, true, true, false])
  })

  it('shows a deletion as removed lines and an insertion as added lines', () => {
    expect(suggestionRows(['a', 'b'], []).map(row => row.kind)).toEqual(['removed', 'removed'])
    expect(suggestionRows(['a'], ['a', 'b']).map(row => [row.kind, row.text])).toEqual([['context', 'a'], ['added', 'b']])
  })

  it('shows every replaced line as removed and every suggested line as added when the lines differ too much to compare', () => {
    const replaced = Array.from({ length: 300 }, (_, index) => `const old${index} = ${index}`)
    const suggested = Array.from({ length: 300 }, (_, index) => `let new${index} = ${index}`)

    const rows = suggestionRows(replaced, suggested)

    expect(rows).toHaveLength(600)
    expect(rows.slice(0, 300).every(row => row.kind === 'removed')).toBe(true)
    expect(rows.slice(300).every(row => row.kind === 'added')).toBe(true)
    expect(rows.every(row => row.segments === null)).toBe(true)
    expect(rows[300]!.text).toBe('let new0 = 0')
  })
})

describe('suggestionLineHtml', () => {
  it('escapes the text and marks the changed words', () => {
    const html = suggestionLineHtml('if (a < b)', null, [{ text: 'if (a ', changed: false }, { text: '< b', changed: true }, { text: ')', changed: false }], 'ins')

    expect(html).toBe('if (a <ins>&lt; b</ins>)')
  })

  it('keeps the tokens of highlight.js and closes them around the marks', () => {
    const tokens = '<span class="hljs-keyword">return</span> total'
    const html = suggestionLineHtml('return total', tokens, [{ text: 'ret', changed: false }, { text: 'urn total', changed: true }], 'del')
    const container = document.createElement('div')
    container.innerHTML = html

    expect(container.textContent).toBe('return total')
    expect([...container.querySelectorAll('del')].map(mark => mark.textContent).join('')).toBe('urn total')
    expect([...container.querySelectorAll('.hljs-keyword')].map(token => token.textContent).join('')).toBe('return')
  })

  it('returns the tokens of a line without changed words as they are', () => {
    expect(suggestionLineHtml('a', '<span class="hljs-title">a</span>', null, 'ins')).toBe('<span class="hljs-title">a</span>')
  })
})
