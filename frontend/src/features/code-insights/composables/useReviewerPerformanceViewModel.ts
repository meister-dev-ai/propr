// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/**
 * State behind the Reviewer Performance area: whether ProPR is right and improving, whether humans want what it
 * says, and what it failed to raise.
 *
 * An operator surface. It aggregates across everything the caller administers by default, because the question
 * is about the reviewer rather than about one codebase, and narrows by client or repository on request.
 */

import { computed, ref, shallowRef } from 'vue'
import {
  fetchCoverage,
  fetchMisses,
  fetchQuality,
  fetchRejectionReasons,
  fetchReviewerFindings,
  fetchReviewerPerformanceByGrain,
  importHistory,
  type CodeInsightBucket,
  type CodeInsightCoverage,
  type CodeInsightDisposition,
  type CodeInsightFinding,
  type CodeInsightImportOutcome,
  type CodeInsightMiss,
  type CodeInsightQuality,
  type CodeInsightRejectionReason,
  type CodeInsightRejectionReasons,
  type CodeInsightScope,
  type CodeInsightScopedMetric,
} from '@/services/codeInsightsAnalyticsService'
import type { ReviewerPerformanceGrain } from '@/features/code-insights/components/ReviewerPerformanceByScopePanel.vue'
import type { FindingRiskFilters } from '@/features/reviews/findingRisk'

/** Which question is on screen. */
export type ReviewerPerformanceSection = 'ranges' | 'correctness' | 'byScope' | 'acceptance' | 'misses' | 'coverage'

const DEFAULT_WINDOW_DAYS = 90

const EMPTY_REASONS: CodeInsightRejectionReasons = {
  reasons: [],
  unclassified: 0,
  rejections: 0,
  byConcernClass: [],
}

const EMPTY_COVERAGE: CodeInsightCoverage = {
  reviewJobs: 0,
  jobsCollected: 0,
  producedFindings: 0,
  collectedFindings: 0,
  pullRequests: 0,
  pullRequestsRetained: 0,
  clientsWithCollectionOff: 0,
  rows: [],
}

function isoDate(date: Date): string {
  return date.toISOString().slice(0, 10)
}

