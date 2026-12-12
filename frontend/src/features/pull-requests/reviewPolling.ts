// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { JobStatus } from '@/services/pullRequestHubService'

/**
 * While a review is queued, running or waiting for admission, the pull request list and the Reviews tab of the PR view
 * read it again at this interval, so its status follows the review without a reload of the page.
 */
export const REVIEW_POLL_INTERVAL_MS = 10_000

/**
 * The review statuses that a view of pull requests reads again at REVIEW_POLL_INTERVAL_MS. A review that waits for
 * admission starts by itself when a place frees up. A review held by the budget waits for an administrator, so it
 * counts as idle.
 */
export const RUNNING_REVIEW_STATUSES: ReadonlySet<JobStatus> = new Set<JobStatus>(['pending', 'processing', 'admissionHeld'])
