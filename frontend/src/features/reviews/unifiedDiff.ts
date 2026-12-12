// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { parse } from 'diff2html/lib/diff-parser.js'
import { LineType } from 'diff2html/lib/types.js'

/** A line of a hunk: unchanged, added or removed, with its line numbers on the old and the new side. */
export interface DiffHunkLine {
    kind: 'context' | 'added' | 'removed'
    text: string
    oldLine: number | null
    newLine: number | null
}

/** A hunk of a unified diff: the lines of one changed part of a file and its surrounding lines. */
export interface DiffHunk {
    lines: DiffHunkLine[]
}

const KINDS: Record<LineType, DiffHunkLine['kind']> = {
    [LineType.CONTEXT]: 'context',
    [LineType.INSERT]: 'added',
    [LineType.DELETE]: 'removed',
}

/**
 * The hunks of the unified diff of one file, as the parser of diff2html reads them, which also draws the diff. The diffs
 * of the PR view carry file headers; a diff without them starts with its first hunk. Git's line about a missing final
 * line terminator is no line of the file and is left out, and so is a hunk header without lines.
 */
export function diffHunks(unifiedDiff: string | null | undefined): DiffHunk[] {
    if (!unifiedDiff) return []
    const text = /^@@ /.test(unifiedDiff) ? `--- a/file\n+++ b/file\n${unifiedDiff}` : unifiedDiff
    return (parse(text)[0]?.blocks ?? []).map(block => ({
        lines: block.lines.map(line => ({
            kind: KINDS[line.type],
            text: line.content.slice(1),
            oldLine: line.oldNumber ?? null,
            newLine: line.newNumber ?? null,
        })),
    })).filter(hunk => hunk.lines.length > 0)
}

/** The text of the lines of the file at the head commit that the hunks hold, by line number. */
export function newSideLines(hunks: readonly DiffHunk[]): Map<number, string> {
    const lines = new Map<number, string>()
    for (const line of hunks.flatMap(hunk => hunk.lines)) {
        if (line.newLine !== null) lines.set(line.newLine, line.text)
    }
    return lines
}
