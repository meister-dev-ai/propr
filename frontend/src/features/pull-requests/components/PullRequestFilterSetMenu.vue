<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div ref="rootRef" class="filter-set-menu">
        <button
            ref="triggerRef"
            type="button"
            class="filter-set-trigger"
            :class="{ active: selected }"
            :aria-expanded="isOpen"
            :aria-controls="panelId"
            :title="selected ? `Filter set ${selected.name}` : 'Save the filters or apply a saved filter set'"
            data-testid="pull-requests-filter-sets"
            @click.stop="toggle"
        >
            <i class="fi fi-rr-bookmark"></i>
            <span class="filter-set-label">{{ selected ? selected.name : 'Filter sets' }}</span>
            <span v-if="selected && changed" class="filter-set-changed" data-testid="pull-requests-filter-set-changed">(changed)</span>
            <i class="fi fi-rr-angle-small-down"></i>
        </button>

        <div v-if="isOpen" :id="panelId" class="card filter-set-panel" data-testid="pull-requests-filter-set-menu">
            <p v-if="sets.length === 0" class="filter-set-empty">
                No filter sets yet. Save the current filters as a set to apply them again later.
            </p>
            <ul v-else class="filter-set-list" aria-label="Filter sets">
                <li v-for="set in sets" :key="set.id">
                    <button
                        type="button"
                        class="filter-set-item"
                        :class="{ selected: selected?.id === set.id }"
                        :aria-current="selected?.id === set.id ? 'true' : undefined"
                        data-testid="pull-requests-filter-set"
                        @click="apply(set)"
                    >
                        <i :class="selected?.id === set.id ? 'fi fi-rr-check' : 'fi fi-rr-filter'" aria-hidden="true"></i>
                        <span class="filter-set-name">{{ set.name }}</span>
                        <span v-if="!set.clientAvailable" class="filter-set-hint">Client unavailable</span>
                    </button>
                </li>
            </ul>

            <div class="filter-set-actions">
                <form v-if="naming" class="filter-set-form" @submit.prevent="submitName">
                    <input
                        ref="nameInput"
                        v-model="name"
                        type="text"
                        maxlength="100"
                        :aria-label="naming === 'create' ? 'Name of the new filter set' : 'New name of the filter set'"
                        placeholder="Name of the filter set"
                        data-testid="pull-requests-filter-set-name"
                    />
                    <button
                        type="submit"
                        class="btn-primary filter-set-submit"
                        :disabled="busy || name.trim().length === 0"
                        data-testid="pull-requests-filter-set-name-save"
                    >{{ naming === 'create' ? 'Save' : 'Rename' }}</button>
                    <button type="button" class="link-button" @click="naming = null">Cancel</button>
                </form>
                <div v-else-if="confirmingDelete && selected" class="filter-set-confirm">
                    <span>Delete the filter set {{ selected.name }}?</span>
                    <button
                        type="button"
                        class="btn-danger filter-set-submit"
                        :disabled="busy"
                        data-testid="pull-requests-filter-set-delete-confirm"
                        @click="confirmDelete"
                    >Delete</button>
                    <button type="button" class="link-button" @click="confirmingDelete = false">Cancel</button>
                </div>
                <template v-else>
                    <button
                        v-if="selected && changed"
                        type="button"
                        class="filter-set-action"
                        :disabled="busy"
                        data-testid="pull-requests-filter-set-overwrite"
                        @click="saveChanges"
                    ><i class="fi fi-rr-disk"></i> Save the changes to {{ selected.name }}</button>
                    <button
                        type="button"
                        class="filter-set-action"
                        data-testid="pull-requests-filter-set-save-new"
                        @click="startNaming('create')"
                    ><i class="fi fi-rr-plus"></i> Save the filters as a new set</button>
                    <template v-if="selected">
                        <button
                            type="button"
                            class="filter-set-action"
                            data-testid="pull-requests-filter-set-rename"
                            @click="startNaming('rename')"
                        ><i class="fi fi-rr-edit"></i> Rename {{ selected.name }}</button>
                        <button
                            type="button"
                            class="filter-set-action"
                            data-testid="pull-requests-filter-set-delete"
                            @click="confirmingDelete = true"
                        ><i class="fi fi-rr-trash"></i> Delete {{ selected.name }}</button>
                        <button
                            type="button"
                            class="filter-set-action"
                            data-testid="pull-requests-filter-set-deselect"
                            @click="deselect"
                        ><i class="fi fi-rr-cross-small"></i> Leave the filter set</button>
                    </template>
                </template>
            </div>
            <p v-if="error" class="filter-set-error" role="alert" data-testid="pull-requests-filter-set-error">{{ error }}</p>
        </div>
    </div>
</template>

<script lang="ts" setup>
import { nextTick, onBeforeUnmount, onMounted, ref, useId } from 'vue'
import type { PullRequestFilterSet } from '@/services/pullRequestHubService'

// The parent owns the sets and performs the changes. Each change answers whether it succeeded; the menu closes the
// form or the menu after a success and keeps it open with the error after a failure.
const props = defineProps<{
    sets: PullRequestFilterSet[]
    selected: PullRequestFilterSet | null
    changed: boolean
    busy: boolean
    error: string | null
    create: (name: string) => Promise<boolean>
    rename: (name: string) => Promise<boolean>
    overwrite: () => Promise<boolean>
    remove: () => Promise<boolean>
}>()

