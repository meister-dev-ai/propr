<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<!--
    A button that opens a panel with secondary filters of a filter row, followed by one removable chip per active
    filter. The filter row keeps its main fields visible and the rest moves into the panel, so the row stays on one
    line. The parent owns the filter values: it fills the panel through the default slot, names the active filters in
    `chips` and clears a filter when a chip emits `remove`.
-->
<template>
    <div ref="rootRef" class="filter-panel-menu">
        <button
            ref="triggerRef"
            type="button"
            class="filter-panel-trigger"
            :class="{ 'filter-panel-trigger--set': chips.length > 0 }"
            :aria-expanded="isOpen"
            :aria-controls="panelId"
            :aria-label="chips.length > 0 ? `${label}, ${chips.length} active` : label"
            :data-testid="testId"
            @click="toggle"
        >
            <i class="fi fi-rr-filter" aria-hidden="true"></i>
            <span>{{ label }}</span>
            <span v-if="chips.length > 0" class="filter-panel-count" aria-hidden="true" :data-testid="`${testId}-count`">{{ chips.length }}</span>
        </button>
        <div
            v-if="isOpen"
            :id="panelId"
            ref="panelRef"
            class="card filter-panel"
            :style="panelStyle"
            role="group"
            :aria-label="label"
            :data-testid="`${testId}-panel`"
        >
            <slot />
        </div>
        <ul v-if="chips.length > 0" ref="chipsRef" class="filter-panel-chips" :aria-label="`Active ${label.toLowerCase()}`">
            <li v-for="(chip, index) in chips" :key="chip.key">
                <button
                    type="button"
                    class="filter-panel-chip"
                    :title="`Remove the filter ${chip.label}`"
                    :aria-label="`Remove the filter ${chip.label}`"
                    :data-testid="`${testId}-chip`"
                    :data-key="chip.key"
                    @click="removeChip(chip.key, index)"
                >
                    <span class="filter-panel-chip-label">{{ chip.label }}</span>
                    <i class="fi fi-rr-cross-small" aria-hidden="true"></i>
                </button>
            </li>
        </ul>
    </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import { placePopover, viewportSize, type PopoverPlacement } from './popoverPlacement'

export interface FilterChip {
    /** The key that `remove` reports back to the parent. */
    key: string
    /** The text of the chip, such as "Kind: Bug". */
    label: string
}

const props = withDefaults(defineProps<{
    chips: FilterChip[]
    testId: string
    label?: string
}>(), { label: 'Filters' })

const emit = defineEmits<{ remove: [key: string] }>()

const rootRef = ref<HTMLElement | null>(null)
const triggerRef = ref<HTMLButtonElement | null>(null)
const panelRef = ref<HTMLElement | null>(null)
const chipsRef = ref<HTMLElement | null>(null)
const panelId = useId()
const isOpen = ref(false)
const placement = ref<PopoverPlacement | null>(null)

// The panel has a fixed position, so a container that hides its overflow, such as a short conversation pane, does not
// clip it. The panel stays within the viewport and scrolls its fields when the viewport is too short for them.
const panelStyle = computed(() => placement.value
    ? { top: `${placement.value.top}px`, left: `${placement.value.left}px`, maxHeight: `${placement.value.maxHeight}px` }
    : undefined)

async function align(): Promise<void> {
    await nextTick()
    const trigger = triggerRef.value
    const panel = panelRef.value
    if (!trigger || !panel) return
    placement.value = placePopover(
        trigger.getBoundingClientRect(),
        { width: panel.offsetWidth, height: panel.scrollHeight },
        viewportSize(),
    )
}

async function toggle(): Promise<void> {
    isOpen.value = !isOpen.value
    if (!isOpen.value) return
    await align()
    panelRef.value?.querySelector<HTMLElement>('select, input, button')?.focus()
}

// A change of the window size or a scroll while the panel is open places the panel again at its trigger.
function onResize(): void {
    if (isOpen.value) void align()
}

function onPointer(event: MouseEvent): void {
    if (isOpen.value && !event.composedPath().includes(rootRef.value as EventTarget)) isOpen.value = false
}

