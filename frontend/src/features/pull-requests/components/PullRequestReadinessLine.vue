<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="shown" class="readiness" data-testid="pr-readiness">
        <span v-if="hasLine" ref="lineRef" class="readiness-line" data-testid="pr-readiness-line">
            <span v-if="actions.error.value" class="readiness-part readiness-part--failed" data-testid="pr-readiness-error">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span>{{ actions.error.value }}</span>
                <button type="button" class="readiness-button" data-testid="pr-readiness-retry" @click="actions.loadAccess()">Retry</button>
            </span>
            <template v-else-if="access">
                <!--
                    One chip names the merge status with the blockers counted by status. Its panel lists every blocker,
                    the checks, a requested completion and the auto-complete.
                -->
                <button
                    v-if="summary || statusDetail"
                    ref="statusRef"
                    type="button"
                    class="readiness-part readiness-status"
                    :class="'readiness-part--' + (summary?.tone ?? checks?.tone ?? 'neutral')"
                    :aria-expanded="detailsOpen"
                    :aria-controls="detailsId"
                    :title="statusTitle"
                    data-testid="pr-readiness-status"
                    @click="toggleDetails"
                >
                    <i :class="summary?.icon ?? 'fi fi-rr-list-check'" aria-hidden="true"></i>
                    <strong v-if="summary" data-testid="pr-readiness-summary">{{ summary.label }}</strong>
                    <span v-if="statusDetail" class="readiness-status-detail" data-testid="pr-readiness-counts">{{ summary ? '· ' : '' }}{{ statusDetail }}</span>
                    <i class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
                </button>
                <div
                    v-if="summary || statusDetail"
                    v-show="detailsOpen"
                    :id="detailsId"
                    ref="detailsRef"
                    class="card readiness-details"
                    :style="detailsStyle"
                    data-testid="pr-readiness-details"
                >
                    <ul class="readiness-list">
                        <li v-for="blocker in summary?.blockers ?? []" :key="blocker" class="readiness-blocker" data-testid="pr-readiness-blocker">{{ blocker }}</li>
                        <li v-if="summary && summary.blockers.length === 0 && !checks" class="readiness-empty" data-testid="pr-readiness-empty">{{ emptyText }}</li>
                        <li v-if="checks" class="readiness-item" :class="'readiness-part--' + checks.tone" data-testid="pr-readiness-checks">
                            <i class="fi fi-rr-list-check" aria-hidden="true"></i>{{ checks.label }}
                        </li>
                        <li v-if="completionRequested" class="readiness-item readiness-part--waiting" data-testid="pr-readiness-completion">
                            <i class="fi fi-rr-time-past" aria-hidden="true"></i>Completion requested
                        </li>
                        <li v-if="readiness?.autoCompleteSetBy" class="readiness-item" data-testid="pr-readiness-auto-complete">
                            <i class="fi fi-rr-time-check" aria-hidden="true"></i>Auto-complete set by {{ readiness.autoCompleteSetBy }}
                        </li>
                    </ul>
                </div>
                <span v-if="failure" class="readiness-part readiness-part--neutral" data-testid="pr-readiness-failure">
                    <i class="fi fi-rr-info" aria-hidden="true"></i>ProPR could not read whether the pull request can be merged. {{ failure }}
                </span>
            </template>
            <span v-else class="readiness-part readiness-part--neutral">Checking whether the pull request can be merged…</span>
        </span>
        <p v-if="mergeFailure" class="readiness-notice readiness-notice--error" data-testid="pr-readiness-merge-failure">{{ mergeFailure }}</p>
        <!-- The note of the last merge stands also when the read of the access after the merge failed. -->
        <p v-if="mergeNote" class="readiness-notice" data-testid="pr-merge-note">{{ mergeNote }}</p>
        <p
            v-if="notice && !actions.noticeInDialog.value"
            class="readiness-notice"
            :class="'readiness-notice--' + notice.tone"
            role="alert"
            data-testid="pr-vote-notice"
        >
            <span>{{ notice.message }}</span>
            <PullRequestSettingsLink v-if="notice.settingsLink" class="readiness-link" />
            <button
                v-if="notice.newCommits"
                type="button"
                class="readiness-button"
                data-testid="pr-vote-load-new-commits"
                @click="emit('load-new-commits')"
            >Load the new commits</button>
        </p>
        <p v-if="stateRunning" class="readiness-notice" role="status" data-testid="pr-state-action-running">
            <v-progress-circular indeterminate size="12" width="2" class="readiness-progress" />
            <span>{{ stateRunning }}</span>
        </p>
        <p
            v-else-if="stateNotice"
            class="readiness-notice"
            :class="'readiness-notice--' + stateNotice.tone"
            role="alert"
            data-testid="pr-state-action-notice"
        >
            <span>{{ stateNotice.message }}</span>
            <PullRequestSettingsLink v-if="stateNotice.settingsLink" class="readiness-link" />
        </p>
    </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId } from 'vue'
