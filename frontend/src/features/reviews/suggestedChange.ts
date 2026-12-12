// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { ComputedRef, InjectionKey } from 'vue'
import { diffArrays, diffWordsWithSpace } from 'diff'
import { mergeStreams, nodeStream } from 'diff2html/lib/ui/js/highlight.js-helpers.js'

/**
 * The lines of the file at the head commit that the shown diff holds, by line number. The diff section of a file
 * provides them, so a suggested change in a thread of the file can show the lines that it replaces.
 */
export const DIFF_LINES: InjectionKey<ComputedRef<ReadonlyMap<number, string>>> = Symbol('diff-lines')

/** The lines of a thread on the new side: its line, and for a range its first line. */
export interface ThreadLines {
    line?: number | null
    startLine?: number | null
}

// GitLab names the lines above and below the line of the comment that a suggestion replaces: `suggestion:-1+2`.
const GITLAB_RANGE = /^suggestion:-(\d+)\+(\d+)$/i

/**
 * The lines that a suggested change replaces, from the first to the last. A fence named `suggestion` replaces the lines
 * of the thread, and on GitLab the lines that its range adds around the line of the thread. Returns null for a thread
 * without a line on the new side, and for a fix of ProPR in the language of the file, which the provider does not apply
 * to the lines of the thread.
 */
export function replacedRange(info: string, thread: ThreadLines): { first: number, last: number } | null {
    const line = thread.line
    if (line == null || line < 1) return null
    const gitLab = GITLAB_RANGE.exec(info.trim())
    if (gitLab) return { first: Math.max(1, line - Number(gitLab[1])), last: line + Number(gitLab[2]) }
    if (info.trim().toLowerCase() !== 'suggestion') return null
    const first = thread.startLine != null && thread.startLine >= 1 && thread.startLine < line ? thread.startLine : line
    return { first, last: line }
}

/** The text of the replaced lines, or null when the diff does not hold every one of them. */
export function replacedLines(range: { first: number, last: number } | null, lines: ReadonlyMap<number, string>): string[] | null {
    if (!range) return null
    const texts: string[] = []
    for (let line = range.first; line <= range.last; line += 1) {
        const text = lines.get(line)
        if (text === undefined) return null
        texts.push(text)
    }
    return texts
}

/** A part of a changed line: text that both lines share, or text that only this line holds. */
export interface LineSegment {
    text: string
    changed: boolean
}

/** A row of the diff of a suggested change, with the changed words of a changed line. */
export interface SuggestionRow {
    kind: 'context' | 'removed' | 'added'
    text: string
    /** The parts of a line that replaces another line, or that another line replaces; null for other lines. */
    segments: LineSegment[] | null
}

// The most word edits between two lines that the diff marks. Two lines that differ more show as a removed and an
// added line without word marks.
const MAXIMUM_WORD_EDITS = 200
// The most line edits between the replaced and the suggested lines that the diff looks for. A change that needs more
// shows every replaced line as removed and every suggested line as added, so a large suggestion does not hold up the
// page.
const MAXIMUM_LINE_EDITS = 200

function wordSegments(before: string, after: string): { before: LineSegment[], after: LineSegment[] } | null {
    const changes = diffWordsWithSpace(before, after, { maxEditLength: MAXIMUM_WORD_EDITS })
    if (!changes) return null
    return {
        before: changes.filter(change => !change.added).map(change => ({ text: change.value, changed: change.removed })),
        after: changes.filter(change => !change.removed).map(change => ({ text: change.value, changed: change.added })),
    }
}

/**
 * The rows of the diff between the replaced lines and the suggested lines. The removed and the added lines of one change
 * are paired by position, and each pair carries its changed words.
 */
export function suggestionRows(replaced: readonly string[], suggested: readonly string[]): SuggestionRow[] {
    const changes = diffArrays([...replaced], [...suggested], { maxEditLength: MAXIMUM_LINE_EDITS })
    if (!changes) {
        return [
            ...replaced.map(text => ({ kind: 'removed' as const, text, segments: null })),
            ...suggested.map(text => ({ kind: 'added' as const, text, segments: null })),
        ]
    }
    const rows: SuggestionRow[] = []
    let removed: string[] = []
    let added: string[] = []
    const flush = () => {
        const pairs = removed.map((text, index) => (index < added.length ? wordSegments(text, added[index]!) : null))
        rows.push(...removed.map((text, index) => ({ kind: 'removed' as const, text, segments: pairs[index]?.before ?? null })))
        rows.push(...added.map((text, index) => ({ kind: 'added' as const, text, segments: pairs[index]?.after ?? null })))
        removed = []
        added = []
    }
    for (const change of changes) {
        if (change.removed) removed.push(...change.value)
        else if (change.added) added.push(...change.value)
        else {
            flush()
            rows.push(...change.value.map(text => ({ kind: 'context' as const, text, segments: null })))
        }
    }
    flush()
    return rows
}

/**
 * The HTML of a line of the diff of a suggested change: its highlighted tokens, when the grammar has loaded, and its
 * changed words in `ins` or `del` elements. highlight.js escapes the tokens; the text of the marks is set as text. The
 * merge helper of diff2html, which also keeps the word marks of the diffs, closes and opens the token spans around
 * the marks.
 */
export function suggestionLineHtml(text: string, tokens: string | null, segments: readonly LineSegment[] | null, mark: 'ins' | 'del'): string {
    if (tokens !== null && !segments) return tokens
    const marks = document.createElement('span')
    for (const segment of segments ?? [{ text, changed: false }]) {
        if (!segment.changed) {
            marks.append(segment.text)
            continue
        }
        const marked = document.createElement(mark)
        marked.textContent = segment.text
        marks.append(marked)
    }
    if (tokens === null || !tokens.includes('<')) return marks.innerHTML
    const highlighted = document.createElement('span')
    highlighted.innerHTML = tokens
    return mergeStreams(nodeStream(marks), nodeStream(highlighted), text)
}
