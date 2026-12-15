<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <span
        v-if="kind"
        class="change-kind-mark"
        :class="`change-kind-mark--${kind.tone}`"
        role="img"
        :aria-label="kind.label"
        :title="kind.label"
    >{{ kind.letter }}</span>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { changeKindOf } from './changeKind'

// The change of a file as one letter, such as M for a modified file. The tooltip and the accessible name state the
// change in words.
const props = defineProps<{ changeType: string | null | undefined }>()

const kind = computed(() => changeKindOf(props.changeType))
</script>

<style scoped>
.change-kind-mark {
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    justify-content: center;
    width: 1.05rem;
    height: 1.05rem;
    border-radius: var(--radius-xs);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.68rem;
    font-weight: 700;
    line-height: 1;
    cursor: default;
}

.change-kind-mark--added {
    background: var(--color-success-soft);
    color: var(--color-success);
}

.change-kind-mark--deleted {
    background: var(--color-danger-soft);
    color: var(--color-danger);
}

.change-kind-mark--modified {
    background: var(--color-warning-soft);
    color: var(--color-warning);
}

.change-kind-mark--moved {
    background: var(--color-info-soft);
    color: var(--color-info);
}

.change-kind-mark--other {
    background: var(--surface-active);
    color: var(--color-text-muted);
}
</style>
