<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div ref="rootRef" class="thread-status-menu">
        <button
            ref="triggerRef"
            type="button"
            class="thread-status-trigger"
            :disabled="disabled"
            :aria-expanded="isOpen"
            :aria-controls="listId"
            :aria-label="`Status ${threadStatusLabel(status)}. Change the status of the thread`"
            :aria-busy="busy"
            data-testid="thread-status-menu"
            @click="isOpen = !isOpen"
        >
            <ThreadStatusChip :status="status">
                <v-progress-circular v-if="busy" indeterminate size="10" width="2" class="thread-status-progress" />
                <i v-else class="fi fi-rr-angle-small-down thread-status-caret" aria-hidden="true"></i>
            </ThreadStatusChip>
        </button>
        <ul v-if="isOpen" :id="listId" class="card thread-status-list" aria-label="Status of the thread">
            <li v-for="choice in choices" :key="choice.status">
                <button
                    type="button"
                    class="thread-status-item"
                    :aria-pressed="isCurrent(choice.status)"
                    data-testid="thread-status-choice"
                    @click="choose(choice.status)"
                >
                    <i :class="isCurrent(choice.status) ? 'fi fi-rr-check' : 'thread-status-blank'" aria-hidden="true"></i>
                    {{ choice.label }}
                </button>
            </li>
        </ul>
    </div>
</template>

<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import type { StatusChoice } from '@/features/pull-requests/pullRequestCommentRules'
import ThreadStatusChip from '@/features/reviews/components/ThreadStatusChip.vue'
import { threadStatusLabel } from '@/features/reviews/threadDisplay'
import type { PullRequestThreadStatusName } from '@/services/pullRequestCommentsService'

const props = withDefaults(defineProps<{
    /** The status of the thread as the provider names it. */
    status: string
    choices: StatusChoice[]
    disabled?: boolean
    /** True while the change of this thread's status runs. */
    busy?: boolean
}>(), {
    disabled: false,
    busy: false,
})

const emit = defineEmits<{ select: [status: PullRequestThreadStatusName] }>()

const rootRef = ref<HTMLElement | null>(null)
const triggerRef = ref<HTMLButtonElement | null>(null)
const isOpen = ref(false)
const listId = useId()

function isCurrent(status: string): boolean {
    return status.toLowerCase() === props.status.trim().toLowerCase()
}

// A choice removes the focused button with the list, so the focus returns to the chip that opened it.
function choose(status: PullRequestThreadStatusName): void {
    isOpen.value = false
    triggerRef.value?.focus()
    if (!isCurrent(status)) emit('select', status)
}

// The click on a trigger reaches the document as well, so opening the list of another thread closes this one.
function handleDocumentClick(event: MouseEvent): void {
    const target = event.target as Node | null
    if (isOpen.value && rootRef.value && target && !rootRef.value.contains(target)) isOpen.value = false
}

// The control is a button that shows a list of buttons, without the arrow key navigation of a menu. Escape closes the
// list and returns the focus to the chip.
function handleKeydown(event: KeyboardEvent): void {
    if (!isOpen.value || event.key !== 'Escape') return
    isOpen.value = false
    triggerRef.value?.focus()
}

watch(() => props.disabled, (disabled) => {
    if (disabled) isOpen.value = false
})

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
.thread-status-menu {
    position: relative;
    display: inline-flex;
}

.thread-status-trigger {
    padding: 0;
    border: 0;
    border-radius: var(--radius-pill);
    background: none;
    cursor: pointer;
}

.thread-status-trigger:disabled {
    cursor: not-allowed;
    opacity: 0.7;
}

.thread-status-trigger:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: 2px;
}

.thread-status-caret {
    margin-left: 0.2rem;
    font-size: 0.7rem;
}

.thread-status-progress {
    margin-left: 0.3rem;
}

.thread-status-list {
    position: absolute;
    top: calc(100% + 0.3rem);
    right: 0;
    z-index: 50;
    min-width: 9rem;
    margin: 0;
    padding: 0.3rem;
    list-style: none;
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    box-shadow: 0 8px 24px rgb(0 0 0 / 35%);
}

.thread-status-item {
    display: flex;
    align-items: center;
    gap: 0.45rem;
    width: 100%;
    padding: 0.35rem 0.55rem;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.82rem;
    text-align: left;
    cursor: pointer;
    white-space: nowrap;
}

.thread-status-item:hover {
    background: var(--color-surface-raised);
}

.thread-status-blank {
    display: inline-block;
    width: 1em;
}
</style>
