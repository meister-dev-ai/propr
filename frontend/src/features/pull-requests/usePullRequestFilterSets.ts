// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { ref } from 'vue'
import {
  createPullRequestFilterSet,
  deletePullRequestFilterSet,
  listPullRequestFilterSets,
  updatePullRequestFilterSet,
  type PullRequestFilterSet,
} from '@/services/pullRequestHubService'
import { toFilterSetFilters, type PullRequestFilters } from '@/features/pull-requests/pullRequestFilterQuery'

/**
 * Keeps the filter sets of the signed-in user. Each change answers with the changed set, so the list follows without
 * another read. A failed change leaves the sets as they were and sets `error`.
 */
export function usePullRequestFilterSets() {
  const sets = ref<PullRequestFilterSet[]>([])
  const loaded = ref(false)
  const busy = ref(false)
  const error = ref<string | null>(null)

  function sorted(values: PullRequestFilterSet[]): PullRequestFilterSet[] {
    return [...values].sort((left, right) => left.name.localeCompare(right.name, undefined, { sensitivity: 'base' }))
  }

  function replace(set: PullRequestFilterSet) {
    sets.value = sorted([...sets.value.filter((candidate) => candidate.id !== set.id), set])
  }

  async function run<T>(change: () => Promise<T>): Promise<T | null> {
    busy.value = true
    error.value = null
    try {
      return await change()
    } catch (err) {
      error.value = err instanceof Error ? err.message : 'The filter set could not be saved.'
      return null
    } finally {
      busy.value = false
    }
  }

  // A read leaves `busy` alone, so the menu keeps its actions enabled while it reads the sets again on opening.
  async function load() {
    try {
      sets.value = sorted(await listPullRequestFilterSets())
      loaded.value = true
    } catch (err) {
      error.value = err instanceof Error ? err.message : 'Could not load the filter sets.'
    }
  }

  async function create(name: string, filters: PullRequestFilters): Promise<PullRequestFilterSet | null> {
    const set = await run(() => createPullRequestFilterSet(name, toFilterSetFilters(filters)))
    if (set) replace(set)
    return set
  }

  async function save(set: PullRequestFilterSet, name: string, filters: PullRequestFilters): Promise<PullRequestFilterSet | null> {
    const saved = await run(() => updatePullRequestFilterSet(set.id, name, toFilterSetFilters(filters)))
    if (saved) replace(saved)
    return saved
  }

  async function remove(set: PullRequestFilterSet): Promise<boolean> {
    const removed = await run(async () => {
      await deletePullRequestFilterSet(set.id)
      return true
    })
    if (removed) sets.value = sets.value.filter((candidate) => candidate.id !== set.id)
    return removed ?? false
  }

  function clearError() {
    error.value = null
  }

  return { sets, loaded, busy, error, load, create, save, remove, clearError }
}
