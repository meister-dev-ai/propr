<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <aside
    class="chat-panel"
    :style="{ top: `${top}px`, width: `min(${panel.width.value}px, 100vw)` }"
    aria-label="Chat"
    data-testid="chat-panel"
    @keydown.esc="onEscape"
  >
    <div
      class="chat-panel-resize"
      role="separator"
      aria-orientation="vertical"
      aria-label="Width of the chat"
      :aria-valuenow="panel.width.value"
      :aria-valuemin="MIN_PANEL_WIDTH"
      :aria-valuemax="MAX_PANEL_WIDTH"
      tabindex="0"
      data-testid="chat-resize"
      @pointerdown="startResize"
      @keydown.left.prevent="panel.setWidth(panel.width.value + RESIZE_STEP)"
      @keydown.right.prevent="panel.setWidth(panel.width.value - RESIZE_STEP)"
    ></div>

    <header class="chat-panel-header">
      <h2>Chat</h2>
      <span v-if="panel.context.value" class="chat-panel-client" :title="panel.clientName.value" data-testid="chat-client-name">{{ panel.clientName.value }}</span>
      <select
        v-else
        class="chat-panel-client"
        aria-label="Client"
        :value="panel.clientId.value ?? undefined"
        data-testid="chat-client"
        @change="panel.clientId.value = ($event.target as HTMLSelectElement).value"
      >
        <option v-for="client in panel.clients.value" :key="client.id" :value="client.id">{{ client.name }}</option>
      </select>
      <ChatConversationMenu
        v-if="available"
        :client-id="panel.clientId.value"
        :conversations="panel.conversations.value"
        :current-id="chat.conversation.value?.id ?? null"
        :loading="panel.conversationsLoading.value"
        :error="panel.conversationsError.value"
        :more="panel.moreConversations.value"
        @list="panel.listConversations()"
        @more="panel.listConversations(true)"
        @refresh="panel.refreshConversations()"
        @select="panel.openConversation"
        @rename="panel.rename"
        @remove="panel.remove"
      />
      <button
        v-if="available"
        type="button"
        class="btn-ghost"
        title="Instructions, skills and agents"
        aria-label="Instructions, skills and agents"
        data-testid="chat-setup"
        @click="showSetup"
      >
        <i class="fi fi-rr-list-check" aria-hidden="true"></i>
      </button>
      <button v-if="available" type="button" class="btn-ghost" title="New chat" aria-label="New chat" data-testid="chat-new" @click="startNew">
        <i class="fi fi-rr-edit" aria-hidden="true"></i>
      </button>
      <button type="button" class="btn-ghost" title="Close" aria-label="Close the chat" data-testid="chat-close" @click="emit('close')">
        <i class="fi fi-rr-cross-small" aria-hidden="true"></i>
      </button>
    </header>

    <div v-if="available" class="chat-panel-context">
      <span data-testid="chat-context">{{ panel.contextLine.value }}</span>
      <div v-if="panel.context.value" class="chat-panel-subject" role="group" aria-label="Subject of the chat">
        <button
          v-for="choice in SUBJECTS"
          :key="choice.id"
          type="button"
          :aria-pressed="panel.subject.value === choice.id"
          :data-testid="`chat-subject-${choice.id}`"
          @click="panel.subject.value = choice.id"
        >{{ choice.label }}</button>
      </div>
    </div>

    <p v-if="panel.loading.value && !available" class="chat-panel-text" role="status">Loading the chat…</p>
    <div v-else-if="panel.loadError.value" class="chat-panel-text" role="alert" data-testid="chat-load-error">
      <p>{{ panel.loadError.value }}</p>
      <button type="button" class="btn-secondary" @click="panel.load()">Retry</button>
    </div>
    <p v-else-if="!available" class="chat-panel-text" data-testid="chat-unavailable">{{ unavailableMessage }}</p>

    <template v-else>
      <div v-if="chat.loadError.value" class="chat-panel-text" role="alert" data-testid="chat-conversation-error">
        <p>{{ chat.loadError.value }}</p>
        <button type="button" class="btn-secondary" @click="chat.retry()">Retry</button>
      </div>
      <p v-else-if="chat.loading.value || panel.loading.value" class="chat-panel-text" role="status">Loading the conversation…</p>
      <p v-else-if="chat.turns.value.length === 0" class="chat-panel-text" data-testid="chat-empty">
        The chat reads the pull requests and repositories of the client and changes nothing. Other users do not see your conversations.
      </p>
      <ChatMessageList
        v-else
        :turns="chat.turns.value"
        :client-id="chat.clientId.value ?? ''"
        :conversation-id="chat.conversation.value?.id ?? ''"
        :end-notes="chat.endNotes.value"
        :notices="chat.live.value?.notices ?? []"
        :waiting="chat.waiting.value"
        @comment-changed="chat.setCommentState"
        @comments-stale="chat.refreshComments()"
      />
      <p v-if="chat.active.value && chat.reconnecting.value" class="chat-panel-interrupted" role="status" data-testid="chat-reconnecting">Reconnecting…</p>
      <p v-if="chat.interrupted.value" class="chat-panel-interrupted" role="alert" data-testid="chat-interrupted">
        <span>ProPR refused the events of the running answer. The answer continues on the server.</span>
        <button type="button" class="btn-secondary" @click="chat.retry()">Show the answer</button>
      </p>

      <ChatComposer
        ref="composer"
        v-model:model-id="panel.modelId.value"
        v-model:text="chat.draft.value"
        :models="panel.availability.value!.models"
        :agents="panel.agents.value"
        :agent="panel.agent.value"
        :skills="panel.skills.value"
        :skill="panel.skill.value"
        :max-characters="panel.availability.value!.maxMessageCharacters"
        :ready="panel.ready.value"
        :active="chat.active.value || chat.interrupted.value"
        :sending="chat.sending.value"
        :stopping="chat.stopping.value"
        :error="chat.sendError.value"
        :note="panel.selectionNote.value"
        :placeholder="placeholder"
        :send="panel.send"
        @stop="chat.stop()"
        @update:agent-id="panel.chooseAgent($event)"
        @update:skill-id="panel.chooseSkill($event)"
        @list-skills="panel.refreshAvailability()"
      />
      <p class="chat-panel-footer">
        <span v-if="usage" data-testid="chat-usage">{{ usage }}</span>
        <span data-testid="chat-retention">{{ retention }}</span>
      </p>
    </template>

    <ChatSetupDialog
      v-if="setupOpen && panel.clientId.value && panel.availability.value"
      :client-id="panel.clientId.value"
      :definitions="panel.availability.value.definitions"
      :agent="panel.agent.value"
      :skill="panel.skill.value"
      @close="setupOpen = false"
    />
  </aside>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import ChatComposer from '@/features/chat/components/ChatComposer.vue'
