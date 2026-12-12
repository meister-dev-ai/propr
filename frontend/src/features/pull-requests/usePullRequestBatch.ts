// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onScopeDispose, ref, shallowRef, watch, type Ref } from 'vue'
import {
  changePullRequestState,
  mergePullRequest,
  type PullRequestActionResult,
  type PullRequestMergeRequest,
} from '@/services/pullRequestActionsService'
import type { PullRequestHubItem } from '@/services/pullRequestHubService'
import { BYPASS_REASON_LIMIT } from '@/features/pull-requests/pullRequestMergeRules'
import {
  batchRowsOf,
  batchSummaryOf,
  batchToolbarOf,
  batchWaitNoteOf,
  isSelectable,
  progressVerb,
  type BatchAction,
  type BatchRow,
  type BatchRowResult,
} from '@/features/pull-requests/pullRequestBatchRules'
import { UNLICENSED_CODE } from '@/features/pull-requests/pullRequestActionsLicense'

/** The phase of the batch dialog: closed, the confirmation, the run, and the summary after the run. */
export type BatchPhase = 'closed' | 'confirm' | 'running' | 'done'

/** The wait after a throttled refusal: the pull request that the provider refused, the seconds and the end of the wait. */
interface BatchWait {
  number: number
  seconds: number
  until: Date
}

// The wait after a throttled refusal without a wait in the answer, as the actions of the PR view use it.
const DEFAULT_WAIT_SECONDS = 60

interface Options {
  /** The rows of the list as it shows them. */
  items: Ref<PullRequestHubItem[]>
  /** Whether the user holds the role Client user in the client. */
  hasUserRole: (clientId: string) => boolean
  /**
   * Whether the license of the installation covers pull request actions. Without it, the rows that the user could change
   * show their checkboxes disabled, and no row is selectable.
   */
  licensed: () => boolean
  /** Reads the list again after a batch. */
  onFinished: () => void
}

/**
 * The selection of rows in the pull request list and the batch actions on the selected pull requests. The batch runs
 * one pull request after another in the order of the list, through the client of each row, and sends the head commit of
 * the list with a merge, so ProPR refuses a pull request that received commits after the list was read. A merge takes
 * the default strategy and branch deletion of each repository. Stop ends the batch after the current pull request. A
 * throttled refusal ends the batch as well, because the provider refuses further changes through the same token until
 * the wait is over, and the summary shows when the user can start the batch again. A refusal for a license that does
 * not cover pull request actions ends the batch, because ProPR refuses every further pull request for the same reason.
 */