import { placePopover, viewportSize, type PopoverPlacement } from '@/components/popoverPlacement'
import PullRequestSettingsLink from '@/features/pull-requests/components/PullRequestSettingsLink.vue'
import { LIVE_FAILURE_REASONS } from '@/features/pull-requests/pullRequestLiveFailures'
import {
    checksSummary,
    readinessSummary,
} from '@/features/pull-requests/pullRequestVoteRules'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'
import type { UsePullRequestStateActions } from '@/features/pull-requests/usePullRequestStateActions'

const props = defineProps<{
    actions: UsePullRequestActions
    /** The merge of the header, whose reason, queued completion and note the line shows; absent where the view offers no merge. */
    merge?: UsePullRequestMerge
    /** The close, reopening, publishing and conversion to a draft of the header, whose progress and refusal the line shows. */
    stateActions?: UsePullRequestStateActions
}>()

const emit = defineEmits<{ 'load-new-commits': [] }>()

const access = computed(() => props.actions.access.value)
const readiness = computed(() => access.value?.readiness ?? null)
// The badge of the state beside the title already shows a draft, so the blockers leave it out.
const summary = computed(() => readinessSummary(readiness.value, ['draft']))
// A check that blocks the merge stands among the blockers with its name, so the summary of the checks is left out beside it.
const checks = computed(() =>
    readiness.value?.blockers.some((blocker) => blocker.kind === 'checks') ? null : checksSummary(readiness.value?.checksState))
/** The note of the last merge, such as a source branch that the provider did not delete. */
const mergeNote = computed(() => props.merge?.note.value ?? null)
// A completion that Azure DevOps queued, from the readiness or from the answer to the merge until the readiness lists it.
const completionRequested = computed(() => !!readiness.value?.completionQueued || !!props.merge?.completionRequested.value)
// The reason of a completion that failed at the provider, while the pull request stays open.
const mergeFailure = computed(() => {
    const message = readiness.value?.mergeFailureMessage
    if (!message || readiness.value?.state === 'merged' || !access.value) return null
    return `${providerLabel(access.value.provider)} could not complete the pull request: ${message}`
})
const notice = computed(() => props.actions.notice.value)
const failure = computed(() => {
    const reason = access.value?.readinessFailure
    return reason ? LIVE_FAILURE_REASONS[reason] : ''
})
// The line shows the failed read, the parts of the access, or that the first read runs. A merged pull request without
// checks has no part, so the line stays empty and is left out.
const hasLine = computed(() => {
    if (props.actions.error.value) return true
    const current = access.value
    if (!current) return props.actions.loading.value
    return !!(summary.value || checks.value || completionRequested.value || readiness.value?.autoCompleteSetBy
        || failure.value)
})
const lineRef = ref<HTMLElement | null>(null)
const statusRef = ref<HTMLElement | null>(null)
const detailsRef = ref<HTMLElement | null>(null)
const detailsOpen = ref(false)
const detailsId = useId()
const placement = ref<PopoverPlacement | null>(null)
// The panel has a fixed position at the chip and stays within the viewport, also for a chip near its right edge.
const detailsStyle = computed(() => placement.value
    ? { top: `${placement.value.top}px`, left: `${placement.value.left}px`, maxHeight: `${placement.value.maxHeight}px` }
    : undefined)
// The empty list of blockers states that no policy blocks the merge only when the provider reports the mergeability.
// While the provider checks the mergeability, or when it does not report it, the list states only that the provider
// reported no blocker.
const emptyText = computed(() => {
    switch (readiness.value?.mergeability) {
        case 'mergeable': return 'No policy blocks the merge.'
        case 'conflicts': return 'No policy blocks the merge besides the conflicts.'
        default: return 'The provider has reported no blocker.'
    }
})

async function placeDetails(): Promise<void> {
    await nextTick()
    const trigger = statusRef.value
    const panel = detailsRef.value
    if (!detailsOpen.value || !trigger || !panel) return
    placement.value = placePopover(
        trigger.getBoundingClientRect(),
        { width: panel.offsetWidth, height: panel.scrollHeight },
        viewportSize(),
    )
}