import ChatConversationMenu from '@/features/chat/components/ChatConversationMenu.vue'
import ChatMessageList from '@/features/chat/components/ChatMessageList.vue'
import ChatSetupDialog from '@/features/chat/components/ChatSetupDialog.vue'
import { reviewDraftChanges } from '@/features/chat/chatPullRequestContext'
import type { ChatPreparedCommentState } from '@/services/chatService'
import { MAX_PANEL_WIDTH, MIN_PANEL_WIDTH, type ChatPanelState, type ChatSubject } from '@/features/chat/useChatPanel'

const props = defineProps<{
  panel: ChatPanelState
  /** The content that the panel stands beside. The panel starts at its top, below the header. */
  content: HTMLElement | null
  /** Whether the panel lies over the content, where Escape closes it. */
  overlay: boolean
}>()

const emit = defineEmits<{ close: [] }>()

const RESIZE_STEP = 16
const SUBJECTS: { id: ChatSubject; label: string }[] = [
  { id: 'pullRequest', label: 'This pull request' },
  { id: 'general', label: 'General' },
]

const chat = props.panel.chat
const setupOpen = ref(false)
const composer = ref<InstanceType<typeof ChatComposer> | null>(null)
const available = computed(() => props.panel.availability.value?.available === true)
const unavailableMessage = computed(() => {
  if (props.panel.clients.value.length === 0) return 'You have no client. An administrator adds you to a client.'
  return props.panel.availability.value?.message ?? 'The chat is not available in this client.'
})
const placeholder = computed(() => (chat.conversation.value?.pullRequest || (!chat.conversation.value && props.panel.draftContext.value)
  ? 'Ask about this pull request'
  : 'Ask about the pull requests and repositories of the client'))
const retention = computed(() => {
  const days = props.panel.availability.value?.retentionDays ?? 0
  return `ProPR deletes this conversation ${days === 1 ? '1 day' : `${days} days`} after its last message.`
})
const usage = computed(() => {
  const used = chat.lastUsage.value
  if (!used) return ''
  const cost = used.costUsd === null ? '' : `, $${used.costUsd.toFixed(used.costUsd < 0.01 ? 4 : 2)}`
  return `Last answer: ${used.inputTokens.toLocaleString('en-US')} input tokens, ${used.outputTokens.toLocaleString('en-US')} output tokens${cost}.`
})

