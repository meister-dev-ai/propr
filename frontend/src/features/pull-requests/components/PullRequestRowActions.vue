<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div ref="rootRef" class="row-actions" data-testid="pull-request-row-actions">
        <div v-if="stopClients.length > 0 || startClients.length > 0" class="review-buttons">
            <div v-if="stopClients.length > 0" class="action-menu">
                <button
                    ref="stopTriggerRef"
                    type="button"
                    class="btn-ghost row-action"
                    :disabled="busy"
                    :title="stopLabel"
                    :aria-label="stopLabel"
                    :aria-expanded="stopClients.length > 1 ? openMenu === 'stop' : undefined"
                    :aria-controls="stopClients.length > 1 && openMenu === 'stop' ? `${pickerId}-stop` : undefined"
                    data-testid="pull-request-stop"
                    @click="onStop"
                >
                    <i class="fi fi-rr-stop-circle" aria-hidden="true"></i>
                    <i v-if="stopClients.length > 1" class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
                </button>
                <ul
                    v-if="openMenu === 'stop'"
                    :id="`${pickerId}-stop`"
                    ref="pickerRef"
                    class="card action-menu-list"
                    aria-label="Clients whose review stops"
                    data-testid="pull-request-stop-menu"
                >
                    <li v-for="client in stopClients" :key="client.clientId">
                        <button
                            type="button"
                            class="action-menu-item"
                            data-testid="pull-request-stop-client"
                            @click="stop(client)"
                        >{{ client.clientName }}</button>
                    </li>
                </ul>
            </div>

            <div v-if="startClients.length > 0" class="action-menu">
                <button
                    ref="startTriggerRef"
                    type="button"
                    class="btn-ghost row-action"
                    :disabled="busy"
                    :title="startLabel"
                    :aria-label="startLabel"
                    :aria-expanded="startClients.length > 1 ? openMenu === 'start' : undefined"
                    :aria-controls="startClients.length > 1 && openMenu === 'start' ? `${pickerId}-start` : undefined"
                    data-testid="pull-request-start"
                    @click="onStart"
                >
                    <i class="fi fi-rr-play" aria-hidden="true"></i>
                    <i v-if="startClients.length > 1" class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
                </button>
                <ul
                    v-if="openMenu === 'start'"
                    :id="`${pickerId}-start`"
                    ref="pickerRef"
                    class="card action-menu-list"
                    aria-label="Clients that can start the review"
                    data-testid="pull-request-start-menu"
                >
                    <li v-for="client in startClients" :key="client.clientId">
                        <button
                            type="button"
                            class="action-menu-item"
                            data-testid="pull-request-start-client"
                            @click="start(client)"
                        >{{ client.clientName }}</button>
                    </li>
                </ul>
            </div>
        </div>

        <slot />
    </div>
</template>

<script lang="ts" setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId } from 'vue'
import { RoleLevel } from '@/composables/roles'
import { useSession } from '@/composables/useSession'
import {
  startPullRequestReview,
  stopPullRequestReview,
  type PullRequestClient,
  type PullRequestHubItem,
} from '@/services/pullRequestHubService'
import type { SubmitReviewByCoordinatesOutcome } from '@/services/jobsService'
import { AUTOMATIC_REVIEW_PAUSE_TEXT } from '@/features/pull-requests/pullRequestFormat'
import type { PullRequestRowMessage } from '@/features/pull-requests/usePullRequestRowMessages'
import { UNFINISHED_REVIEW_STATUSES } from '@/utils/reviewProgress'

const STOP_TOOLTIP = `Stop the review. ${AUTOMATIC_REVIEW_PAUSE_TEXT}`

const props = defineProps<{ item: PullRequestHubItem }>()
// The row shows the message of an action below its cells, so a message does not change the height of the row. An
// action starts with null, which removes the message of the previous action.
const emit = defineEmits<{ changed: []; message: [message: PullRequestRowMessage | null] }>()

const { hasClientRole } = useSession()

const rootRef = ref<HTMLElement | null>(null)
const stopTriggerRef = ref<HTMLButtonElement | null>(null)
const startTriggerRef = ref<HTMLButtonElement | null>(null)
const pickerRef = ref<HTMLElement | null>(null)
const pickerId = useId()
const openMenu = ref<'start' | 'stop' | null>(null)
const busy = ref(false)

/** What a refused start means to the person who clicked it. The API adds a reason to most refusals. */
const OUTCOME_TEXT: Record<SubmitReviewByCoordinatesOutcome, string> = {
  submitted: 'Review queued.',
  duplicateActiveJob: 'A review of this revision is already running.',
  notAuthorized: 'This client may not review the pull request.',
  pullRequestNotFound: 'The provider reports no such pull request.',
  revisionUnresolvable: 'The provider could not be asked which revision the pull request is at.',
  notSubmittable: 'The pull request cannot be reviewed right now.',
  submissionFailed: 'The pull request resolved, but queueing the review failed.',
}

const userClients = computed(() =>
  props.item.clients.filter((client) => hasClientRole(client.clientId, RoleLevel.User)))

const startClients = computed(() =>
  props.item.state === 'open' || props.item.state === 'draft' ? userClients.value : [])

