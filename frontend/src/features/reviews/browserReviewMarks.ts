// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

/**
 * The files that the user marked as reviewed, as the file browser shows and changes them. The functions read reactive
 * state, so a template that calls them updates with the marks.
 */
export interface BrowserReviewMarks {
    /** True when the user can mark files: the marks are loaded and the browser shows the files of a known head commit. */
    canMark: () => boolean
    /** True when the user marked the file as reviewed and the mark still applies. */
    isReviewed: (path: string) => boolean
    /** True when the user marked the file as reviewed and the file changed since then. */
    isOutdated: (path: string) => boolean
    /** Marks the files as reviewed, or removes their marks. */
    toggle: (paths: string[], reviewed: boolean) => void
}

/** Whether all, some or none of a group of files are reviewed. */
export type ReviewedState = 'all' | 'some' | 'none'

export function reviewedState(marks: BrowserReviewMarks, paths: string[]): ReviewedState {
    const reviewed = paths.filter((path) => marks.isReviewed(path)).length
    if (reviewed === 0) return 'none'
    return reviewed === paths.length ? 'all' : 'some'
}
