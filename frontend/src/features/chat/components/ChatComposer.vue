<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<!-- The composer is one rounded box: the selected skill, the message, which grows with its text up to a limit and then
     scrolls, and a bottom row with the skill menu, the agent and the model, the context meter, and Send, or Stop while an
     answer runs. Enter sends and Shift+Enter adds a line (composerKeys). -->
<template>
  <form class="chat-composer" aria-label="Chat message" data-testid="chat-composer" @submit.prevent="submit">
    <p v-if="error" class="chat-composer-error" role="alert" data-testid="chat-send-error">{{ error }}</p>
    <p v-if="note" class="chat-composer-note" role="status" data-testid="chat-selection-note">{{ note }}</p>
    <div class="chat-composer-box" :class="{ 'chat-composer-box--invalid': tooLong }">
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
        rows="1"
        :placeholder="placeholder"
        :aria-invalid="tooLong"
        aria-label="Message"
        data-testid="chat-input"
        @keydown="onKeydown"
      ></textarea>
      <div class="chat-composer-row">
        <ChatSkillMenu
          v-if="skills.length > 0"
          :skills="skills"
          :selected-id="skill?.id ?? null"
          @open="emit('listSkills')"
          @select="selectSkill"
        />
        <ChatChoiceMenu
          v-if="agents.length > 0"
          :options="agentChoices"
          :selected-id="agent?.id ?? GENERAL"
          label="Agent"
          :title="agent?.description || 'The agent General has every tool and every skill.'"
          icon="fi-rr-robot"
          testid="chat-agent"
          @select="emit('update:agentId', $event === GENERAL ? null : $event)"
        />
        <ChatChoiceMenu
          :options="modelChoices"
          :selected-id="modelId"
          label="Chat model"
          :title="modelTitle"
          :disabled="models.length === 0"
          testid="chat-model"
          @select="emit('update:modelId', $event)"
        />
        <span class="chat-composer-spacer"></span>
        <!-- A click or a tap on the meter shows its numbers in a panel above the row, also without a pointer that hovers. -->
        <span v-if="meter" ref="meterRoot" class="chat-meter-anchor" @keydown.esc="onMeterEscape" @focusout="onMeterFocusOut">
          <button
            type="button"
            class="chat-meter"
            :class="`chat-meter--${meter.level}`"
            :title="meter.details"
            :aria-expanded="meterOpen"
            :aria-controls="meterDetailsId"
            data-testid="chat-context-meter"
            @click="meterOpen = !meterOpen"
          >
            <svg v-if="meter.share !== null" class="chat-meter-ring" viewBox="0 0 20 20" aria-hidden="true">
              <circle class="chat-meter-track" cx="10" cy="10" r="8" />
              <circle class="chat-meter-fill" cx="10" cy="10" r="8" :stroke-dasharray="`${meter.share * RING} ${RING}`" />
            </svg>
            <span aria-hidden="true">{{ meter.label }}</span>
            <span class="visually-hidden">{{ meter.details }}</span>
          </button>
          <div v-if="meterOpen" :id="meterDetailsId" class="card chat-meter-details" data-testid="chat-context-meter-details">
            <p v-for="line in meter.details.split('\n')" :key="line">{{ line }}</p>
          </div>
        </span>
        <button
          v-if="active"
          type="button"
          class="chat-composer-action chat-composer-stop"
          :disabled="stopping"
          :title="stopping ? 'Stopping the answer' : 'Stop the answer'"
          :aria-label="stopping ? 'Stopping' : 'Stop'"
          data-testid="chat-stop"
          @click="emit('stop')"
        >
          <i class="fi fi-rr-stop" aria-hidden="true"></i>
        </button>
        <button
          v-else
          type="submit"
          class="chat-composer-action chat-composer-send"
          :disabled="!sendable"
          :title="sending ? 'Sending' : 'Send (Enter)'"
          :aria-label="sending ? 'Sending' : 'Send'"
          data-testid="chat-send"
        >
          <i class="fi fi-rr-arrow-up" aria-hidden="true"></i>
        </button>
      </div>
    </div>
    <p v-if="tooLong" class="chat-composer-error" data-testid="chat-too-long">
      The message holds {{ text.length.toLocaleString('en-US') }} characters. A message holds at most {{ maxCharacters.toLocaleString('en-US') }}.
    </p>
  </form>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import ChatChoiceMenu, { type ChatChoice } from '@/features/chat/components/ChatChoiceMenu.vue'
