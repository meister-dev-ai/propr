// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { DiffLineTarget, DiffSide } from '@/features/job-protocol/components/diffLineAnchor'
import type { BrowserFile } from '@/features/reviews/composables/useRetainedPrData'

/** The lines of a file that a new thread comments on, as the file browser passes them to the line composer. */
export interface LineCommentTarget extends DiffLineTarget {
    /** The first line of a range on the same side, or null for one line. */
    startLine: number | null
    /** The column of the first selected character, from 1, or null. */
    startColumn: number | null
    /** The column after the last selected character, from 1, or null. */
    endColumn: number | null
    /** The selected text that the comment quotes, or null for a line chosen with the button at its number. */
    quote: string | null
    /** The note about a quote that holds less than the selection, or null. */
    quoteNote: string | null
    /** The number of selected lines; 0 for a line chosen with the button at its number. */
    selectedLines: number
    /** For a range, the whole text of each of its lines from the first to the last; absent or null for one line. */
    rangeTexts?: string[] | null
}

/** The open line composer, as the file browser places it in the diff of its file. */
export interface BrowserLineComposer {
    path: string
    side: DiffSide
    line: number
    /** The text of the line, against which the diff of new commits is checked. */
    text: string
    /** For a range, the text of each of its lines, against which the diff of new commits is checked as well. */
    rangeTexts?: string[] | null
    /** The revision of the diff in which the user chose the line. */
    revisionKey: string
    /** False after new commits removed the line: the composer stands above the diff of the file. */
    placed: boolean
}

/** A comment of the user on a line that the conversation does not list: confirmed by the provider, or a draft of the review. */
export interface BrowserPendingLineComment {
    /** The number of a comment that the provider confirmed, or the identifier of a draft of the user's review. */
    id: number | string
    side: DiffSide
    line: number
}

/**
 * The comments of the user on lines of the shown files, as the file browser offers and places them. The functions read
 * reactive state, so a template that calls them updates with the comments.
 */
export interface BrowserLineComments {
    /** Whether the diff of the file takes comments on its lines. */
    enabled: (file: BrowserFile) => boolean
    /** The open line composer, or null. */
    composer: () => BrowserLineComposer | null
    /** True while the line composer of the file holds text, which keeps a reviewed file open. */
    holdsDraft: (path: string) => boolean
    /** Opens the line composer at the chosen lines of the file. */
    open: (file: BrowserFile, target: LineCommentTarget) => void
    /** Reports whether the diff of a new revision still holds the line of the composer with the same text. */
    place: (revisionKey: string, found: boolean) => void
    /**
     * Reports whether the file browser shows the open line composer outside its line: above the diff of its file or above
     * the file list. Such a composer moves with its draft to the lines that the user chooses next, without the question
     * whether to discard the draft.
     */
    outside: (outside: boolean) => void
    /** The comments on lines of the file that the conversation does not list yet. */
    pending: (path: string) => BrowserPendingLineComment[]
}
