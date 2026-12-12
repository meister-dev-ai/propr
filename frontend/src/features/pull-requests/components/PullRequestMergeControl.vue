<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="merge.shown.value" class="merge-control" data-testid="pr-merge-control">
        <button
            type="button"
            class="merge-button"
            :class="{ 'merge-button--ready': ready }"
            :disabled="!merge.available.value || merge.isOpen.value || merge.blocked.value"
            :title="title"
            data-testid="pr-merge-button"
            @click="merge.open()"
        >
            <i class="fi fi-rr-code-merge" aria-hidden="true"></i>
            <span>{{ merge.label.value }}</span>
        </button>
    </div>
    <!--
        The dialog is mounted independently of the button. When a read of the access hides the button, such as after a
        refused token, the open dialog stays with the refusal until the user closes it.
    -->
    <PullRequestMergeDialog
        :merge="merge"
        :number="number"
        :source-branch="sourceBranch"
        :target-branch="targetBranch"
        @load-new-commits="emit('load-new-commits')"
    />
</template>

<script setup lang="ts">
import { computed } from 'vue'
import PullRequestMergeDialog from '@/features/pull-requests/components/PullRequestMergeDialog.vue'
import type { UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'

const props = defineProps<{
    merge: UsePullRequestMerge
    /** The number of the pull request, which the title of the dialog names. */
    number: number
    sourceBranch: string | null
    targetBranch: string | null
}>()

const emit = defineEmits<{ 'load-new-commits': [] }>()

/** The button stands out while the provider reports the pull request as mergeable. */
const ready = computed(() => props.merge.available.value && props.merge.readiness.value?.mergeability === 'mergeable')

// A disabled button carries the reason, which the readiness line shows as well; an enabled one names what it does.
const title = computed(() => {
    const action = props.merge.action.value
    if (action && !action.available) return action.message ?? `You cannot ${action.label.toLowerCase()} this pull request now.`
    return `${props.merge.label.value} the pull request on ${props.merge.providerName.value}`
})
</script>

<style scoped>
.merge-control {
    display: inline-flex;
    align-items: center;
}

.merge-button {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.35rem 0.6rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text-muted);
    font: inherit;
    font-size: 0.8rem;
    font-weight: 600;
    line-height: 1;
    white-space: nowrap;
    cursor: pointer;
}

.merge-button--ready {
    border-color: var(--color-success);
    background: var(--color-success-soft);
    color: var(--color-success);
}

.merge-button:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--color-text);
}

.merge-button:disabled {
    opacity: 0.6;
    cursor: not-allowed;
}
</style>
