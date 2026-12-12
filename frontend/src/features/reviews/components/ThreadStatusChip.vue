<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <v-chip
        size="x-small"
        variant="tonal"
        class="thread-status-chip"
        :class="statusClass"
        data-testid="retained-thread-status"
    >
        {{ threadStatusLabel(status) }}
        <slot />
    </v-chip>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { threadStatusLabel } from '@/features/reviews/threadDisplay'

const props = defineProps<{
    /** The status of the thread as the provider names it, such as Active or WontFix. */
    status: string
}>()

const statusClass = computed(() => {
    switch (props.status.trim().toLowerCase().replace(/[\s']/g, '')) {
        case 'active':
            return 'thread-status-chip--active'
        case 'fixed':
            return 'thread-status-chip--fixed'
        case 'closed':
        case 'wontfix':
            return 'thread-status-chip--resolved'
        default:
            return 'thread-status-chip--default'
    }
})
</script>

<style scoped>
.thread-status-chip {
    text-transform: uppercase;
    letter-spacing: 0.04em;
    font-weight: 700;
}

.thread-status-chip--active {
    color: var(--color-info);
}

.thread-status-chip--fixed {
    color: var(--color-success);
}

.thread-status-chip--resolved {
    color: var(--color-warning);
}
</style>
