// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { CanonicalSourceReferenceDto } from '@/services/providerDiscoveryService'

/** One editable repository-filter row in the webhook-config form. */
export interface FilterRow {
  id: string
  selectedFilterKey: string
  repositoryName: string
  displayName: string
  canonicalSourceRef: CanonicalSourceReferenceDto | null
  targetBranchPatterns: string[]
}
