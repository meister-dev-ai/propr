<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <input
        ref="input"
        type="checkbox"
        class="review-mark-checkbox"
        data-testid="review-mark-checkbox"
        :data-review-path="path"
        :data-mixed="state === 'some' ? '' : undefined"
        :checked="state === 'all'"
        :aria-checked="state === 'some' ? 'mixed' : state === 'all'"
        :aria-label="label"
        :title="label"
        :disabled="disabled"
        @click.stop
        @change="onChange"
    />
</template>

<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import type { ReviewedState } from '@/features/reviews/browserReviewMarks'

const props = withDefaults(defineProps<{
    /** Whether all, some or none of the files are reviewed. One file is either all or none. */
    state: ReviewedState
    /** The path of the file or folder, for the label. */
    path: string
    disabled?: boolean
}>(), { disabled: false })

const emit = defineEmits<{
    /** True to mark the files as reviewed, false to remove their marks. */
    (event: 'toggle', reviewed: boolean): void
}>()

const input = ref<HTMLInputElement | null>(null)

// A click marks every file unless all of them are reviewed, so a folder with some reviewed files becomes fully reviewed.
const label = computed(() => `${props.state === 'all' ? 'Mark as unreviewed' : 'Mark as reviewed'} · ${props.path}`)

// The indeterminate state of a checkbox exists only as a property of the element.
function syncIndeterminate(): void {
    if (input.value) input.value.indeterminate = props.state === 'some'
}
onMounted(syncIndeterminate)
watch(() => props.state, syncIndeterminate, { flush: 'post' })

// The browser changes the box before the marks change. The box returns to the shown state and follows the marks when
// they change.
function onChange(event: Event): void {
    const element = event.target as HTMLInputElement
    element.checked = props.state === 'all'
    syncIndeterminate()
    emit('toggle', props.state !== 'all')
}
</script>

<style scoped>
.review-mark-checkbox {
    flex: 0 0 auto;
    width: 0.95rem;
    height: 0.95rem;
    margin: 0 0.3rem;
    accent-color: var(--color-success, var(--color-accent));
    cursor: pointer;
}

.review-mark-checkbox:disabled {
    cursor: not-allowed;
    opacity: 0.45;
}

.review-mark-checkbox:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: 1px;
}
</style>