function toggleDetails(): void {
    detailsOpen.value = !detailsOpen.value
    if (detailsOpen.value) void placeDetails()
}

function onViewportChange(): void {
    if (detailsOpen.value) void placeDetails()
}
// The chip shows the blockers counted by status, or the checks, a requested completion and the auto-complete when no
// blocker stands. The panel lists each of them.
const statusDetail = computed(() => {
    if (summary.value?.counts) return summary.value.counts
    const parts = [
        ...(checks.value ? [summary.value ? checks.value.label.toLowerCase() : checks.value.label] : []),
        ...(completionRequested.value ? ['completion requested'] : []),
        ...(readiness.value?.autoCompleteSetBy ? ['auto-complete set'] : []),
    ]
    return parts.join(', ')
})
const statusTitle = computed(() => [summary.value?.label, ...(summary.value?.blockers ?? [])].filter(Boolean).join('\n') || undefined)

function onPointer(event: MouseEvent): void {
    if (detailsOpen.value && !event.composedPath().includes(lineRef.value as EventTarget)) detailsOpen.value = false
}

function onKeydown(event: KeyboardEvent): void {
    if (detailsOpen.value && event.key === 'Escape') detailsOpen.value = false
}

onMounted(() => {
    document.addEventListener('click', onPointer)
    document.addEventListener('keydown', onKeydown)
    window.addEventListener('resize', onViewportChange)
    window.addEventListener('scroll', onViewportChange, true)
})
onBeforeUnmount(() => {
    document.removeEventListener('click', onPointer)
    document.removeEventListener('keydown', onKeydown)
    window.removeEventListener('resize', onViewportChange)
    window.removeEventListener('scroll', onViewportChange, true)
})

const stateRunning = computed(() => props.stateActions?.runningText.value ?? '')
const stateNotice = computed(() => props.stateActions?.notice.value ?? null)
const shown = computed(() => hasLine.value || !!mergeFailure.value || !!mergeNote.value || (!!notice.value && !props.actions.noticeInDialog.value) || !!stateRunning.value || !!stateNotice.value)
</script>

<style scoped>
/* The parts stand as chips in the row of the PR view below the title. A notice takes its own row below the chips. */
.readiness {
    display: contents;
}

/* The chip and its panel stand in the row of the PR view below the title; the panel opens at the chip. */
.readiness-line {
    position: relative;
    display: inline-flex;
    align-items: center;
    gap: 0.4rem;
}

.readiness-status {
    border: 1px solid transparent;
    font: inherit;
    font-size: 0.76rem;
    cursor: pointer;
}

.readiness-status:hover,
.readiness-status[aria-expanded="true"] {
    border-color: var(--color-border);
}

.readiness-status-detail {
    color: var(--color-text-muted);
}

.readiness-details {
    position: fixed;
    z-index: 60;
    width: max-content;
    max-width: min(28rem, calc(100vw - 2rem));
    overflow-y: auto;
    padding: 0.5rem 0.65rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.readiness-list {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    margin: 0;
    padding: 0;
    list-style: none;
    font-size: 0.8rem;
}

.readiness-item {
    display: flex;
    align-items: center;
    gap: 0.35rem;
}

.readiness-empty {
    color: var(--color-text-muted);
}

.readiness-notice {
    display: flex;
    flex: 1 0 100%;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 0.3rem 0.75rem;
    order: 1;
    margin: 0;
    color: var(--color-text-muted);
}

.readiness-part {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.1rem 0.5rem;
    border-radius: var(--radius-pill);
    background: var(--color-muted-soft);
    font-size: 0.76rem;
}

.readiness-part strong {
    font-weight: 600;
}

.readiness-blocker {
    color: var(--color-text);
}

.readiness-part--ready {
    color: var(--color-success);
}

.readiness-part--waiting,
.readiness-part--blocked {
    color: var(--color-warning);
}

.readiness-part--failed {
    color: var(--color-danger);
}

.readiness-link,
.readiness-button {
    margin-left: 0.3rem;
    color: var(--color-accent);
}

.readiness-button {
    padding: 0;
    border: 0;
    background: none;
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
}

.readiness-progress {
    align-self: center;
}

.readiness-notice--error {
    color: var(--color-danger);
}

.readiness-notice--notice {
    color: var(--color-warning);
}
</style>
