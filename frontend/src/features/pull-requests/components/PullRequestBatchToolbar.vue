<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div class="batch-toolbar" role="toolbar" aria-label="Actions on the selected pull requests" data-testid="pr-batch-toolbar">
        <span class="batch-count" data-testid="pr-batch-count">{{ toolbar.count }} selected</span>
        <button
            type="button"
            class="btn-secondary batch-button"
            :disabled="toolbar.mergeBlocked !== null"
            data-testid="pr-batch-merge"
            @click="batch.open('merge')"
        >
            <i class="fi fi-rr-code-merge" aria-hidden="true"></i>
            {{ toolbar.mergeLabel }}
        </button>
        <button
            v-if="toolbar.bypassOffered"
            type="button"
            class="btn-secondary batch-button"
            :disabled="toolbar.mergeBlocked !== null"
            data-testid="pr-batch-bypass"
            @click="batch.open('bypass')"
        >
            <i class="fi fi-rr-lock" aria-hidden="true"></i>
            Complete with bypass…
        </button>
        <button
            type="button"
            class="btn-secondary batch-button"
            :disabled="toolbar.closeBlocked !== null"
            data-testid="pr-batch-close"
            @click="batch.open('close')"
        >
            <i class="fi fi-rr-cross-circle" aria-hidden="true"></i>
            {{ toolbar.closeLabel }}
        </button>
        <button type="button" class="batch-clear" data-testid="pr-batch-clear" @click="batch.clear()">Clear selection</button>
        <p v-if="message" class="batch-toolbar-message" data-testid="pr-batch-message">{{ message }}</p>
    </div>
</template>

<script lang="ts" setup>
import { computed } from 'vue'
import type { UsePullRequestBatch } from '@/features/pull-requests/usePullRequestBatch'

const props = defineProps<{ batch: UsePullRequestBatch }>()

const toolbar = computed(() => props.batch.toolbar.value)
// The reason why an action is not possible stands in the toolbar, so it is visible without a tooltip.
const message = computed(() => toolbar.value.closeBlocked ?? toolbar.value.mergeBlocked)
</script>

<style scoped>
/*
 * The toolbar stays at the top of the window while the user scrolls through a long list and selects rows further down.
 * Its tinted background is drawn over the surface colour, so the rows below it do not show through.
 */
.batch-toolbar {
    position: sticky;
    top: 0.5rem;
    z-index: 3;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.4rem 0.6rem;
    padding: 0.45rem 0.6rem;
    margin-bottom: 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: linear-gradient(var(--surface-active), var(--surface-active)), var(--color-surface);
    box-shadow: 0 0.35rem 1rem rgba(0, 0, 0, 0.35);
}

.batch-count {
    margin-right: 0.4rem;
    font-size: 0.85rem;
    font-weight: 600;
    white-space: nowrap;
}

.batch-button {
    gap: 0.4rem;
    padding: 0.3rem 0.85rem;
    font-size: 0.8rem;
    white-space: nowrap;
}

.batch-clear {
    padding: 0.2rem;
    border: none;
    background: transparent;
    color: var(--color-accent);
    font-size: 0.78rem;
    cursor: pointer;
}

.batch-toolbar-message {
    flex-basis: 100%;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.78rem;
}
</style>
