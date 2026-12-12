// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

/** The side of a diff line: `new` for the file at the head, `old` for the file at the base. */
export type DiffSide = 'new' | 'old'

/**
 * A line of a drawn diff that takes a comment. An added line and a context line are on the side `new`, and a context
 * line carries its line on the old side as well, because GitLab anchors a context line on both lines. A removed line is
 * on the side `old`.
 */
export interface DiffLineTarget {
    side: DiffSide
    line: number
    /** For a context line, its line on the old side; otherwise null. */
    oldLine: number | null
    /** The text of the line without the prefix of the diff. */
    text: string
}

/** The lines of a selection in a drawn diff, as a comment anchors on them. */
export interface DiffSelectionTarget extends DiffLineTarget {
    /** The first line of a range on the same side, or null for one line. */
    startLine: number | null
    /** The column of the first selected character, from 1, or null. */
    startColumn: number | null
    /** The column after the last selected character, from 1, or null. */
    endColumn: number | null
    /** The selected text of each selected line, without the line numbers and the prefixes of the diff. */
    lines: string[]
    /**
     * For a range, the whole text of each of its lines from the first to the last, against which the diff of new commits
     * is checked; null for one line.
     */
    rangeTexts: string[] | null
}

/** The longest quote of a selection that ProPR accepts, in characters. */
export const QUOTE_LIMIT = 1_500

/** A quote of a selection, cut to the longest quote that ProPR accepts. */
export interface SelectionQuote {
    text: string
    /** The note about a quote that holds less than the selection, or null when it holds all of it. */
    note: string | null
}

interface RowLines {
    oldLine: number | null
    newLine: number | null
    code: HTMLElement | null
}

const CODE_ROWS = '.d2h-diff-tbody > tr:not(.d2h-inline-thread-row)'

function numberIn(element: Element | null | undefined): number | null {
    const text = element?.textContent?.trim()
    const number = text ? Number(text) : Number.NaN
    return Number.isInteger(number) && number > 0 ? number : null
}

/** The code rows of the two tables of a Split diff, and the position of each row in its table. */
interface SplitRows {
    tables: [Element[], Element[]]
    positions: Map<Element, number>
}

/**
 * Reads the line numbers of rows that diff2html drew. In the Unified layout a row holds both numbers. In the Split layout
 * each side is a table of its own, and a context row takes the number of the other side from the row at the same
 * position in the other table. The reader collects the rows of both tables and their positions once per diff, and only
 * for a context row, so reading the rows of a large selection takes linear time.
 */
function rowLinesReader(): (row: Element) => RowLines {
    const collected = new Map<Element, SplitRows>()
    function splitRowsOf(files: Element): SplitRows {
        const known = collected.get(files)
        if (known) return known
        const [left = [], right = []] = [...files.querySelectorAll(':scope > .d2h-file-side-diff')]
            .map((side) => [...side.querySelectorAll(CODE_ROWS)])
        const positions = new Map<Element, number>()
        left.forEach((row, index) => positions.set(row, index))
        right.forEach((row, index) => positions.set(row, index))
        const rows: SplitRows = { tables: [left, right], positions }
        collected.set(files, rows)
        return rows
    }
    return (row) => {
        const code = row.querySelector<HTMLElement>('.d2h-code-line-ctn')
        const unified = row.querySelector('.d2h-code-linenumber')
        if (unified) return { oldLine: numberIn(unified.querySelector('.line-num1')), newLine: numberIn(unified.querySelector('.line-num2')), code }
        const cell = row.querySelector('.d2h-code-side-linenumber')
        const number = numberIn(cell)
        if (!cell || number === null) return { oldLine: null, newLine: null, code }
        const side = row.closest('.d2h-file-side-diff')
        const files = row.closest('.d2h-files-diff')
        const left = !!side && files?.querySelector(':scope > .d2h-file-side-diff') === side
        const context = cell.classList.contains('d2h-cntx')
        let besideNumber: number | null = null
        if (context && files) {
            const split = splitRowsOf(files)
            const index = split.positions.get(row)
            besideNumber = index === undefined ? null : numberIn(split.tables[left ? 1 : 0][index]?.querySelector('.d2h-code-side-linenumber'))
        }
        return left
            ? { oldLine: number, newLine: context ? besideNumber : null, code }
            : { oldLine: context ? besideNumber : null, newLine: number, code }
    }
}

function targetOf(lines: RowLines): DiffLineTarget | null {
    const text = lines.code?.textContent ?? ''
    if (lines.newLine !== null) return { side: 'new', line: lines.newLine, oldLine: lines.oldLine, text }
    if (lines.oldLine !== null) return { side: 'old', line: lines.oldLine, oldLine: null, text }
    return null
}

/** The line of a drawn row that takes a comment, or null for a hunk header, an empty placeholder or another row. */
export function rowLineTarget(row: Element): DiffLineTarget | null {
    if (row.classList.contains('d2h-inline-thread-row')) return null
    return targetOf(rowLinesReader()(row))
}