export function useReviewerPerformanceViewModel() {
  const section = ref<ReviewerPerformanceSection>('ranges')
  const riskFilters = ref<FindingRiskFilters>({})

  const to = ref(isoDate(new Date()))
  // A wider default window than the code-quality views use: correctness only moves when pull requests close, and
  // thirty days of closes is rarely enough to clear the sample floor.
  const from = ref(isoDate(new Date(Date.now() - DEFAULT_WINDOW_DAYS * 24 * 60 * 60 * 1000)))
  const bucket = ref<CodeInsightBucket>('week')
  const clientId = ref<string | null>(null)
  const repositoryId = ref<string | null>(null)

  const loading = ref(false)
  const error = ref<string | null>(null)

  const quality = shallowRef<CodeInsightQuality | null>(null)
  const misses = shallowRef<CodeInsightMiss[]>([])
  const byScope = shallowRef<CodeInsightScopedMetric[]>([])
  const coverage = shallowRef<CodeInsightCoverage>(EMPTY_COVERAGE)
  const coverageError = ref<string | null>(null)

  const importing = ref(false)
  const importOutcome = shallowRef<CodeInsightImportOutcome | null>(null)
  const importError = ref<string | null>(null)
  const scopeGrain = ref<ReviewerPerformanceGrain>('repository')

  const rejectionReasons = shallowRef<CodeInsightRejectionReasons>(EMPTY_REASONS)
  const rejectionReasonsError = ref<string | null>(null)

  const drill = ref<{ title: string; disposition: CodeInsightDisposition | null } | null>(null)
  const drillFindings = shallowRef<CodeInsightFinding[]>([])
  const drillLoading = ref(false)

  const scope = computed<CodeInsightScope>(() => ({
    ...riskFilters.value,
    from: from.value,
    to: to.value,
    clientId: clientId.value,
    repositoryId: repositoryId.value,
  }))
  const hasRiskFilter = computed(() => Object.values(riskFilters.value).some(Boolean))

  /**
   * Whether correctness rests on enough closed pull requests to be presented as a number rather than as an
   * annotation. The single place the threshold is applied, and the threshold itself comes from the server so it
   * can be recalibrated without a release.
   */
  const hasEnoughCorrectnessSample = computed(() => {
    const current = quality.value
    if (!current) return false
    return current.correctnessTotal.sampleSize >= current.minimumSampleSize
  })

  /**
   * Whether recall rests on enough fully measured pull requests to be read as a number. Recall is withheld for
   * a pull request that left findings undecided or threads unjudged, so its sample is its own and smaller than
   * the sealed one the panel gates on.
   */
  const hasEnoughRecallSample = computed(() => {
    const current = quality.value
    if (!current) return false
    // coveredSampleSize is the canonical recall sample: the server computes recall and F1 over those pull
    // requests and nothing else. Coverage is a subset of the closed sample, so the second clause normally
    // implies the first; both are checked so a payload that disagrees withholds the ratio instead of showing
    // it on evidence it does not have.
    return (
      current.correctnessTotal.sampleSize >= current.minimumSampleSize &&
      current.correctnessTotal.coveredSampleSize >= current.minimumSampleSize
    )
  })

  async function load(): Promise<void> {
    loading.value = true
    error.value = null
    // The window is about to change under it, and a summary of what an earlier window imported would read as
    // though it described this one.
    importOutcome.value = null
    importError.value = null
    if (hasRiskFilter.value) misses.value = []
    try {
      // Coverage loads beside these rather than with them. It describes the measurement apparatus rather than
      // the measurements, and one failed read of it must not cost the page every number on it: an installation
      // whose backend predates the endpoint would otherwise see nothing at all.
      void loadCoverage()

      // Same reasoning for the reason distribution: a backend that predates the endpoint answers 404, and a
      // shared load would take every metric on the page down with it.
      void loadRejectionReasons()

      const [loadedQuality, loadedMisses, loadedByScope] = await Promise.all([
        fetchQuality(scope.value, bucket.value),
        hasRiskFilter.value ? Promise.resolve<CodeInsightMiss[]>([]) : fetchMisses(scope.value, 50),
        fetchReviewerPerformanceByGrain(scope.value, scopeGrain.value),
      ])

      quality.value = loadedQuality
      misses.value = loadedMisses
      byScope.value = loadedByScope
    } catch (err) {
      error.value = err instanceof Error ? err.message : 'Failed to load reviewer performance.'
    } finally {
      loading.value = false
    }
  }

  /** Loads the coverage comparison, keeping its own failure inside its own section. */
  async function loadCoverage(): Promise<void> {
    coverageError.value = null
    try {
      coverage.value = await fetchCoverage({
        from: from.value, to: to.value, clientId: clientId.value, repositoryId: repositoryId.value,
      })
    } catch (err) {
      coverage.value = EMPTY_COVERAGE
      coverageError.value = err instanceof Error ? err.message : 'Failed to load the collection coverage.'
    }
  }

  /** Loads the rejection-reason distribution, keeping its own failure inside its own section. */
  async function loadRejectionReasons(): Promise<void> {
    rejectionReasonsError.value = null
    try {
      rejectionReasons.value = await fetchRejectionReasons(scope.value)
    } catch (err) {
      rejectionReasons.value = EMPTY_REASONS
      rejectionReasonsError.value =
        err instanceof Error ? err.message : 'Failed to load the rejection reasons.'
    }
  }

  /** Reloads only the grouped table, for when the grain changes without the window having moved. */
  async function loadByScope(): Promise<void> {
    try {
      byScope.value = await fetchReviewerPerformanceByGrain(scope.value, scopeGrain.value)
    } catch (err) {
      error.value = err instanceof Error ? err.message : 'Failed to load reviewer performance by scope.'
    }
  }

  async function openDrill(title: string, disposition: CodeInsightDisposition): Promise<void> {
    drill.value = { title, disposition }
    drillLoading.value = true
    drillFindings.value = []
    try {
      drillFindings.value = await fetchReviewerFindings(scope.value, { disposition, limit: 50 })
    } catch (err) {
      error.value = err instanceof Error ? err.message : 'Failed to load the findings behind this metric.'
    } finally {
      drillLoading.value = false
    }
  }

  /** Opens the findings behind one rejection reason. The reason implies its outcome, so none is sent. */
  async function openReasonDrill(title: string, rejectionReason: CodeInsightRejectionReason): Promise<void> {
    drill.value = { title, disposition: null }
    drillLoading.value = true
    drillFindings.value = []
    try {
      drillFindings.value = await fetchReviewerFindings(scope.value, { rejectionReason, limit: 50 })
    } catch (err) {
      error.value = err instanceof Error ? err.message : 'Failed to load the findings behind this metric.'
    } finally {
      drillLoading.value = false
    }
  }

  function closeDrill(): void {
    drill.value = null
    drillFindings.value = []
  }

  /**
   * Replays the window's earlier reviews for one client, then reloads coverage so the panel's own numbers move
   * with what the run just wrote. Its failure stays in the import's own message: an import that could not run is
   * no reason to blank the comparison that prompted it.
   */
  async function runImport(targetClientId: string, includeOutcomes: boolean): Promise<void> {
    if (importing.value) {
      return
    }

    importing.value = true
    importError.value = null
    importOutcome.value = null

    try {
      importOutcome.value = await importHistory({
        clientId: targetClientId,
        from: from.value,
        to: to.value,
        includeOutcomes,
      })
      await loadCoverage()
    } catch (err) {
      importError.value = err instanceof Error ? err.message : 'Failed to import review history.'
    } finally {
      importing.value = false
    }
  }

  return {
    riskFilters,
    hasRiskFilter,
    section,
    from,
    to,
    bucket,
    clientId,
    repositoryId,
    loading,
    error,
    quality,
    misses,
    byScope,
    coverage,
    coverageError,
    importing,
    importOutcome,
    importError,
    runImport,
    loadCoverage,
    rejectionReasons,
    rejectionReasonsError,
    loadRejectionReasons,
    scopeGrain,
    hasEnoughCorrectnessSample,
    hasEnoughRecallSample,
    drill,
    drillFindings,
    drillLoading,
    load,
    loadByScope,
    openDrill,
    openReasonDrill,
    closeDrill,
  }
}