const emit = defineEmits<{
    open: []
    apply: [set: PullRequestFilterSet]
    deselect: []
}>()

const rootRef = ref<HTMLElement | null>(null)
const triggerRef = ref<HTMLButtonElement | null>(null)
const panelId = useId()
const nameInput = ref<HTMLInputElement | null>(null)
const isOpen = ref(false)
const naming = ref<'create' | 'rename' | null>(null)
const name = ref('')
const confirmingDelete = ref(false)

function close() {
    isOpen.value = false
    naming.value = null
    confirmingDelete.value = false
}

// An action inside the panel removes the focused control with the panel, so the focus returns to the button that opened
// it. A click outside the panel closes it without moving the focus away from where the user clicked.
function closeToTrigger() {
    close()
    triggerRef.value?.focus()
}

function toggle() {
    if (isOpen.value) {
        close()
        return
    }
    isOpen.value = true
    emit('open')
}

function apply(set: PullRequestFilterSet) {
    emit('apply', set)
    closeToTrigger()
}

function deselect() {
    emit('deselect')
    closeToTrigger()
}

async function startNaming(kind: 'create' | 'rename') {
    naming.value = kind
    name.value = kind === 'rename' ? (props.selected?.name ?? '') : ''
    await nextTick()
    nameInput.value?.focus()
}

async function submitName() {
    const trimmed = name.value.trim()
    if (trimmed.length === 0) return
    const done = naming.value === 'rename' ? await props.rename(trimmed) : await props.create(trimmed)
    if (done) closeToTrigger()
}

async function saveChanges() {
    if (await props.overwrite()) closeToTrigger()
}

async function confirmDelete() {
    if (await props.remove()) closeToTrigger()
}

// A click inside the menu can replace the clicked button, for example by the name form, before the click reaches the
// document. The path of the event is fixed when the click starts, so it still contains the menu in that case.
function handleDocumentClick(event: MouseEvent) {
    if (!isOpen.value || !rootRef.value) return
    if (!event.composedPath().includes(rootRef.value)) close()
}

// The menu is a button that shows a list of buttons, without the arrow key navigation of a menu. Escape closes it
// and returns the focus to the button, so the keyboard user continues where the menu was opened.
function handleKeydown(event: KeyboardEvent) {
    if (!isOpen.value || event.key !== 'Escape') return
    closeToTrigger()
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
.filter-set-menu {
    position: relative;
    display: inline-flex;
}

.filter-set-trigger {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    max-width: 18rem;
    min-height: 1.85rem;
    padding: 0.2rem 0.5rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text-muted);
    font-size: 0.78rem;
    cursor: pointer;
    white-space: nowrap;
}

.filter-set-trigger:hover,
.filter-set-trigger.active {
    color: var(--color-text);
}

.filter-set-trigger.active {
    background: var(--color-accent-soft);
    border-color: var(--color-accent);
}

.filter-set-label {
    overflow: hidden;
    text-overflow: ellipsis;
}

.filter-set-changed {
    color: var(--color-text-muted);
    font-style: italic;
}

.filter-set-panel {
    position: absolute;
    top: calc(100% + 0.35rem);
    left: 0;
    z-index: 50;
    width: 20rem;
    padding: 0.4rem;
    display: flex;
    flex-direction: column;
    gap: 0.35rem;
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.filter-set-empty {
    margin: 0.25rem 0.35rem;
    color: var(--color-text-muted);
    font-size: 0.8rem;
}

.filter-set-list {
    display: flex;
    flex-direction: column;
    gap: 0.1rem;
    margin: 0;
    padding: 0;
    list-style: none;
    max-height: 16rem;
    overflow-y: auto;
    padding-bottom: 0.35rem;
    border-bottom: 1px solid var(--color-border);
}

.filter-set-item,
.filter-set-action {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    width: 100%;
    padding: 0.4rem 0.55rem;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font-size: 0.82rem;
    text-align: left;
    cursor: pointer;
}

.filter-set-item:hover,
.filter-set-action:hover:not(:disabled) {
    background: rgba(255, 255, 255, 0.06);
}

.filter-set-item.selected {
    background: var(--color-accent-soft);
}

.filter-set-action:disabled {
    opacity: 0.6;
    cursor: not-allowed;
}

.filter-set-name {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.filter-set-hint {
    color: var(--color-warning);
    font-size: 0.72rem;
    white-space: nowrap;
}

.filter-set-actions {
    display: flex;
    flex-direction: column;
    gap: 0.1rem;
}

.filter-set-form,
.filter-set-confirm {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.4rem;
    padding: 0.25rem 0.35rem;
    font-size: 0.82rem;
}

.filter-set-form input {
    flex: 1;
    min-width: 8rem;
    min-height: 1.85rem;
    padding: 0.2rem 0.45rem;
    font-size: 0.82rem;
}

.filter-set-submit {
    padding: 0.25rem 0.7rem;
    font-size: 0.8rem;
}

.link-button {
    border: none;
    background: transparent;
    color: var(--color-accent);
    font-size: 0.78rem;
    cursor: pointer;
    padding: 0.2rem;
}

.filter-set-error {
    margin: 0 0.35rem 0.25rem;
    color: var(--color-danger);
    font-size: 0.8rem;
}
</style>
