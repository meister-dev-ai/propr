// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

export interface ClientTokenUsageSample {
  connectionCategory?: number
  modelId: string
  logicalModelName?: string
  date: string // ISO date string YYYY-MM-DD
  inputTokens: number
  outputTokens: number
  cachedInputTokens?: number
  cacheWriteTokens?: number
  reasoningTokens?: number
  estimatedCostUsd?: number | null
  /** Part of the usage had no price or an estimated token count. */
  costIsApproximate?: boolean
  /** Provider family the tokens were spent against; empty or absent when it could not be determined. */
  providerKind?: string
}

/** One row of review token usage rolled up per logical model; empty name means raw / non-logical-model usage. */
export interface ReviewLogicalModelUsageRow {
  logicalModelName: string
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  reasoningTokens: number
  estimatedCostUsd: number | null
  costIsApproximate: boolean
}

export interface ClientTokenUsageResponse {
  clientId: string
  from: string // ISO date string YYYY-MM-DD
  to: string // ISO date string YYYY-MM-DD
  totalInputTokens: number
  totalOutputTokens: number
  samples: ClientTokenUsageSample[]
  totalCachedInputTokens?: number
  totalCacheWriteTokens?: number
  totalReasoningTokens?: number
  totalEstimatedCostUsd?: number | null
  totalCostIsApproximate?: boolean
}
