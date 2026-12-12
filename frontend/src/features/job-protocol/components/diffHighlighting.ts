// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mergeStreams, nodeStream } from 'diff2html/lib/ui/js/highlight.js-helpers.js'
import { highlightLines, languageOfPath, loadHighlighter } from '@/utils/codeHighlighting'

/** A run whose text is longer stays plain, so that one call of highlight.js stays short (about 40 ms for 200 KB). */
export const MAXIMUM_RUN_LENGTH = 200_000

// The time that one slice of the work may take before the browser handles input and rendering again.
const SLICE_MS = 8

/** A line of a run: its text, and the element that shows it, or null where the other side of the diff paints the line. */
interface RunLine {
    text: string
    element: HTMLElement | null
}

/** Consecutive lines of one side of a diff, highlighted in one pass and painted line by line. */
interface Run {
    lines: RunLine[]
    highlight: () => string[]
    html: string[] | null
    next: number
    isCurrent: () => boolean
}

const queue: Run[] = []
let scheduled = false

function lineNumber(row: Element, selector: string): number | null {
    const text = row.querySelector(selector)?.textContent?.trim()
    const number = text ? Number(text) : Number.NaN
    return Number.isInteger(number) ? number : null
}

/**
 * Splits the rows of one side into runs of consecutive line numbers. A run ends at a gap between hunks. Rows without a
 * number of this side, such as hunk headers, empty placeholders and the rows of inline threads, are left out.
 */
function sideRuns(rows: readonly Element[], numberSelector: string, paints: (row: Element) => boolean): RunLine[][] {
    const runs: RunLine[][] = []
    let run: RunLine[] = []
    let previous = Number.NaN
    for (const row of rows) {
        const number = lineNumber(row, numberSelector)
        const code = row.querySelector<HTMLElement>('.d2h-code-line-ctn')
        if (number === null || !code) continue
        if (number !== previous + 1 && run.length > 0) {
            runs.push(run)
            run = []
        }
        run.push({ text: code.textContent ?? '', element: paints(row) ? code : null })
        previous = number
    }
    if (run.length > 0) runs.push(run)
    return runs.filter(lines => lines.some(line => line.element))
}

function rowsOf(table: Element): Element[] {
    return [...table.querySelectorAll(':scope > tbody > tr')]
}

/**
 * The runs of a diff that diff2html drew. The old side and the new side are highlighted apart, because each is a text of
 * its own. In the Split layout each side is a table. In the Unified layout both sides share one table, and a context
 * line, which belongs to both, is painted from the new side.
 */
function runsOf(container: HTMLElement): RunLine[][] {
    const [oldTable, newTable] = container.querySelectorAll('.d2h-file-side-diff .d2h-diff-table')
    if (oldTable && newTable) {
        return [
            ...sideRuns(rowsOf(oldTable), '.d2h-code-side-linenumber', () => true),
            ...sideRuns(rowsOf(newTable), '.d2h-code-side-linenumber', () => true),
        ]
    }
    const rows = [...container.querySelectorAll('.d2h-diff-table')].flatMap(rowsOf)
    return [
        ...sideRuns(rows, '.line-num1', row => lineNumber(row, '.line-num2') === null),
        ...sideRuns(rows, '.line-num2', () => true),
    ]
}

function paintLine(element: HTMLElement, text: string, html: string): void {
    // A line that changed after it was read keeps its content.
    if (text === '' || element.textContent !== text) return
    element.classList.add('hljs')
    if (!html.includes('<')) return
    if (element.childElementCount === 0) {
        element.innerHTML = html
        return
    }
    // The word marks of a changed line are ins and del elements. The merge of diff2html keeps them and closes and opens
    // the token spans around them.
    const tokens = element.ownerDocument.createElement('span')
    tokens.innerHTML = html
    element.innerHTML = mergeStreams(nodeStream(element), nodeStream(tokens), text)
}

// Highlights the run on its first step and then paints lines until the slice ends. Returns whether lines are left.
function step(run: Run, end: number): boolean {
    run.html ??= run.highlight()
    while (run.next < run.lines.length && performance.now() < end) {
        const line = run.lines[run.next]!
        const html = run.html[run.next]
        if (line.element && html !== undefined) paintLine(line.element, line.text, html)
        run.next += 1
    }
    return run.next < run.lines.length
}

function workSlice(): void {
    scheduled = false
    const end = performance.now() + SLICE_MS
    while (queue.length > 0 && performance.now() < end) {
        const run = queue[0]!
        if (!run.isCurrent() || !step(run, end)) queue.shift()
    }
    schedule()
}

function schedule(): void {
    if (scheduled || queue.length === 0) return
    scheduled = true
    if (typeof requestIdleCallback === 'function') requestIdleCallback(workSlice, { timeout: 250 })
    else setTimeout(workSlice, 0)
}

/**
 * Colours the code of a diff that diff2html drew into the container, by the language of the file. The grammar loads
 * first. The runs of all diffs on the page then share one queue, which the browser works through in short slices of
 * idle time. Returns a function that stops the work, for a new drawing of the diff or an unmounted viewer.
 */
export function highlightDiff(container: HTMLElement, filePath: string | null | undefined): () => void {
    const language = languageOfPath(filePath)
    if (!language) return () => {}
    let stopped = false
    const isCurrent = () => !stopped
    void loadHighlighter(language).then(hljs => {
        if (!hljs || stopped) return
        for (const lines of runsOf(container)) {
            const texts = lines.map(line => line.text)
            if (texts.reduce((length, text) => length + text.length + 1, 0) > MAXIMUM_RUN_LENGTH) continue
            queue.push({ lines, highlight: () => highlightLines(hljs, texts, language), html: null, next: 0, isCurrent })
        }
        schedule()
    })
    return () => {
        stopped = true
    }
}