const holdsComment = (states: ChatPreparedCommentState[]) =>
  chat.turns.value.some(turn => turn.steps.some(step => step.comment && states.includes(step.comment.state)))

// The user can also post or delete a draft of the chat in the PR view. The closed panel does not see these changes.
watch(reviewDraftChanges, () => {
  if (holdsComment(['inReview'])) void chat.refreshComments()
})
onMounted(() => {
  if (holdsComment(['open', 'inReview'])) void chat.refreshComments()
})

function showSetup(): void {
  setupOpen.value = true
  void props.panel.refreshAvailability()
}

function startNew(): void {
  props.panel.newChat()
  void nextTick(() => composer.value?.focus())
}

// On the pull request list the page scrolls, so the header leaves the window and the panel moves up with the content.
const top = ref(0)
let observer: ResizeObserver | null = null
function measure(): void {
  top.value = Math.max(0, props.content?.getBoundingClientRect().top ?? 0)
}

onMounted(() => {
  measure()
  window.addEventListener('scroll', measure, { passive: true })
  window.addEventListener('resize', measure)
  if (typeof ResizeObserver !== 'undefined') {
    observer = new ResizeObserver(measure)
    observer.observe(document.body)
    const header = document.querySelector('.app-header')
    if (header) observer.observe(header)
  }
})
onBeforeUnmount(() => {
  window.removeEventListener('scroll', measure)
  window.removeEventListener('resize', measure)
  observer?.disconnect()
  endResize()
})
watch(() => props.content, measure)

function onEscape(event: KeyboardEvent): void {
  if (!props.overlay) return
  event.stopPropagation()
  emit('close')
}

function resize(event: PointerEvent): void {
  props.panel.setWidth(window.innerWidth - event.clientX)
}
function endResize(): void {
  window.removeEventListener('pointermove', resize)
  window.removeEventListener('pointerup', endResize)
  window.removeEventListener('pointercancel', endResize)
}
function startResize(event: PointerEvent): void {
  event.preventDefault()
  window.addEventListener('pointermove', resize)
  window.addEventListener('pointerup', endResize)
  // The browser can end a touch gesture without a pointerup.
  window.addEventListener('pointercancel', endResize)
}
</script>

<style scoped>
.chat-panel {
  position: fixed;
  right: 0;
  bottom: 0;
  z-index: 60;
  display: flex;
  flex-direction: column;
  border-left: 1px solid var(--color-border);
  background: var(--color-surface);
}

.chat-panel-resize {
  position: absolute;
  top: 0;
  bottom: 0;
  left: -3px;
  width: 6px;
  cursor: col-resize;
  touch-action: none;
}

.chat-panel-resize:hover,
.chat-panel-resize:focus-visible {
  background: var(--color-accent-soft);
  outline: none;
}

.chat-panel-header {
  position: relative;
  display: flex;
  align-items: center;
  gap: 0.35rem;
  padding: 0.5rem 0.5rem 0.5rem 1rem;
  border-bottom: 1px solid var(--color-border);
}

.chat-panel-header h2 {
  margin: 0;
  font-size: 0.95rem;
}

.chat-panel-client {
  flex: 1;
  min-width: 0;
  margin: 0 0.35rem;
  overflow: hidden;
  font-size: 0.8rem;
  color: var(--color-text-muted);
  text-overflow: ellipsis;
  white-space: nowrap;
}

select.chat-panel-client {
  color: var(--color-text);
}

.chat-panel-context {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 0.35rem 0.75rem;
  padding: 0.45rem 1rem;
  border-bottom: 1px solid var(--color-border);
  font-size: 0.78rem;
  color: var(--color-text-muted);
}

.chat-panel-subject {
  display: inline-flex;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-sm);
  overflow: hidden;
}

.chat-panel-subject button {
  padding: 0.2rem 0.55rem;
  border: 0;
  background: none;
  color: var(--color-text-muted);
  font: inherit;
  cursor: pointer;
}

.chat-panel-subject button[aria-pressed='true'] {
  background: var(--surface-active);
  color: var(--color-accent);
}

.chat-panel-text {
  flex: 1;
  margin: 0;
  padding: 1rem;
  font-size: 0.85rem;
  color: var(--color-text-muted);
}

.chat-panel-interrupted {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.75rem;
  margin: 0;
  padding: 0.5rem 1rem;
  font-size: 0.8rem;
  color: var(--color-text-muted);
}

.chat-panel-footer {
  display: flex;
  flex-direction: column;
  gap: 0.1rem;
  margin: 0;
  padding: 0 1rem 0.6rem;
  font-size: 0.7rem;
  color: var(--color-text-muted);
}
</style>
