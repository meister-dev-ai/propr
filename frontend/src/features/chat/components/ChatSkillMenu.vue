<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <div ref="root" class="chat-skills" @keydown.esc="onEscape" @focusout="onFocusOut">
    <button
      ref="trigger"
      type="button"
      class="btn-ghost"
      title="Select a skill for the message"
      aria-label="Select a skill for the message"
      :aria-expanded="open"
      data-testid="chat-skills-toggle"
      @click="toggle"
    >
      <i class="fi fi-rr-magic-wand" aria-hidden="true"></i>
    </button>
    <section v-if="open" class="card chat-skills-list" aria-label="Skills" data-testid="chat-skills">
      <p>The answer follows the selected skill. ProPR also loads a skill on its own when the message fits its description.</p>
      <ul>
        <li v-for="skill in skills" :key="skill.id">
          <button type="button" :aria-pressed="skill.id === selectedId" data-testid="chat-skill-option" :data-name="skill.name" @click="select(skill.id)">
            <span class="chat-skills-name">{{ definitionLabel(skill, skills) }}</span>
            <span class="chat-skills-description">{{ skill.description }}</span>
          </button>
        </li>
      </ul>
    </section>
  </div>
</template>

<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { definitionLabel } from '@/features/chat/chatDefinitions'
import type { ChatSkill } from '@/services/chatService'

defineProps<{ skills: ChatSkill[]; selectedId: string | null }>()
const emit = defineEmits<{ open: []; select: [id: string] }>()

const open = ref(false)
const root = ref<HTMLElement | null>(null)
const trigger = ref<HTMLButtonElement | null>(null)

function toggle(): void {
  open.value = !open.value
  if (open.value) emit('open')
}

function select(id: string): void {
  open.value = false
  emit('select', id)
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
.chat-skills {
  flex: none;
}

.chat-skills-list {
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

.chat-skills-list p {
  margin: 0;
  padding: 0.3rem 0.5rem 0.5rem;
  font-size: 0.75rem;
  color: var(--color-text-muted);
}

.chat-skills-list ul {
  margin: 0;
  padding: 0;
  list-style: none;
}

.chat-skills-list li button {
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

.chat-skills-list li button:hover,
.chat-skills-list li button[aria-pressed='true'] {
  background: var(--surface-hover);
}

.chat-skills-name {
  font-size: 0.85rem;
}

.chat-skills-description {
  font-size: 0.75rem;
  color: var(--color-text-muted);
}
</style>