// The removed chip had the focus. After the parent has removed the filter, the focus moves to the chip that took its
// place, to the chip before it when it was the last one, or to the trigger when no chip remains.
let removedChip: { key: string; index: number } | null = null

function removeChip(key: string, index: number): void {
    removedChip = { key, index }
    emit('remove', key)
}

watch(() => props.chips, async (chips) => {
    const removed = removedChip
    removedChip = null
    if (!removed || chips.some((chip) => chip.key === removed.key)) return
    const index = Math.min(removed.index, chips.length - 1)
    await nextTick()
    const target = index >= 0 ? chipsRef.value?.querySelectorAll<HTMLElement>('.filter-panel-chip')[index] : null
    ;(target ?? triggerRef.value)?.focus()
})

// Escape closes the panel. When the focus is in the panel, it moves to the trigger.
function onKeydown(event: KeyboardEvent): void {
    if (!isOpen.value || event.key !== 'Escape') return
    const focusInside = !!panelRef.value?.contains(document.activeElement)
    isOpen.value = false
    if (focusInside) triggerRef.value?.focus()
}

onMounted(() => {
    document.addEventListener('click', onPointer)
    document.addEventListener('keydown', onKeydown)
    window.addEventListener('resize', onResize)
    window.addEventListener('scroll', onResize, true)
})
onBeforeUnmount(() => {
    window.removeEventListener('resize', onResize)
    window.removeEventListener('scroll', onResize, true)
    document.removeEventListener('click', onPointer)
    document.removeEventListener('keydown', onKeydown)
})

defineExpose({ open: () => { if (!isOpen.value) void toggle() } })
</script>

<style scoped>
.filter-panel-menu {
    position: relative;
    display: inline-flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.35rem;
    min-width: 0;
}

.filter-panel-trigger {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    min-height: 1.85rem;
    padding: 0.2rem 0.5rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.78rem;
    white-space: nowrap;
    cursor: pointer;
}

.filter-panel-trigger--set {
    border-color: var(--color-accent);
}

.filter-panel-count {
    min-width: 1.1rem;
    padding: 0 0.3rem;
    border-radius: var(--radius-pill);
    background: var(--color-accent);
    color: var(--color-surface);
    font-size: 0.68rem;
    font-weight: 700;
    line-height: 1.1rem;
    text-align: center;
}

/* The fields of the panel stand one per line, with the label on the left and the field on the right. */
.filter-panel {
    position: fixed;
    z-index: 60;
    display: flex;
    flex-direction: column;
    gap: 0.45rem;
    width: max-content;
    min-width: 16rem;
    max-width: min(26rem, calc(100vw - 2rem));
    overflow-y: auto;
    padding: 0.6rem 0.7rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

/*
 * The fields of the panel come from the parent and from components such as the finding filters, so the rules reach
 * them with :deep. The extra class raises the specificity above the inline layout of those components.
 */
.filter-panel.card :deep(label) {
    display: flex;
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
    gap: 0.75rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.75rem;
    white-space: nowrap;
}

.filter-panel.card :deep(.risk-filters) {
    display: flex;
    flex-direction: column;
    align-items: stretch;
    gap: 0.45rem;
    margin: 0;
}

.filter-panel.card :deep(select) {
    width: 11rem;
    min-height: 1.85rem;
    font-size: 0.78rem;
}

.filter-panel-chips {
    display: contents;
    margin: 0;
    padding: 0;
    list-style: none;
}

.filter-panel-chips li {
    display: inline-flex;
}

.filter-panel-chip {
    display: inline-flex;
    align-items: center;
    gap: 0.2rem;
    max-width: 14rem;
    padding: 0.1rem 0.3rem 0.1rem 0.55rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    background: var(--surface-active);
    color: var(--color-text);
    font: inherit;
    font-size: 0.72rem;
    white-space: nowrap;
    cursor: pointer;
}

.filter-panel-chip:hover,
.filter-panel-chip:focus-visible {
    border-color: var(--color-accent);
}

.filter-panel-chip-label {
    overflow: hidden;
    text-overflow: ellipsis;
}
</style>
