<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <Teleport to="body">
        <dialog
            v-if="phase !== 'closed'"
            ref="dialog"
            class="batch-frame"
            :aria-labelledby="`${id}-title`"
            tabindex="-1"
            data-testid="pr-batch-dialog"
            @keydown="onKeydown"
            @cancel="onCancel"
        >
            <form class="confirm-dialog batch-dialog" novalidate @submit.prevent="batch.run()">
                <h3 :id="`${id}-title`" class="batch-title" data-testid="pr-batch-title">{{ title }}</h3>
                <p v-if="phase === 'confirm'" class="batch-line" data-testid="pr-batch-intro">{{ intro }}</p>
                <p v-else-if="batch.progress.value" class="batch-progress" role="status" data-testid="pr-batch-progress">
                    <v-progress-circular indeterminate size="14" width="2" class="batch-spinner" />
                    <span>{{ batch.progress.value }}</span>
                </p>
                <p v-else-if="batch.summary.value" class="batch-summary" role="status" data-testid="pr-batch-summary">{{ batch.summary.value }}</p>
                <p v-if="batch.waitNote.value" class="batch-wait" role="status" data-testid="pr-batch-wait">{{ batch.waitNote.value }}</p>

                <ol class="batch-rows" data-testid="pr-batch-rows">
                    <li
                        v-for="row in batch.rows.value"
                        :key="row.key"
                        class="batch-row"
                        :data-status="resultOf(row).status"
                        data-testid="pr-batch-row"
                    >
                        <div class="batch-row-line">
                            <span class="batch-row-title">
                                <span class="batch-row-number">#{{ row.item.number }}</span>
                                <span data-testid="pr-batch-row-title">{{ row.item.title }}</span>
                            </span>
                            <!-- Before the batch starts, every row waits, so the confirmation shows no state. -->
                            <span
                                v-if="phase !== 'confirm'"
                                class="batch-row-status"
                                :class="`batch-status-${resultOf(row).status}`"
                                data-testid="pr-batch-row-status"
                            >
                                <v-progress-circular v-if="resultOf(row).status === 'running'" indeterminate size="12" width="2" />
                                <i v-else-if="STATUS_ICONS[resultOf(row).status]" :class="STATUS_ICONS[resultOf(row).status]" aria-hidden="true"></i>
                                <span>{{ rowStatusLabel(batch.action.value, row, resultOf(row)) }}</span>
                            </span>
                        </div>
                        <div class="batch-row-meta">
                            <span>{{ row.item.repositoryPath }}</span>
                            <span v-if="row.item.sourceBranch && row.item.targetBranch" class="batch-row-branches">
                                {{ row.item.sourceBranch }} &rarr; {{ row.item.targetBranch }}
                            </span>
                            <span v-if="row.item.headSha" data-testid="pr-batch-row-head">Head <code>{{ shortSha(row.item.headSha) }}</code></span>
                            <span v-if="batch.multipleClients.value" data-testid="pr-batch-row-client">{{ row.client.clientName }}</span>
                        </div>
                        <p v-if="resultOf(row).message" class="batch-row-message" data-testid="pr-batch-row-message">
                            <!-- The code and the message stand on one line of the template, so the text keeps the space between them. -->
                            <code v-if="resultOf(row).code" class="batch-row-code">{{ resultOf(row).code }}</code> <span>{{ resultOf(row).message }}</span>
                        </p>
                    </li>
                </ol>

                <div v-if="batch.action.value === 'bypass'" class="batch-bypass">
                    <label class="batch-field">
                        <span class="batch-label">Reason for the bypass</span>
                        <textarea
                            v-model="batch.reason.value"
                            rows="2"
                            :maxlength="BYPASS_REASON_LIMIT"
                            :disabled="phase !== 'confirm'"
                            aria-required="true"
                            data-testid="pr-batch-bypass-reason"
                        ></textarea>
                    </label>
                    <p class="batch-line" data-testid="pr-batch-bypass-note">
                        The reason applies to every pull request of the batch. Azure DevOps records the bypass and the reason in each pull
                        request. ProPR records it in the audit history of the tenant.
                    </p>
                </div>

                <div class="confirm-dialog-actions batch-actions">
                    <template v-if="phase === 'confirm'">
                        <button type="button" class="btn-secondary" data-testid="pr-batch-cancel" @click="batch.close()">Cancel</button>
                        <button
                            type="submit"
                            :class="batch.action.value === 'close' ? 'btn-danger' : 'btn-primary'"
                            :disabled="!batch.canRun.value"
                            data-testid="pr-batch-run"
                        >{{ runLabel }}</button>
                    </template>
                    <button
                        v-else-if="phase === 'running'"
                        type="button"
                        class="btn-secondary"
                        :disabled="batch.stopping.value"
                        data-testid="pr-batch-stop"
                        @click="batch.stop()"
                    >{{ batch.stopping.value ? 'Stopping after this pull request…' : 'Stop after this pull request' }}</button>
                    <button v-else ref="doneButton" type="button" class="btn-primary" data-testid="pr-batch-done" @click="batch.close()">Done</button>
                </div>
            </form>
        </dialog>
    </Teleport>
