<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <span
        v-if="pausedClients.length > 0"
        class="paused-marker"
        :class="{ 'paused-marker--compact': compact }"
        :title="pausedTitle"
        data-testid="pull-request-paused"
    >
        <i class="fi fi-rr-pause-circle" aria-hidden="true"></i>
        <span :class="{ 'visually-hidden': compact }">Paused</span>
    </span>
</template>

<script lang="ts" setup>
import { computed } from 'vue'
import type { PullRequestHubItem } from '@/services/pullRequestHubService'
import { AUTOMATIC_REVIEW_PAUSE_TEXT } from '@/features/pull-requests/pullRequestFormat'

// The compact marker shows the icon alone, for the status column of the pull request list. The word stays for screen
// readers, and the tooltip explains the pause in both forms.
const props = defineProps<{ item: PullRequestHubItem, compact?: boolean }>()

const pausedClients = computed(() => props.item.clients.filter((client) => client.automaticReviewsSuppressed))

const pausedTitle = computed(() =>
  props.item.clients.length > 1
    ? `A user stopped the review in ${pausedClients.value.map((client) => client.clientName).join(', ')}. ` +
      `In ${pausedClients.value.length === 1 ? 'this client' : 'these clients'}, ${AUTOMATIC_REVIEW_PAUSE_TEXT}`
    : `A user stopped the review. ${AUTOMATIC_REVIEW_PAUSE_TEXT}`)
</script>

<style scoped>
.paused-marker {
    display: inline-flex;
    align-items: center;
    gap: 0.3rem;
    padding: 0.05rem 0.45rem;
    border-radius: var(--radius-pill);
    background: var(--surface-active);
    color: var(--color-text-muted);
    font-size: 0.7rem;
    font-weight: 600;
    white-space: nowrap;
    cursor: help;
}

.paused-marker--compact {
    padding: 0;
    background: transparent;
    font-size: 1rem;
}

.visually-hidden {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
}
</style>