import ChatSkillMenu from '@/features/chat/components/ChatSkillMenu.vue'
import { definitionLabel } from '@/features/chat/chatDefinitions'
import { contextMeterOf, type ChatTurnUsage } from '@/features/chat/chatContextMeter'
import { composerKeyRole } from '@/features/chat/composerKeys'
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
  /** The tokens and the cost of the last answer, or null before the first answer. */
  usage?: ChatTurnUsage | null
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

/** The entry of the agent "General" in the list of the agents. */
const GENERAL = ''
/** The circumference of the ring of the meter, whose radius is 8. */
const RING = 2 * Math.PI * 8

const input = ref<HTMLTextAreaElement | null>(null)
const tooLong = computed(() => text.value.length > props.maxCharacters)
const sendable = computed(() => text.value.trim().length > 0 && !tooLong.value && props.ready && !props.active && !props.sending)
const selectedModel = computed(() => props.models.find(candidate => candidate.id === props.modelId) ?? null)
const modelTitle = computed(() => (selectedModel.value ? `${selectedModel.value.name} of the connection ${selectedModel.value.connectionName}` : undefined))
const modelChoices = computed<ChatChoice[]>(() => props.models.map(model => ({ id: model.id, label: modelLabel(model), detail: model.connectionName })))
const agentChoices = computed<ChatChoice[]>(() => [
  { id: GENERAL, label: 'General', detail: 'Every tool and every skill.' },
  ...props.agents.map(entry => ({ id: entry.id, label: definitionLabel(entry, props.agents), detail: entry.description })),
])
const meter = computed(() => contextMeterOf(props.usage ?? null, selectedModel.value))
const meterOpen = ref(false)
const meterRoot = ref<HTMLElement | null>(null)
const meterDetailsId = useId()

// Escape closes the numbers of the meter and leaves the panel open.
function onMeterEscape(event: KeyboardEvent): void {
  if (!meterOpen.value) return
  event.stopPropagation()
  meterOpen.value = false
}

function onMeterFocusOut(event: FocusEvent): void {
  if (event.relatedTarget instanceof Node && !meterRoot.value?.contains(event.relatedTarget)) meterOpen.value = false
}

function onDocumentClick(event: MouseEvent): void {
  if (meterOpen.value && event.target instanceof Node && !meterRoot.value?.contains(event.target)) meterOpen.value = false
}

onMounted(() => document.addEventListener('click', onDocumentClick))
onBeforeUnmount(() => document.removeEventListener('click', onDocumentClick))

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

// Enter never adds a line, also while nothing can be sent, such as during a running answer. The Enter of an input method
// commits the composed text.
function onKeydown(event: KeyboardEvent): void {
  if (composerKeyRole(event) !== 'send') return
  event.preventDefault()
  submit()
}

// The message grows with its text up to the maximum height of the style, and then scrolls.
function fit(): void {
  const element = input.value
  if (!element) return
  element.style.height = 'auto'
  element.style.height = `${element.scrollHeight}px`
}

watch(text, () => void nextTick(fit))
onMounted(fit)

defineExpose({ focus: () => input.value?.focus() })
</script>

<style scoped>
.chat-composer {
  display: flex;
  flex-direction: column;
  gap: 0.4rem;
  padding: 0.6rem 0.75rem 0.25rem;
}

.chat-composer-box {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  padding: 0.5rem 0.5rem 0.4rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-lg);
  background: var(--surface-subtle);
  transition: border-color 0.15s ease-in-out;
}