/** The cell that holds the line numbers of a drawn row. */
export function lineNumberCell(row: Element): HTMLElement | null {
    return row.querySelector<HTMLElement>('.d2h-code-linenumber, .d2h-code-side-linenumber')
}

/** The code row of a diff that holds the node, or null outside the rows of the diff. */
function codeRowOf(node: Node, root: Element): Element | null {
    const element = node instanceof Element ? node : node.parentElement
    const row = element?.closest('tr')
    if (!row || !root.contains(row) || !row.parentElement?.classList.contains('d2h-diff-tbody')) return null
    return row.classList.contains('d2h-inline-thread-row') ? null : row
}

/** The selected part of the text of an element. */
function selectedText(element: HTMLElement, range: Range): string {
    if (!range.intersectsNode(element)) return ''
    const part = element.ownerDocument.createRange()
    part.selectNodeContents(element)
    if (part.comparePoint(range.startContainer, range.startOffset) === 0) part.setStart(range.startContainer, range.startOffset)
    if (part.comparePoint(range.endContainer, range.endOffset) === 0) part.setEnd(range.endContainer, range.endOffset)
    return part.toString()
}

/** The number of characters of the element before a point of the selection: 0 before the element, all after it. */
function offsetIn(element: HTMLElement, container: Node, offset: number): number {
    const before = element.ownerDocument.createRange()
    before.selectNodeContents(element)
    const position = before.comparePoint(container, offset)
    if (position !== 0) return position < 0 ? 0 : element.textContent?.length ?? 0
    before.setEnd(container, offset)
    return before.toString().length
}

/**
 * The lines of a selection in one drawn diff, or null when the selection does not lie in the rows of the diff or ends on
 * a row without a line. The anchor is the last selected line. The selection becomes a range when every selected row has
 * a line on that side and the lines follow each other; a hunk header or an empty placeholder between them ends the
 * range, as does a selection over both sides. Any other selection is a comment on its last line.
 */
export function selectionTarget(selection: Selection, root: Element): DiffSelectionTarget | null {
    if (selection.isCollapsed || selection.rangeCount === 0) return null
    const range = selection.getRangeAt(0)
    const startRow = codeRowOf(range.startContainer, root)
    let endRow = codeRowOf(range.endContainer, root)
    if (!startRow || !endRow) return null
    const rows = [...root.querySelectorAll(CODE_ROWS)]
    const first = rows.indexOf(startRow)
    let last = rows.indexOf(endRow)
    if (first < 0 || last < first) return null
    const rowLines = rowLinesReader()
    // A selection that ends at the start of a row, as a triple click leaves it, ends on the row before.
    const endCode = rowLines(endRow).code
    if (last > first && (!endCode || selectedText(endCode, range) === '')) {
        last -= 1
        endRow = rows[last]!
    }
    const selected = rows.slice(first, last + 1).map((row) => rowLines(row))
    const end = selected.at(-1)!
    const target = targetOf(end)
    if (!target) return null
    const side = end.newLine === null ? 'oldLine' : 'newLine'
    const start = selected[0]![side]
    const contiguous = start !== null && selected.every((row, index) => row[side] === start + index)
    const multiLine = contiguous && selected.length > 1
    const lines = selected.filter((row) => row.code && (row.oldLine !== null || row.newLine !== null)).map((row) => selectedText(row.code!, range))
    let startColumn: number | null = null
    let endColumn: number | null = null
    if (contiguous && selected[0]!.code && end.code) {
        startColumn = offsetIn(selected[0]!.code, range.startContainer, range.startOffset) + 1
        endColumn = offsetIn(end.code, range.endContainer, range.endOffset) + 1
        if (selected.length === 1 && startColumn >= endColumn) {
            startColumn = null
            endColumn = null
        }
    }
    return {
        ...target,
        startLine: multiLine ? start : null,
        startColumn,
        endColumn,
        lines,
        rangeTexts: multiLine ? selected.map((row) => row.code?.textContent ?? '') : null,
    }
}

/**
 * The quote of the selected lines. A quote above the limit holds the whole lines that fit, and a single line above the
 * limit is cut at the limit.
 */
export function selectionQuote(lines: readonly string[], limit = QUOTE_LIMIT): SelectionQuote {
    const whole = lines.join('\n')
    if (whole.length <= limit) return { text: whole, note: null }
    // The end of each line within the joined quote grows with every line, so the lines that end within the limit fit.
    let total = -1
    const ends = lines.map((line) => (total += line.length + 1))
    const kept = ends.filter((end) => end <= limit).length
    if (kept === 0) {
        return { text: (lines[0] ?? '').slice(0, limit), note: `The quote holds the first ${limit.toLocaleString('en-US')} characters of the selected line.` }
    }
    return { text: lines.slice(0, kept).join('\n'), note: `The quote holds the first ${kept} of ${lines.length} selected lines.` }
}
