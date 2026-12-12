// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/** The capability that covers commenting on pull requests and the pull request actions of the pull request hub. */
export const PULL_REQUEST_ACTIONS_CAPABILITY = 'pull-request-actions'

/** The code with which the access answers and the refused writes report that the license does not cover the capability. */
export const UNLICENSED_CODE = 'unlicensed'

/** The text of the notice when neither the access answer nor the session carries a message of the capability. */
export const UNLICENSED_FALLBACK = 'Commenting on pull requests and pull request actions require a commercial license.'

/**
 * Reads the answer of a write that the license refused. ProPR answers such a write with 409 and the payload of every
 * unavailable commercial capability, `premium_feature_unavailable` with the capability as `feature`. Returns the message
 * of the payload, or null for any other answer.
 */
export function unlicensedMessageOf(response: Response, error: unknown): string | null {
  if (response.status !== 409 || !error || typeof error !== 'object') return null
  const payload = error as { error?: unknown; feature?: unknown; message?: unknown }
  if (payload.error !== 'premium_feature_unavailable' || payload.feature !== PULL_REQUEST_ACTIONS_CAPABILITY) return null
  return typeof payload.message === 'string' && payload.message.trim() ? payload.message.trim() : UNLICENSED_FALLBACK
}
