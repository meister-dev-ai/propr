<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div ref="rootRef" class="multi-filter">
        <span :id="labelId">{{ label }}</span>
        <button
            ref="triggerRef"
            type="button"
            class="multi-filter-trigger"
            :class="{ 'multi-filter-trigger--set': selected.length > 0 }"
            :title="selected.length > 1 ? selectedLabels.join(', ') : undefined"
            :aria-labelledby="`${labelId} ${valueId}`"
            :aria-expanded="isOpen"
            :aria-controls="panelId"
            :data-testid="testId"
            @click="toggle"
        >
            <span :id="valueId" class="multi-filter-value">{{ valueText }}</span>
            <i class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
        </button>
        <div v-if="isOpen" :id="panelId" ref="panelRef" class="card multi-filter-panel" :class="{ 'multi-filter-panel--end': alignEnd }" role="group" :aria-labelledby="labelId" :data-testid="`${testId}-panel`">
            <input
                ref="searchRef"
                v-model="query"
                type="search"
                class="multi-filter-search"
                placeholder="Search"
                :aria-label="`Search in ${label}`"
                :data-testid="`${testId}-search`"
            />
            <div class="multi-filter-options">
                <label v-for="option in shownOptions" :key="option.value" class="multi-filter-option" :title="option.label">
                    <input
                        type="checkbox"
                        :checked="isSelected(option.value)"
                        :data-testid="`${testId}-option`"
                        :data-value="option.value"
                        @change="toggleValue(option.value)"
                    />
                    <span>{{ option.label }}</span>
                </label>
                <p v-if="shownOptions.length === 0" class="multi-filter-empty">No matches.</p>
            </div>
            <button
                v-if="selected.length > 0"
                type="button"
                class="multi-filter-clear"
                :data-testid="`${testId}-clear`"
                @click="clear"
            >
                Clear selection
            </button>
        </div>
    </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId } from 'vue'

export interface MultiFilterOption {
    value: string
    label: string
}

// A filter of the pull request list that takes several values. Without a value the filter does not apply.
const props = defineProps<{
    label: string
    options: MultiFilterOption[]
    testId: string
}>()
const selected = defineModel<string[]>({ required: true })

const rootRef = ref<HTMLElement | null>(null)
const triggerRef = ref<HTMLButtonElement | null>(null)
const searchRef = ref<HTMLInputElement | null>(null)
const panelRef = ref<HTMLElement | null>(null)
// A panel that would reach past the right edge of the window opens to the left of the trigger.
const alignEnd = ref(false)
const labelId = useId()
const valueId = useId()
const panelId = useId()
const isOpen = ref(false)
const query = ref('')

// The API compares the values without case, and so does the selection.
const same = (left: string, right: string) => left.toLowerCase() === right.toLowerCase()
const isSelected = (value: string) => selected.value.some((candidate) => same(candidate, value))
// A selected value stays listed when the choices no longer contain it, so the user can remove it.
const allOptions = computed<MultiFilterOption[]>(() => [
    ...props.options,
    ...selected.value
        .filter((value) => !props.options.some((option) => same(option.value, value)))
        .map((value) => ({ value, label: value })),
])
const shownOptions = computed(() => {
    const text = query.value.trim().toLowerCase()
    return allOptions.value.filter((option) =>
        option.label.toLowerCase().includes(text) || option.value.toLowerCase().includes(text))
})
const selectedLabels = computed(() => allOptions.value.filter((option) => isSelected(option.value)).map((option) => option.label))
const valueText = computed(() => {
    if (selected.value.length === 0) return 'All'
    return selected.value.length === 1 ? selectedLabels.value[0] : `${selected.value.length} selected`
})

function toggleValue(value: string): void {
    selected.value = isSelected(value)
        ? selected.value.filter((candidate) => !same(candidate, value))
        : [...selected.value, value]
}

// The button disappears with the selection, so the focus moves to the search field.
function clear(): void {
    selected.value = []
    searchRef.value?.focus()
}

async function toggle(): Promise<void> {
    isOpen.value = !isOpen.value
    query.value = ''
    if (!isOpen.value) return
    alignEnd.value = false
    await nextTick()
    alignEnd.value = (panelRef.value?.getBoundingClientRect().right ?? 0) > document.documentElement.clientWidth
    searchRef.value?.focus()
}

function onPointer(event: MouseEvent): void {
    if (isOpen.value && !event.composedPath().includes(rootRef.value as EventTarget)) isOpen.value = false
}

// Escape closes the panel. When the focus is in the panel, it moves to the trigger.
function onKeydown(event: KeyboardEvent): void {
    if (!isOpen.value || event.key !== 'Escape') return
    const focusInside = !!rootRef.value?.contains(document.activeElement)
    isOpen.value = false
    if (focusInside) triggerRef.value?.focus()
}

onMounted(() => {
    document.addEventListener('click', onPointer)
    document.addEventListener('keydown', onKeydown)
})
onBeforeUnmount(() => {
    document.removeEventListener('click', onPointer)
    document.removeEventListener('keydown', onKeydown)
})
</script>

<style scoped>
.multi-filter {
    position: relative;
    display: flex;
    align-items: center;
    gap: 0.35rem;
    color: var(--color-text-muted);
    font-size: 0.72rem;
    white-space: nowrap;
}

.multi-filter-trigger {
    display: inline-flex;
    align-items: center;
    justify-content: space-between;
    gap: 0.35rem;
    max-width: 14rem;
    min-height: 1.85rem;
    padding: 0.2rem 0.4rem 0.2rem 0.45rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.78rem;
    cursor: pointer;
}

.multi-filter-trigger--set {
    border-color: var(--color-accent);
}

.multi-filter-value {
    overflow: hidden;
    text-overflow: ellipsis;
}

.multi-filter-panel {
    position: absolute;
    top: calc(100% + 0.35rem);
    left: 0;
    z-index: 50;
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    width: max-content;
    min-width: 14rem;
    max-width: min(26rem, calc(100vw - 2rem));
    padding: 0.5rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.multi-filter-panel--end {
    right: 0;
    left: auto;
}

.multi-filter-search {
    width: 100%;
    min-height: 1.85rem;
    padding: 0.2rem 0.45rem;
    font-size: 0.78rem;
}

.multi-filter-options {
    max-height: 18rem;
    overflow-y: auto;
}

.multi-filter-option {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    margin: 0;
    padding: 0.25rem 0.35rem;
    border-radius: var(--radius-xs);
    color: var(--color-text);
    font-size: 0.8rem;
    cursor: pointer;
}

.multi-filter-option:hover {
    background: var(--color-muted-soft);
}

.multi-filter-option input {
    flex: 0 0 auto;
    width: auto;
    margin: 0;
}

.multi-filter-option span {
    overflow: hidden;
    text-overflow: ellipsis;
}

.multi-filter-empty {
    margin: 0.25rem 0.35rem;
}

.multi-filter-clear {
    align-self: flex-start;
    padding: 0.1rem 0.35rem;
    border: none;
    background: transparent;
    color: var(--color-accent);
    font: inherit;
    font-size: 0.78rem;
    cursor: pointer;
}
</style>
