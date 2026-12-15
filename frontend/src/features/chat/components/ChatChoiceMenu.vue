<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<!-- A compact choice in the bottom row of the composer: a chip with the name of the selected entry that opens the list of
     the entries above the composer. The composer uses it for the model and the agent. -->
<template>
  <div ref="root" class="chat-choice" @keydown.esc="onEscape" @focusout="onFocusOut">
    <button
      ref="trigger"
      type="button"
      class="chat-choice-chip"
      :title="title"
      :aria-label="`${label}: ${selected?.label ?? 'none'}`"
      :aria-expanded="open"
      :aria-controls="listId"
      :disabled="disabled"
      :data-testid="testid"
      @click="toggle"
      @keydown.down.prevent="openAndFocus(0)"
      @keydown.up.prevent="openAndFocus(options.length - 1)"
    >
      <i v-if="icon" :class="['fi', icon]" aria-hidden="true"></i>
      <span class="chat-choice-name">{{ selected?.label ?? 'None' }}</span>
      <i class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
    </button>
    <section v-if="open" :id="listId" class="card chat-choice-list" :aria-label="label" :data-testid="`${testid}-list`">
      <p v-if="hint">{{ hint }}</p>
      <ul>
        <li v-for="(option, index) in options" :key="option.id">
          <button
            ref="items"
            type="button"
            :aria-pressed="option.id === selectedId"
            :data-testid="`${testid}-option`"
            :data-id="option.id"
            @click="select(option.id)"
            @keydown.down.prevent="focusItem(index + 1)"
            @keydown.up.prevent="focusItem(index - 1)"
          >
            <span class="chat-choice-option">{{ option.label }}</span>
            <span v-if="option.detail" class="chat-choice-detail">{{ option.detail }}</span>
          </button>
        </li>
      </ul>
    </section>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId } from 'vue'

/** An entry of the list. */
export interface ChatChoice {
  id: string
  label: string
  /** A second line below the label, or an empty text. */
  detail?: string
}

const props = defineProps<{
  options: ChatChoice[]
  selectedId: string | null
  /** The name of the choice for screen readers and the list, such as "Chat model". */
  label: string
  title?: string
  /** A text above the entries, or none. */
  hint?: string
  /** The class of an icon before the name, such as fi-rr-robot. */
  icon?: string
  disabled?: boolean
  testid: string
}>()
const emit = defineEmits<{ select: [id: string] }>()

// The chip discloses a list of toggle buttons, not an ARIA menu, so it states its expansion and the list that it controls
// and does not announce a menu popup.
const open = ref(false)
const listId = useId()
const root = ref<HTMLElement | null>(null)
const trigger = ref<HTMLButtonElement | null>(null)
const items = ref<HTMLButtonElement[]>([])
const selected = computed(() => props.options.find(option => option.id === props.selectedId) ?? null)

function toggle(): void {
  open.value = !open.value
}

async function openAndFocus(index: number): Promise<void> {
  open.value = true
  await nextTick()
  focusItem(index)
}

function focusItem(index: number): void {
  const count = items.value.length
  if (count === 0) return
  items.value[(index + count) % count]?.focus()
}

function select(id: string): void {
  open.value = false
  trigger.value?.focus()
  if (id !== props.selectedId) emit('select', id)
}

// Escape closes the list and leaves the panel open.
function onEscape(event: KeyboardEvent): void {
  if (!open.value) return
  event.stopPropagation()
  open.value = false
  trigger.value?.focus()
}

// With the focus outside the list, Escape would close the panel and leave the list open.
function onFocusOut(event: FocusEvent): void {
  if (event.relatedTarget instanceof Node && !root.value?.contains(event.relatedTarget)) open.value = false
}

function onDocumentClick(event: MouseEvent): void {
  if (open.value && event.target instanceof Node && event.target.isConnected && !root.value?.contains(event.target)) open.value = false
}

onMounted(() => document.addEventListener('click', onDocumentClick))
onBeforeUnmount(() => document.removeEventListener('click', onDocumentClick))
</script>

<style scoped>
.chat-choice {
  min-width: 0;
}

.chat-choice-chip {
  display: inline-flex;
  align-items: center;
  gap: 0.3rem;
  max-width: 100%;
  padding: 0.2rem 0.45rem;
  border: 1px solid transparent;
  border-radius: var(--radius-sm);
  background: none;
  color: var(--color-text-muted);
  font: inherit;
  font-size: 0.78rem;
  cursor: pointer;
}

.chat-choice-chip:hover:not(:disabled),
.chat-choice-chip[aria-expanded='true'] {
  border-color: var(--color-border);
  background: var(--surface-hover);
  color: var(--color-text);
}

.chat-choice-chip:disabled {
  cursor: default;
  opacity: 0.6;
}

.chat-choice-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.chat-choice-list {
  position: absolute;
  right: 0;
  bottom: calc(100% + 0.4rem);
  left: 0;
  z-index: 2;
  max-height: min(24rem, 50vh);
  padding: 0.4rem;
  overflow-y: auto;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  background: var(--color-surface);
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.chat-choice-list p {
  margin: 0;
  padding: 0.3rem 0.5rem 0.5rem;
  font-size: 0.75rem;
  color: var(--color-text-muted);
}

.chat-choice-list ul {
  margin: 0;
  padding: 0;
  list-style: none;
}

.chat-choice-list li button {
  display: flex;
  flex-direction: column;
  gap: 0.1rem;
  width: 100%;
  padding: 0.45rem 0.5rem;
  border: 0;
  border-radius: var(--radius-sm);
  background: none;
  color: inherit;
  font: inherit;
  text-align: left;
  cursor: pointer;
}

/* The selected entry has the accent colour and a stronger weight; the focused entry has an outline. A focused entry
   beside the selected one therefore stays distinguishable from it. */
.chat-choice-list li button:hover {
  background: var(--surface-hover);
}

.chat-choice-list li button:focus-visible {
  outline: 2px solid var(--color-accent);
  outline-offset: -2px;
}

.chat-choice-list li button[aria-pressed='true'] {
  background: var(--color-accent-soft);
}

.chat-choice-list li button[aria-pressed='true'] .chat-choice-option {
  color: var(--color-accent);
  font-weight: 600;
}

.chat-choice-option {
  font-size: 0.85rem;
}

.chat-choice-detail {
  font-size: 0.75rem;
  color: var(--color-text-muted);
}
</style>
