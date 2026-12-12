// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import { html } from 'diff2html'
import { rowLineTarget, selectionQuote, selectionTarget } from '@/features/job-protocol/components/diffLineAnchor'

// Two hunks: the first replaces two lines with three between two context lines, the second replaces one line.
const DIFF = [
    '--- a/src/cart.ts',
    '+++ b/src/cart.ts',
    '@@ -38,4 +38,5 @@',
    '   const subtotal = sum(cart.items)',
    '-  return subtotal',
    '-  // done',
    '+  const discount = applyDiscount(cart)',
    '+  return subtotal - discount',
    '+  // rounded',
    ' }',
    '@@ -60,2 +61,2 @@',
    ' export const limit = 10',
    '-export const rate = 1',
    '+export const rate = 2',
].join('\n')

function draw(layout: 'line-by-line' | 'side-by-side'): HTMLElement {
    const root = document.createElement('div')
    root.innerHTML = html(DIFF, { outputFormat: layout, drawFileList: false, matching: 'lines' })
    document.body.appendChild(root)
    return root
}

/**
 * The rows of a table: the only table in the Unified layout, the old side (0) or the new side (1) in the Split layout.
 * With the matching of lines, the Unified layout draws the first hunk as: header, context 38, added 39, removed 39,
 * added 40, removed 40, added 41, context 41/42. The Split layout draws an empty placeholder on the old side beside the
 * added line 39.
 */
function rows(root: HTMLElement, table = 0): HTMLTableRowElement[] {
    return [...root.querySelectorAll('.d2h-diff-tbody')[table]!.querySelectorAll<HTMLTableRowElement>(':scope > tr')]
}

function code(row: Element): HTMLElement {
    return row.querySelector<HTMLElement>('.d2h-code-line-ctn')!
}

function select(start: [Node, number], end: [Node, number]): Selection {
    const range = document.createRange()
    range.setStart(...start)
    range.setEnd(...end)
    const selection = document.getSelection()!
    selection.removeAllRanges()
    selection.addRange(range)
    return selection
}

const startOf = (row: Element): [Node, number] => [code(row), 0]
const endOf = (row: Element): [Node, number] => [code(row), code(row).childNodes.length]

afterEach(() => {
    document.getSelection()?.removeAllRanges()
    document.body.innerHTML = ''
})

describe('rowLineTarget', () => {
    it('reads added, removed and context rows of the Unified layout', () => {
        const [header, context, added, removed, , , , lastContext] = rows(draw('line-by-line'))

        expect(rowLineTarget(header!)).toBeNull()
        expect(rowLineTarget(context!)).toEqual({ side: 'new', line: 38, oldLine: 38, text: '  const subtotal = sum(cart.items)' })
        expect(rowLineTarget(removed!)).toEqual({ side: 'old', line: 39, oldLine: null, text: '  return subtotal' })
        expect(rowLineTarget(added!)).toMatchObject({ side: 'new', line: 39, oldLine: null })
        expect(rowLineTarget(lastContext!)).toMatchObject({ side: 'new', line: 42, oldLine: 41, text: '}' })
    })

    it('posts a context row of the old side of the Split layout on the new side with both lines', () => {
        const root = draw('side-by-side')
        const left = rows(root, 0)
        const right = rows(root, 1)

        expect(rowLineTarget(left[1]!)).toEqual({ side: 'new', line: 38, oldLine: 38, text: '  const subtotal = sum(cart.items)' })
        expect(rowLineTarget(left[4]!)).toMatchObject({ side: 'old', line: 40, oldLine: null, text: '  // done' })
        expect(rowLineTarget(left[2]!)).toBeNull()
        expect(rowLineTarget(right[4]!)).toMatchObject({ side: 'new', line: 41, oldLine: null })
        expect(rowLineTarget(left[5]!)).toMatchObject({ side: 'new', line: 42, oldLine: 41 })
        expect(rowLineTarget(right[5]!)).toMatchObject({ side: 'new', line: 42, oldLine: 41 })
    })
})

