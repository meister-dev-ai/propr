// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { components } from '@/types'

/**
 * Formats the "X/Y" files-reviewed fraction shared by the review-jobs list and the job-protocol viewer
 * header. Returns null when the in-scope denominator is unknown (not yet fixed at dispatch planning) or
 * zero (e.g. every changed file was excluded), so callers can hide the metric rather than render a
 * meaningless "0/0".
 */
export function formatFilesReviewed(
    filesReviewed: number | null | undefined,
    filesInScope: number | null | undefined,
): string | null {
    if (filesInScope == null || filesInScope === 0) {
        return null
    }

    return `${filesReviewed ?? 0}/${filesInScope}`
}

type JobStatus = components['schemas']['JobStatus']

/**
 * Whether a review job in each status has finished. The unfinished statuses are those that the stop of the reviews of
 * a pull request ends: queued, running, and held for budget or admission. A held job writes its protocol once it runs.
 * The record lists every status of the API, so a new status fails the type check until it is entered here.
 */
const FINISHED_BY_STATUS: Record<JobStatus, boolean> = {
    pending: false,
    processing: false,
    budgetHeld: false,
    budgetExceeded: false,
    admissionHeld: false,
    completed: true,
    failed: true,
    cancelled: true,
    superseded: true,
    stopped: true,
    admissionRefused: true,
}

/** The statuses of a review job that has not finished. */
export const UNFINISHED_REVIEW_STATUSES: ReadonlySet<JobStatus> = new Set(
    (Object.keys(FINISHED_BY_STATUS) as JobStatus[]).filter((status) => !FINISHED_BY_STATUS[status]))

/** Whether a review job has finished. A status that the API adds later counts as unfinished until it is entered above. */
export function isFinishedReviewStatus(status: string | null | undefined): boolean {
    return status != null && FINISHED_BY_STATUS[status as JobStatus] === true
}
