// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { PullRequestViewLiveFailure } from '@/services/pullRequestViewService'

/** The reason why ProPR could not read a pull request live, as the tabs of the PR view give it. */
export const LIVE_FAILURE_REASONS: Record<PullRequestViewLiveFailure, string> = {
    notCovered: 'No crawl configuration, webhook configuration or enabled scope of this client covers the repository.',
    noConnection: 'This client has no active source control connection for the host of the pull request.',
    notFound: 'The provider does not know the pull request or its repository.',
    refused: 'The provider refused the credentials of the source control connection of this client.',
    throttled: 'The provider limited the rate of requests. ProPR reads the pull request again on the next refresh.',
    failed: 'The provider answered with an error, or ProPR could not read the answer.',
}
