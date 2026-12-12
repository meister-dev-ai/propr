<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <Teleport to="body">
    <dialog ref="dialog" class="chat-setup" :aria-labelledby="`${id}-title`" tabindex="-1" data-testid="chat-setup-dialog" @keydown.stop="onKeydown" @cancel="onCancel">
      <header>
        <h2 :id="`${id}-title`">What applies to this chat</h2>
        <button type="button" class="btn-ghost" aria-label="Close" data-testid="chat-setup-close" @click="emit('close')">
          <i class="fi fi-rr-cross-small" aria-hidden="true"></i>
        </button>
      </header>
      <p class="chat-setup-note">The label shows whether a text comes from the tenant, the client or ProPR. A change applies to the next message.</p>

      <section v-for="part in parts" :key="part.title" :data-testid="`chat-setup-${part.id}`">
        <h3>{{ part.title }}</h3>
        <p v-if="part.entries.length === 0" class="chat-setup-empty">{{ part.empty }}</p>
        <ul>
          <li v-for="entry in part.entries" :key="entry.id" data-testid="chat-setup-entry" :data-name="entry.name">
            <div class="chat-setup-entry">
              <div>
                <span class="chat-setup-name">{{ entry.name }}</span>
                <span class="chip chip-sm chip-muted">{{ ownerOf(entry) }}</span>
                <span v-if="entry.id === skill?.id" class="chip chip-sm chip-accent" data-testid="chat-setup-selected">For the next message</span>
                <span v-if="entry.note" class="chat-setup-detail">{{ entry.note }}</span>
              </div>
              <button type="button" class="btn-secondary btn-xs" :aria-expanded="entry.id in texts" :aria-label="`${entry.id in texts ? 'Hide' : 'Read'} ${definitionLabel(entry, part.entries)}`" data-testid="chat-setup-read" @click="toggle(entry.id)">
                {{ entry.id in texts ? 'Hide' : 'Read' }}
              </button>
            </div>
            <template v-if="entry.id in texts">
              <p v-if="errors[entry.id]" class="error" role="alert">{{ errors[entry.id] }}</p>
              <p v-else-if="texts[entry.id] === null" class="chat-setup-empty" role="status">Loading the text…</p>
              <template v-else>
                <pre data-testid="chat-setup-text">{{ texts[entry.id]!.text || 'This agent has no text.' }}</pre>
                <template v-for="file in texts[entry.id]!.files" :key="file.path">
                  <p class="chat-setup-detail">{{ file.path }}</p>
                  <pre data-testid="chat-setup-file">{{ file.text }}</pre>
                </template>
              </template>
            </template>
          </li>
        </ul>
      </section>
    </dialog>
  </Teleport>
</template>

<script setup lang="ts">
import { computed, ref, useId } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'
import { definitionLabel, ownerOf } from '@/features/chat/chatDefinitions'
import { getChatDefinitionText, type ChatAgent, type ChatDefinitions, type ChatDefinitionText, type ChatSkill } from '@/services/chatService'

// The instructions, the selected agent and the skills that apply to the chat, with their texts. Every user who can chat in
// the client can read them, because they shape the answers.
const props = defineProps<{
  clientId: string
  definitions: ChatDefinitions
  /** The selected agent, or null for the agent "General". */
  agent: ChatAgent | null
  /** The selected skill of the next message, or null. */
  skill: ChatSkill | null
}>()
const emit = defineEmits<{ close: [] }>()

const id = useId()
const { dialog, onKeydown, onCancel } = useModalDialog(() => true, () => emit('close'))
// The open entries. The value is null while ProPR answers.
const texts = ref<Record<string, ChatDefinitionText | null>>({})
const errors = ref<Record<string, string>>({})
// The number of the read that an open entry waits for. An entry that was closed and opened again ignores its first read.
const reads: Record<string, number> = {}
let lastRead = 0

const parts = computed(() => [
  {
    id: 'agent',
    title: 'Agent',
    empty: 'The agent General answers. It has every tool and every skill.',
    entries: props.agent ? [{ ...props.agent, note: props.agent.description }] : [],
  },
  {
    id: 'instructions',
    title: 'Instructions',
    empty: 'No instruction applies.',
    entries: props.definitions.instructions.map(entry => ({
      ...entry,
      note: entry.repositories.length > 0 ? `Applies to ${entry.repositories.join(', ')}` : 'Applies to every answer',
    })),
  },
  {
    id: 'skills',
    title: 'Skills',
    empty: 'No skill is available.',
    entries: props.definitions.skills
      .filter(entry => props.agent?.skillIds?.includes(entry.id) ?? true)
      .map(entry => ({ ...entry, note: entry.description })),
  },
])

async function toggle(definitionId: string): Promise<void> {
  if (definitionId in texts.value) {
    delete texts.value[definitionId]
    delete reads[definitionId]
    return
  }

  delete errors.value[definitionId]
  texts.value[definitionId] = null
  const read = ++lastRead
  reads[definitionId] = read
  try {
    const text = await getChatDefinitionText(props.clientId, definitionId)
    if (reads[definitionId] === read) texts.value[definitionId] = text
  } catch (error) {
    if (reads[definitionId] === read) errors.value[definitionId] = error instanceof Error ? error.message : 'The text could not be loaded.'
  }
}
</script>

<style scoped>
.chat-setup {
  width: min(44rem, calc(100vw - 2rem));
  max-height: calc(100dvh - 2rem);
  margin: auto;
  padding: 1.25rem 1.5rem;
  overflow-y: auto;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-xl);
  background: var(--color-surface);
  color: var(--color-text);
}

.chat-setup::backdrop {
  background: rgba(0, 0, 0, 0.6);
}

.chat-setup header,
.chat-setup-entry {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 1rem;
}

.chat-setup h2 {
  margin: 0;
  font-size: 1.1rem;
}

.chat-setup h3 {
  margin: 1.1rem 0 0.4rem;
  font-size: 0.95rem;
}

.chat-setup-note,
.chat-setup-empty,
.chat-setup-detail {
  margin: 0.25rem 0 0;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.chat-setup ul {
  display: grid;
  gap: 0.6rem;
  margin: 0;
  padding: 0;
  list-style: none;
}

.chat-setup-entry > div {
  min-width: 0;
  overflow-wrap: anywhere;
}

.chat-setup-name {
  margin-right: 0.5rem;
  font-size: 0.9rem;
  font-weight: 600;
}

.chat-setup-detail {
  display: block;
}

.chat-setup pre {
  max-height: 20rem;
  margin: 0.4rem 0 0;
  padding: 0.6rem 0.75rem;
  overflow: auto;
  border-radius: var(--radius-md);
  background: var(--color-surface-raised);
  font-family: var(--font-mono, monospace);
  font-size: 0.8rem;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
</style>