// The stop of a client stops every unfinished review of the pull request in the client. The latest review can have
// finished while an older review still runs, so the server reports the unfinished reviews apart from the latest one.
const stopClients = computed(() =>
  userClients.value.filter((client) =>
    client.hasActiveReview || (client.latestReview !== null && UNFINISHED_REVIEW_STATUSES.has(client.latestReview.status))))

// The buttons show an icon, so the tooltip and the accessible name state the action.
const stopLabel = computed(() => stopClients.value.length === 1 ? STOP_TOOLTIP : 'Stop a review: choose the client whose review stops')

const startLabel = computed(() => startClients.value.length === 1
  ? `Start a review in ${startClients.value[0]!.clientName}`
  : 'Start a review: choose the client that starts it')

function inClient(client: PullRequestClient): string {
  return props.item.clients.length > 1 ? ` in ${client.clientName}` : ''
}

function show(client: PullRequestClient, text: string, isError: boolean) {
  emit('message', { text, isError, clientId: client.clientId })
}

// The picker of a pull request reached by several clients receives the focus on its first client, so the keyboard
// continues in the list that just opened.
async function togglePicker(kind: 'start' | 'stop') {
  if (openMenu.value === kind) {
    openMenu.value = null
    return
  }
  openMenu.value = kind
  await nextTick()
  pickerRef.value?.querySelector<HTMLButtonElement>('button')?.focus()
}

function onStart() {
  if (startClients.value.length === 1) {
    void start(startClients.value[0]!)
    return
  }
  void togglePicker('start')
}

function onStop() {
  if (stopClients.value.length === 1) {
    void stop(stopClients.value[0]!)
    return
  }
  void togglePicker('stop')
}

async function start(client: PullRequestClient) {
  openMenu.value = null
  busy.value = true
  emit('message', null)
  try {
    const result = await startPullRequestReview(client, props.item.number)
    if (result.outcome === 'submitted') {
      show(client, `Review queued${inClient(client)}.`, false)
      emit('changed')
    } else if (result.outcome === 'duplicateActiveJob') {
      show(client, OUTCOME_TEXT.duplicateActiveJob, false)
      emit('changed')
    } else {
      show(client, result.reason || OUTCOME_TEXT[result.outcome] || 'The review could not be started.', true)
    }
  } catch (err) {
    show(client, err instanceof Error ? err.message : 'The review could not be started.', true)
  } finally {
    busy.value = false
  }
}

async function stop(client: PullRequestClient) {
  openMenu.value = null
  busy.value = true
  emit('message', null)
  try {
    const result = await stopPullRequestReview(client, props.item.number)
    show(
      client,
      result.stoppedJobIds.length > 0
        ? `Review stopped${inClient(client)}. ${AUTOMATIC_REVIEW_PAUSE_TEXT}`
        : `No review was running${inClient(client)}. ${AUTOMATIC_REVIEW_PAUSE_TEXT}`,
      false)
    emit('changed')
  } catch (err) {
    show(client, err instanceof Error ? err.message : 'The review could not be stopped.', true)
  } finally {
    busy.value = false
  }
}

// Every row listens on the document, and the triggers let their click reach it, so the trigger of one row closes an
// open picker of another row.
function handleDocumentClick(event: MouseEvent) {
  const target = event.target as Node | null
  if (openMenu.value && rootRef.value && target && !rootRef.value.contains(target)) {
    openMenu.value = null
  }
}

// Escape closes the picker and returns the focus to the button that opened it.
function handleKeydown(event: KeyboardEvent) {
  if (openMenu.value && event.key === 'Escape') {
    const trigger = openMenu.value === 'stop' ? stopTriggerRef.value : startTriggerRef.value
    openMenu.value = null
    trigger?.focus()
  }
}

onMounted(() => {
  document.addEventListener('click', handleDocumentClick)
  document.addEventListener('keydown', handleKeydown)
})

onBeforeUnmount(() => {
  document.removeEventListener('click', handleDocumentClick)
  document.removeEventListener('keydown', handleKeydown)
})
</script>

<style scoped>
/*
 * The review buttons and the link to the review view stay on one line at the right edge of the actions column, whose
 * width the table fixes. The link to the review view therefore keeps its position in every row.
 */
.row-actions {
    display: flex;
    flex-wrap: nowrap;
    justify-content: flex-end;
    align-items: center;
    gap: 0.35rem;
    white-space: nowrap;
}

.review-buttons {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
}

.row-action {
    gap: 0.15rem;
    padding: 0.25rem 0.4rem;
    border-color: var(--color-border);
    font-size: 0.8rem;
    line-height: 1;
}

.row-action .fi-rr-angle-small-down {
    font-size: 0.7rem;
}


.action-menu {
    position: relative;
    display: inline-flex;
}

.action-menu-list {
    position: absolute;
    top: calc(100% + 0.35rem);
    right: 0;
    z-index: 50;
    min-width: 10rem;
    margin: 0;
    padding: 0.35rem;
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 0.15rem;
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.action-menu-item {
    width: 100%;
    padding: 0.45rem 0.6rem;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font-size: 0.85rem;
    text-align: left;
    white-space: nowrap;
    cursor: pointer;
}

.action-menu-item:hover,
.action-menu-item:focus-visible {
    background: rgba(255, 255, 255, 0.06);
}
</style>