</template>

<script lang="ts" setup>
import { computed, nextTick, ref, useId, watch } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'
import { BYPASS_REASON_LIMIT, shortSha } from '@/features/pull-requests/pullRequestMergeRules'
import { rowStatusLabel, type BatchRow, type BatchRowResult, type BatchRowStatus } from '@/features/pull-requests/pullRequestBatchRules'
import type { UsePullRequestBatch } from '@/features/pull-requests/usePullRequestBatch'

const props = defineProps<{
  batch: UsePullRequestBatch
  /** The element of the view that takes the focus when the button that opened the dialog is gone after the dialog closes. */
  fallbackFocus?: () => HTMLElement | null | undefined
}>()

const STATUS_ICONS: Partial<Record<BatchRowStatus, string>> = {
  merged: 'fi fi-rr-check-circle',
  queued: 'fi fi-rr-clock',
  closed: 'fi fi-rr-cross-circle',
  refused: 'fi fi-rr-ban',
  unconfirmed: 'fi fi-rr-warning',
  notStarted: 'fi fi-rr-minus-circle',
}

const WAITING: BatchRowResult = { status: 'waiting', code: null, message: null }

const id = useId()
const phase = computed(() => props.batch.phase.value)
const azureDevOpsOnly = computed(() => props.batch.rows.value.every((row) => row.item.provider === 'azureDevOps'))
const count = computed(() => {
  const total = props.batch.rows.value.length
  return total === 1 ? '1 pull request' : `${total} pull requests`
})

const title = computed(() => {
  switch (props.batch.action.value) {
    case 'bypass': return `Complete ${count.value} with a bypass of branch policies`
    case 'close': return `${azureDevOpsOnly.value ? 'Abandon' : 'Close'} ${count.value}`
    default: return `${azureDevOpsOnly.value ? 'Complete' : 'Merge'} ${count.value}`
  }
})

const intro = computed(() => {
  switch (props.batch.action.value) {
    case 'bypass':
      return 'ProPR completes each pull request in this order despite blocking branch policies, with the default merge strategy ' +
        'and branch deletion of its repository. ProPR does not complete a pull request that received commits after the list ' +
        'was read.'
    case 'close':
      return azureDevOpsOnly.value
        ? 'ProPR abandons each pull request in this order. You can reactivate them later.'
        : 'ProPR closes each pull request in this order without merging it. You can reopen them later.'
    default:
      return `ProPR ${azureDevOpsOnly.value ? 'completes' : 'merges'} each pull request in this order with the default merge strategy ` +
        `and branch deletion of its repository. ProPR does not ${azureDevOpsOnly.value ? 'complete' : 'merge'} a pull request that ` +
        'received commits after the list was read.'
  }
})

const runLabel = computed(() => {
  switch (props.batch.action.value) {
    case 'bypass': return 'Complete with bypass'
    case 'close': return azureDevOpsOnly.value ? 'Abandon' : 'Close'
    default: return azureDevOpsOnly.value ? 'Complete' : 'Merge'
  }
})

function resultOf(row: BatchRow): BatchRowResult {
  return props.batch.results.value[row.key] ?? WAITING
}

