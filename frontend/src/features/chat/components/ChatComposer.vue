<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <form class="chat-composer" aria-label="Chat message" data-testid="chat-composer" @submit.prevent="submit">
    <p v-if="error" class="chat-composer-error" role="alert" data-testid="chat-send-error">{{ error }}</p>
    <p v-if="note" class="chat-composer-note" role="status" data-testid="chat-selection-note">{{ note }}</p>
    <p v-if="skill" class="chat-composer-skill" data-testid="chat-skill">
      <span class="chip chip-sm chip-accent">
        <i class="fi fi-rr-magic-wand" aria-hidden="true"></i>
        {{ definitionLabel(skill, skills) }}
        <button type="button" :aria-label="`Remove the skill ${definitionLabel(skill, skills)}`" title="Remove" data-testid="chat-skill-remove" @click="emit('update:skillId', null)">
          <i class="fi fi-rr-cross-small" aria-hidden="true"></i>
        </button>
      </span>
    </p>
    <textarea
      ref="input"
      v-model="text"
      class="chat-composer-text"
      rows="3"
      :placeholder="placeholder"
      :aria-invalid="tooLong"
      aria-label="Message"
      data-testid="chat-input"
      @keydown.ctrl.enter.prevent="submit"
      @keydown.meta.enter.prevent="submit"
    ></textarea>
    <p v-if="tooLong" class="chat-composer-error" data-testid="chat-too-long">
      The message holds {{ text.length.toLocaleString('en-US') }} characters. A message holds at most {{ maxCharacters.toLocaleString('en-US') }}.
    </p>
    <div class="chat-composer-actions" :class="{ 'chat-composer-actions--agents': agents.length > 0 }">
      <select
        v-if="agents.length > 0"
        class="chat-composer-select"
        aria-label="Agent"
        :value="agent?.id ?? ''"
        :title="agent?.description || 'The agent General has every tool and every skill.'"
        data-testid="chat-agent"
        @change="emit('update:agentId', ($event.target as HTMLSelectElement).value || null)"
      >
        <option value="">General</option>
        <option v-for="entry in agents" :key="entry.id" :value="entry.id">{{ definitionLabel(entry, agents) }}</option>
      </select>
      <select
        class="chat-composer-select"
        aria-label="Chat model"
        :value="modelId ?? undefined"
        :title="modelTitle"
        data-testid="chat-model"
        @change="emit('update:modelId', ($event.target as HTMLSelectElement).value)"
      >
        <option v-for="model in models" :key="model.id" :value="model.id">{{ modelLabel(model) }}</option>
      </select>
      <ChatSkillMenu
        v-if="skills.length > 0"
        :skills="skills"
        :selected-id="skill?.id ?? null"
        @open="emit('listSkills')"
        @select="selectSkill"
      />
      <button v-if="active" type="button" class="btn-secondary" :disabled="stopping" data-testid="chat-stop" @click="emit('stop')">
        {{ stopping ? 'Stopping…' : 'Stop' }}
      </button>
      <button v-else type="submit" class="btn-primary" :disabled="!sendable" title="Send (Ctrl+Enter)" data-testid="chat-send">
        {{ sending ? 'Sending…' : 'Send' }}
      </button>
    </div>
  </form>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue'
import ChatSkillMenu from '@/features/chat/components/ChatSkillMenu.vue'
import { definitionLabel } from '@/features/chat/chatDefinitions'
import type { ChatAgent, ChatModel, ChatSkill } from '@/services/chatService'

const props = defineProps<{
  models: ChatModel[]
  modelId: string | null
  agents: ChatAgent[]
  /** The selected agent, or null for the agent "General". */
  agent: ChatAgent | null
  skills: ChatSkill[]
  /** The skill of the next message, or null. */
  skill: ChatSkill | null
  maxCharacters: number
  /** Whether the panel has read the conversation that receives the message. */
  ready: boolean
  /** Whether the conversation has a queued or running turn, which accepts no further message. */
  active: boolean
  sending: boolean
  stopping: boolean
  error: string
  /** What changed in the selection of the user without an action of the user, or an empty text. */
  note?: string
  placeholder: string
  /** Sends the text. The owner of the text empties it when ProPR accepted the message. */
  send: (text: string) => void
}>()

const text = defineModel<string>('text', { required: true })

const emit = defineEmits<{
  'update:modelId': [value: string]
  'update:agentId': [value: string | null]
  'update:skillId': [value: string | null]
  /** The user opened the list of the skills. */
  listSkills: []
  stop: []
}>()

const input = ref<HTMLTextAreaElement | null>(null)
const tooLong = computed(() => text.value.length > props.maxCharacters)
const sendable = computed(() => text.value.trim().length > 0 && !tooLong.value && props.ready && !props.active && !props.sending)
const modelTitle = computed(() => {
  const model = props.models.find(candidate => candidate.id === props.modelId)
  return model ? `${model.name} of the connection ${model.connectionName}` : undefined
})

// Two connections can offer a model with the same name, so the connection then follows the name.
function modelLabel(model: ChatModel): string {
  const shared = props.models.some(other => other.id !== model.id && other.name === model.name)
  return shared ? `${model.name} (${model.connectionName})` : model.name
}

function selectSkill(id: string): void {
  emit('update:skillId', id)
  input.value?.focus()
}

function submit(): void {
  if (sendable.value) props.send(text.value)
}

defineExpose({ focus: () => input.value?.focus() })
</script>

<style scoped>
.chat-composer {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  padding: 0.75rem 1rem 0.5rem;
  border-top: 1px solid var(--color-border);
}

.chat-composer-text {
  width: 100%;
  min-height: 4rem;
  max-height: 40vh;
  resize: vertical;
  font: inherit;
  font-size: 0.88rem;
}

.chat-composer-skill,
.chat-composer-note {
  margin: 0;
}

.chat-composer-note {
  font-size: 0.8rem;
  color: var(--color-warning);
}

.chat-composer-skill .chip {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
  max-width: 100%;
}

.chat-composer-skill button {
  display: inline-flex;
  padding: 0;
  border: 0;
  background: none;
  color: inherit;
  cursor: pointer;
}

.chat-composer-actions {
  position: relative;
  display: flex;
  align-items: center;
  gap: 0.5rem;
}

.chat-composer-actions > :last-child {
  flex: none;
  margin-left: auto;
}

/* With agents, the two lists have their own line, so that the names stay readable in the narrow panel. */
.chat-composer-actions--agents {
  flex-wrap: wrap;
}

.chat-composer-actions--agents .chat-composer-select {
  flex: 1 1 calc(50% - 0.25rem);
}

.chat-composer-select {
  flex: 0 1 auto;
  min-width: 0;
  font-size: 0.8rem;
}

.chat-composer-error {
  margin: 0;
  font-size: 0.8rem;
  color: var(--color-danger);
}
</style>