describe('selectionTarget', () => {
    it('turns added lines that follow each other into a range on the new side', () => {
        const root = draw('side-by-side')
        const table = rows(root, 1)
        const target = selectionTarget(select(startOf(table[2]!), endOf(table[4]!)), root)

        expect(target).toMatchObject({ side: 'new', line: 41, startLine: 39, oldLine: null, startColumn: 1, endColumn: '  // rounded'.length + 1 })
        expect(target?.lines).toEqual(['  const discount = applyDiscount(cart)', '  return subtotal - discount', '  // rounded'])
    })

    it('gives the whole text of every line of a range', () => {
        const root = draw('side-by-side')
        const table = rows(root, 1)
        const text = code(table[2]!).firstChild!

        expect(selectionTarget(select([text, 2], endOf(table[3]!)), root)).toMatchObject({
            startLine: 39, line: 40, rangeTexts: ['  const discount = applyDiscount(cart)', '  return subtotal - discount'],
        })
        expect(selectionTarget(select(startOf(rows(root, 0)[1]!), endOf(rows(root, 1)[2]!)), root)).toMatchObject({ startLine: null, rangeTexts: null })
    })

    it('reads a selection over the context rows of the Split layout with as many table scans for 400 rows as for 10', () => {
        function scans(count: number) {
            const lines = Array.from({ length: count }, (_, index) => ` export const item${index + 1} = ${index + 1}`)
            const root = document.createElement('div')
            root.innerHTML = html(['--- a/src/items.ts', '+++ b/src/items.ts', `@@ -1,${count} +1,${count} @@`, ...lines].join('\n'),
                { outputFormat: 'side-by-side', drawFileList: false, matching: 'lines' })
            document.body.appendChild(root)
            const table = rows(root, 1)
            const selection = select(startOf(table[1]!), endOf(table[count]!))
            const spy = vi.spyOn(Element.prototype, 'querySelectorAll')
            const target = selectionTarget(selection, root)
            const calls = spy.mock.calls.length
            spy.mockRestore()
            root.remove()
            return { target, calls }
        }

        const small = scans(10)
        const large = scans(400)

        expect(large.target).toMatchObject({ side: 'new', line: 400, oldLine: 400, startLine: 1 })
        expect(large.calls).toBe(small.calls)
    })

    it('turns removed lines into a range on the old side', () => {
        const root = draw('side-by-side')
        const table = rows(root, 0)

        expect(selectionTarget(select(startOf(table[3]!), endOf(table[4]!)), root)).toMatchObject({ side: 'old', line: 40, startLine: 39 })
    })

    it('posts removed and added lines together on the last line without a range and without columns', () => {
        const root = draw('line-by-line')
        const table = rows(root)
        const target = selectionTarget(select(startOf(table[3]!), endOf(table[4]!)), root)

        expect(target).toMatchObject({ side: 'new', line: 40, startLine: null, startColumn: null, endColumn: null })
        expect(target?.lines).toHaveLength(2)
    })

    it('ends a range at a hunk header', () => {
        const root = draw('line-by-line')
        const table = rows(root)
        const target = selectionTarget(select(startOf(table[7]!), endOf(table[9]!)), root)

        expect(target).toMatchObject({ side: 'new', line: 61, oldLine: 60, startLine: null })
        expect(target?.lines).toEqual(['}', 'export const limit = 10'])
    })

    it('gives the columns of a selection within one line', () => {
        const root = draw('line-by-line')
        const text = code(rows(root)[1]!).firstChild!

        expect(selectionTarget(select([text, 2], [text, 7]), root)).toMatchObject({
            side: 'new', line: 38, oldLine: 38, startLine: null, startColumn: 3, endColumn: 8, lines: ['const'],
        })
    })

    it('ends a selection that stops at the start of a row on the row before', () => {
        const root = draw('line-by-line')
        const table = rows(root)

        expect(selectionTarget(select(startOf(table[2]!), startOf(table[3]!)), root)).toMatchObject({
            side: 'new', line: 39, startLine: null, startColumn: 1, endColumn: '  const discount = applyDiscount(cart)'.length + 1,
        })
    })

    it('posts a selection over both sides of the Split layout on its last line', () => {
        const root = draw('side-by-side')

        expect(selectionTarget(select(startOf(rows(root, 0)[1]!), endOf(rows(root, 1)[2]!)), root)).toMatchObject({ side: 'new', line: 39, startLine: null })
    })

    it('ignores a selection outside the rows of the diff', () => {
        const root = draw('line-by-line')
        const outside = document.createElement('p')
        outside.textContent = 'Elsewhere'
        document.body.appendChild(outside)

        expect(selectionTarget(select([outside.firstChild!, 0], [outside.firstChild!, 4]), root)).toBeNull()
    })
})

describe('selectionQuote', () => {
    it('keeps a quote within the limit', () => {
        expect(selectionQuote(['a', 'b'])).toEqual({ text: 'a\nb', note: null })
    })

    it('keeps the whole lines that fit and names how many', () => {
        expect(selectionQuote(['aaaa', 'bbbb', 'cccc'], 10)).toEqual({ text: 'aaaa\nbbbb', note: 'The quote holds the first 2 of 3 selected lines.' })
    })

    it('cuts a single line above the limit at the limit', () => {
        expect(selectionQuote(['x'.repeat(2000)])).toEqual({ text: 'x'.repeat(1500), note: 'The quote holds the first 1,500 characters of the selected line.' })
    })
})