// Escape and Cancel close the confirmation and the summary. While the batch runs, the dialog stays open, and Stop ends
// the batch after the current pull request.
const { dialog, onKeydown, onCancel } = useModalDialog(() => phase.value !== 'closed', () => props.batch.close())

// The Stop button disappears when the batch ends, so the focus moves to the button that closes the summary.
const doneButton = ref<HTMLButtonElement | null>(null)
watch(phase, async (next) => {
  if (next !== 'done') return
  await nextTick()
  doneButton.value?.focus()
})

// After a batch that changed every selected pull request, the toolbar and the button that opened the dialog are gone,
// so `useModalDialog` finds no element to return the focus to. The focus then moves to the element of the view that
// `fallbackFocus` returns.
watch(phase, (next) => {
  if (next !== 'closed') return
  const active = document.activeElement
  if (active instanceof HTMLElement && active !== document.body && active.isConnected) return
  props.fallbackFocus?.()?.focus()
}, { flush: 'post' })
</script>

<style scoped>
.batch-frame {
    max-width: none;
    margin: auto;
    padding: 0;
    border: none;
    background: transparent;
    color: var(--color-text);
}

.batch-frame::backdrop {
    background: rgba(0, 0, 0, 0.7);
    backdrop-filter: blur(4px);
}

.batch-dialog {
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
    width: min(44rem, 94vw);
    min-width: 0;
    padding: 1.5rem;
}

.batch-title {
    margin: 0;
    font-size: 1.05rem;
}

.batch-line {
    margin: 0;
    font-size: 0.82rem;
    line-height: 1.45;
    color: var(--color-text-muted);
}

.batch-progress,
.batch-summary {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    margin: 0;
    font-size: 0.88rem;
    font-weight: 600;
}

.batch-wait {
    margin: 0;
    padding: 0.55rem 0.7rem;
    border-radius: var(--radius-sm);
    background: var(--color-warning-soft);
    font-size: 0.82rem;
    line-height: 1.45;
}

.batch-rows {
    max-height: min(22rem, 45vh);
    margin: 0;
    padding: 0;
    overflow-y: auto;
    list-style: none;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
}

.batch-row {
    display: flex;
    flex-direction: column;
    gap: 0.2rem;
    padding: 0.5rem 0.7rem;
    border-bottom: 1px solid var(--color-border);
}

.batch-row:last-child {
    border-bottom: none;
}

.batch-row-line {
    display: flex;
    align-items: baseline;
    justify-content: space-between;
    gap: 0.75rem;
}

.batch-row-title {
    min-width: 0;
    font-size: 0.85rem;
    font-weight: 600;
    overflow-wrap: anywhere;
}

.batch-row-number {
    margin-right: 0.4rem;
    color: var(--color-text-muted);
    font-weight: 400;
}

.batch-row-status {
    display: inline-flex;
    flex-shrink: 0;
    align-items: center;
    gap: 0.35rem;
    color: var(--color-text-muted);
    font-size: 0.78rem;
    white-space: nowrap;
}

.batch-status-merged {
    color: var(--color-success);
}

.batch-status-queued,
.batch-status-unconfirmed {
    color: var(--color-warning);
}

.batch-status-refused {
    color: var(--color-danger);
}

.batch-row-meta {
    display: flex;
    flex-wrap: wrap;
    gap: 0.2rem 0.75rem;
    color: var(--color-text-muted);
    font-size: 0.75rem;
}

.batch-row-branches {
    font-family: var(--font-mono, monospace);
}

.batch-row-meta code,
.batch-row-code {
    font-size: 0.72rem;
}

/* The code of a refusal stands inline before its message, so a long message wraps below the code. */
.batch-row-message {
    margin: 0.15rem 0 0;
    font-size: 0.78rem;
    line-height: 1.5;
}

.batch-row-code {
    padding: 0.05rem 0.35rem;
    border-radius: var(--radius-xs);
    background: var(--color-muted-soft);
}

.batch-bypass {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
}

.batch-field {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    margin: 0;
}

.batch-label {
    font-size: 0.82rem;
    font-weight: 600;
}

.batch-field textarea {
    width: 100%;
    font: inherit;
    font-size: 0.85rem;
    resize: vertical;
}

.batch-actions {
    margin-top: 0.25rem;
}
</style>