.chat-composer-box:focus-within {
  border-color: var(--color-border-hover);
}

.chat-composer-box--invalid,
.chat-composer-box--invalid:focus-within {
  border-color: var(--color-danger);
}

.chat-composer-text {
  width: 100%;
  min-height: 1.5rem;
  max-height: 12rem;
  padding: 0.15rem 0.3rem;
  overflow-y: auto;
  border: 0;
  outline: none;
  background: transparent;
  color: var(--color-text);
  font: inherit;
  font-size: 0.88rem;
  line-height: 1.45;
  resize: none;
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

/* The lists of the skills, the agents and the models open above this row. */
.chat-composer-row {
  position: relative;
  display: flex;
  align-items: center;
  gap: 0.15rem;
  min-width: 0;
}

.chat-composer-spacer {
  flex: 1 1 0;
}

.chat-meter-anchor {
  display: inline-flex;
  flex: none;
}

.chat-meter {
  display: inline-flex;
  flex: none;
  align-items: center;
  gap: 0.25rem;
  padding: 0.15rem 0.35rem;
  border: 0;
  border-radius: var(--radius-sm);
  background: none;
  font: inherit;
  font-size: 0.72rem;
  font-variant-numeric: tabular-nums;
  color: var(--color-text-muted);
  cursor: pointer;
}

.chat-meter:hover,
.chat-meter[aria-expanded='true'] {
  background: var(--surface-hover);
}

/* The numbers of the meter open above the row, at its right edge. */
.chat-meter-details {
  position: absolute;
  right: 0;
  bottom: calc(100% + 0.4rem);
  z-index: 2;
  max-width: min(24rem, 100%);
  padding: 0.5rem 0.65rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  background: var(--color-surface);
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
  font-size: 0.75rem;
  color: var(--color-text-muted);
}

.chat-meter-details p {
  margin: 0;
}

.chat-meter-details p + p {
  margin-top: 0.3rem;
}

.chat-meter:focus-visible {
  outline: 1px solid var(--color-border-hover);
}

.chat-meter-ring {
  width: 0.9rem;
  height: 0.9rem;
  transform: rotate(-90deg);
}

.chat-meter-ring circle {
  fill: none;
  stroke-width: 3;
}

.chat-meter-track {
  stroke: var(--color-border);
}

.chat-meter-fill {
  stroke: var(--color-text-muted);
  stroke-linecap: round;
}

.chat-meter--high .chat-meter-fill {
  stroke: var(--color-warning);
}

.chat-meter--full {
  color: var(--color-danger);
}

.chat-meter--full .chat-meter-fill {
  stroke: var(--color-danger);
}

.chat-composer-action {
  display: inline-flex;
  flex: none;
  align-items: center;
  justify-content: center;
  width: 1.9rem;
  height: 1.9rem;
  margin-left: 0.2rem;
  padding: 0;
  border: 0;
  border-radius: var(--radius-pill);
  font-size: 0.85rem;
  cursor: pointer;
  transition: background 0.15s ease-in-out;
}

.chat-composer-action:disabled {
  opacity: 0.4;
  cursor: not-allowed;
}

.chat-composer-send {
  background: var(--color-primary);
  color: var(--color-primary-text);
}

.chat-composer-send:hover:not(:disabled) {
  background: var(--color-primary-hover);
}

.chat-composer-stop {
  border: 1px solid var(--color-border);
  background: var(--color-surface);
  color: var(--color-text);
}

.chat-composer-stop:hover:not(:disabled) {
  background: var(--color-border);
}

.chat-composer-error {
  margin: 0;
  font-size: 0.8rem;
  color: var(--color-danger);
}

.visually-hidden {
  position: absolute;
  width: 1px;
  height: 1px;
  margin: -1px;
  padding: 0;
  overflow: hidden;
  clip: rect(0 0 0 0);
  white-space: nowrap;
  border: 0;
}
</style>