export function usePullRequestBatch(options: Options) {
  const selectedKeys = ref<string[]>([])
  /** The rows with a checkbox: open pull requests and drafts that the user can change, with or without the license. */
  const checkable = computed(() => options.items.value.filter((item) => hasCheckbox(item)))
  const selectable = computed(() => (options.licensed() ? checkable.value : []))
  const selected = computed(() => selectable.value.filter((item) => selectedKeys.value.includes(item.key)))
  const toolbar = computed(() => batchToolbarOf(selected.value))
  const allSelected = computed(() => selectable.value.length > 0 && selected.value.length === selectable.value.length)
  const someSelected = computed(() => selected.value.length > 0 && !allSelected.value)

  // A row that the list no longer shows, for example after a change of the filters or of its state, leaves the selection.
  watch(selectable, (rows) => {
    const keys = new Set(rows.map((item) => item.key))
    if (selectedKeys.value.some((key) => !keys.has(key))) selectedKeys.value = selectedKeys.value.filter((key) => keys.has(key))
  })

  const phase = ref<BatchPhase>('closed')
  const action = ref<BatchAction>('merge')
  const rows = shallowRef<BatchRow[]>([])
  const results = ref<Record<string, BatchRowResult>>({})
  const current = ref(-1)
  const stopping = ref(false)
  const reason = ref('')
  const wait = ref<BatchWait | null>(null)
  let unlicensed = false
  let disposed = false

  const reasonValid = computed(() => reason.value.trim().length > 0 && reason.value.trim().length <= BYPASS_REASON_LIMIT)
  const canRun = computed(() => phase.value === 'confirm' && rows.value.length > 0 && (action.value !== 'bypass' || reasonValid.value))
  const multipleClients = computed(() => new Set(rows.value.map((row) => row.client.clientId)).size > 1)
  const progress = computed(() => {
    const row = rows.value[current.value]
    if (phase.value !== 'running' || !row) return null
    return `${progressVerb(action.value, row.item)} #${row.item.number} · ${current.value + 1} of ${rows.value.length}`
  })
  const summary = computed(() => (phase.value === 'done' ? batchSummaryOf(rows.value, results.value) : null))
  const waitNote = computed(() => {
    if (phase.value !== 'done' || !wait.value) return null
    const until = wait.value.until.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })
    return batchWaitNoteOf(wait.value.number, wait.value.seconds, until)
  })

  /** Whether the row shows a checkbox, which is disabled without the license. */
  function hasCheckbox(item: PullRequestHubItem): boolean {
    return isSelectable(item, options.hasUserRole)
  }

  function isSelected(key: string): boolean {
    return selectedKeys.value.includes(key)
  }

  function toggle(key: string): void {
    selectedKeys.value = isSelected(key) ? selectedKeys.value.filter((candidate) => candidate !== key) : [...selectedKeys.value, key]
  }

  // The checkbox of the table header selects every selectable row of the list, or clears the selection when every one
  // is selected.
  function toggleAll(): void {
    selectedKeys.value = allSelected.value ? [] : selectable.value.map((item) => item.key)
  }

  function clear(): void {
    selectedKeys.value = []
  }

  /** Opens the confirmation of a batch action for the selected rows, unless the toolbar does not allow the action. */
  function open(next: BatchAction): void {
    if (phase.value !== 'closed') return
    const bar = toolbar.value
    const blocked = next === 'close' ? bar.closeBlocked : bar.mergeBlocked
    if (bar.count === 0 || blocked || (next === 'bypass' && !bar.bypassOffered)) return
    action.value = next
    rows.value = batchRowsOf(selected.value, next, options.hasUserRole)
    results.value = Object.fromEntries(rows.value.map((row) => [row.key, { status: 'waiting', code: null, message: null }]))
    current.value = -1
    stopping.value = false
    reason.value = ''
    wait.value = null
    unlicensed = false
    phase.value = 'confirm'
  }

  /** Closes the confirmation or the summary. While the batch runs, the dialog stays open. */
  function close(): void {
    if (phase.value === 'running') return
    phase.value = 'closed'
  }

  function stop(): void {
    if (phase.value === 'running') stopping.value = true
  }

  async function send(row: BatchRow): Promise<PullRequestActionResult> {
    if (action.value === 'close') return changePullRequestState(row.client.clientId, row.identity, 'close')
    const request: PullRequestMergeRequest = { headSha: row.item.headSha! }
    if (action.value === 'bypass') {
      request.bypassPolicies = true
      request.bypassReason = reason.value.trim()
    }
    return mergePullRequest(row.client.clientId, row.identity, request)
  }

  async function runRow(row: BatchRow): Promise<BatchRowResult> {
    if (action.value !== 'close' && !row.item.headSha) {
      return { status: 'refused', code: null, message: 'The list holds no head commit of this pull request. Refresh the list and try again.' }
    }
    try {
      const result = await send(row)
      if (result.applied) {
        const status = result.outcome === 'queued' ? 'queued' : action.value === 'close' ? 'closed' : 'merged'
        return { status, code: null, message: result.note }
      }
      if (result.code === 'throttled') {
        const seconds = result.retryAfterSeconds ?? DEFAULT_WAIT_SECONDS
        wait.value = { number: row.item.number, seconds, until: new Date(Date.now() + seconds * 1000) }
      }
      if (result.code === UNLICENSED_CODE) unlicensed = true
      return { status: result.code === 'write_unconfirmed' ? 'unconfirmed' : 'refused', code: result.code, message: result.message }
    } catch (error) {
      return { status: 'refused', code: null, message: error instanceof Error ? error.message : 'ProPR could not send the change.' }
    }
  }

  /**
   * Runs the batch one row after another and shows the summary afterwards. After a Stop, a throttled refusal or a
   * refusal for the license, the remaining rows are not started.
   */
  async function run(): Promise<void> {
    if (!canRun.value) return
    phase.value = 'running'
    for (const [index, row] of rows.value.entries()) {
      if (stopping.value || wait.value || unlicensed || disposed) {
        results.value = { ...results.value, [row.key]: { status: 'notStarted', code: null, message: null } }
        continue
      }
      current.value = index
      results.value = { ...results.value, [row.key]: { status: 'running', code: null, message: null } }
      const result = await runRow(row)
      results.value = { ...results.value, [row.key]: result }
    }
    if (disposed) return
    current.value = -1
    phase.value = 'done'
    // The changed pull requests leave the selection, and the others stay selected for another attempt.
    const unchanged = new Set(rows.value.filter((row) => ['refused', 'unconfirmed', 'notStarted'].includes(results.value[row.key]!.status)).map((row) => row.key))
    selectedKeys.value = selectedKeys.value.filter((key) => unchanged.has(key) || !rows.value.some((row) => row.key === key))
    options.onFinished()
  }

  // A batch whose view closes ends after the current pull request.
  onScopeDispose(() => {
    disposed = true
  })

  return {
    selected,
    checkable,
    selectable,
    toolbar,
    allSelected,
    someSelected,
    hasCheckbox,
    isSelected,
    toggle,
    toggleAll,
    clear,
    phase,
    action,
    rows,
    results,
    stopping,
    reason,
    canRun,
    multipleClients,
    progress,
    summary,
    waitNote,
    open,
    close,
    stop,
    run,
  }
}

export type UsePullRequestBatch = ReturnType<typeof usePullRequestBatch>
