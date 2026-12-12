<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <div ref="root" class="chat-menu" @keydown.esc="onEscape">
    <button
      ref="trigger"
      type="button"
      class="btn-ghost"
      title="Conversations"
      aria-label="Conversations"
      :aria-expanded="open"
      data-testid="chat-menu-toggle"
      @click="toggle"
    >
      <i class="fi fi-rr-time-past" aria-hidden="true"></i>
    </button>

    <section v-if="open" class="card chat-menu-list" aria-label="Conversations" data-testid="chat-menu">
      <p v-if="error" class="chat-menu-error" role="alert" data-testid="chat-menu-error">{{ error }}</p>
      <p v-if="loading && conversations.length === 0" class="chat-menu-text">Loading the conversations…</p>
      <p v-else-if="!error && conversations.length === 0" class="chat-menu-text" data-testid="chat-menu-empty">You have no conversation in this client.</p>
      <ul v-else>
        <li v-for="entry in conversations" :key="entry.id" class="chat-menu-entry" :class="{ 'chat-menu-entry--current': entry.id === currentId }" data-testid="chat-menu-entry">
          <form v-if="renaming === entry.id" class="chat-menu-rename" @submit.prevent="saveTitle(entry)">
            <input
              ref="titleInput"
              v-model="title"
              maxlength="200"
              aria-label="Title of the conversation"
              data-testid="chat-rename-input"
              @keydown.esc.stop.prevent="renaming = null"
            />
            <button type="submit" class="btn-secondary" :disabled="!title.trim()" data-testid="chat-rename-save">Save</button>
          </form>
          <template v-else>
            <button type="button" class="chat-menu-open" data-testid="chat-menu-open" @click="select(entry)">
              <span class="chat-menu-title">{{ titleOf(entry) }}</span>
              <span class="chat-menu-details">
                <span v-if="entry.runningTurn" class="chat-menu-running" data-testid="chat-menu-running"><ProgressOrb /> Answer in progress · </span>
                <span v-if="entry.pullRequest">Pull request #{{ entry.pullRequest.number }} · </span>
                <span :title="new Date(entry.lastMessageAt).toLocaleString('en-US')">{{ relativeTime(entry.lastMessageAt) }}</span>
              </span>
            </button>
            <RouterLink
              v-if="entry.pullRequest"
              class="btn-ghost"
              :to="linkOf(entry)!"
              title="Open the pull request"
              aria-label="Open the pull request"
              data-testid="chat-menu-pull-request"
              @click="open = false"
            >
              <i class="fi fi-rr-code-pull-request" aria-hidden="true"></i>
            </RouterLink>
            <button type="button" class="btn-ghost" title="Rename" aria-label="Rename" data-testid="chat-menu-rename" @click="startRename(entry)">
              <i class="fi fi-rr-pencil" aria-hidden="true"></i>
            </button>
            <button type="button" class="btn-ghost" title="Delete" aria-label="Delete" data-testid="chat-menu-delete" @click="deleting = entry.id">
              <i class="fi fi-rr-trash" aria-hidden="true"></i>
            </button>
          </template>
        </li>
      </ul>
      <button v-if="more" type="button" class="btn-secondary chat-menu-more" :disabled="loading" data-testid="chat-menu-more" @click="emit('more')">
        {{ loading ? 'Loading…' : 'Show older conversations' }}
      </button>
    </section>

    <ConfirmDialog
      :open="deleting !== null"
      message="Delete this conversation? ProPR deletes it at once."
      confirm-label="Delete"
      @confirm="confirmDelete"
      @cancel="deleting = null"
    />
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { RouterLink, type RouteLocationRaw } from 'vue-router'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import ProgressOrb from '@/components/ProgressOrb.vue'
import { relativeTime } from '@/features/pull-requests/pullRequestFormat'
import { pullRequestViewRoute } from '@/features/pull-requests/pullRequestViewRoute'
import type { ChatConversation } from '@/services/chatService'

const props = defineProps<{
  clientId: string | null
  conversations: ChatConversation[]
  currentId: string | null
  loading: boolean
  error: string
  more: boolean
}>()

const emit = defineEmits<{
  list: []
  more: []
  refresh: []
  select: [id: string]
  rename: [id: string, title: string]
  remove: [id: string]
}>()

const REFRESH_INTERVAL_MS = 10_000

const open = ref(false)
const renaming = ref<string | null>(null)
const title = ref('')
const deleting = ref<string | null>(null)
const root = ref<HTMLElement | null>(null)
const trigger = ref<HTMLButtonElement | null>(null)
const titleInput = ref<HTMLInputElement[]>([])

const titleOf = (entry: ChatConversation): string => entry.title ?? 'New conversation'

function linkOf(entry: ChatConversation): RouteLocationRaw | null {
  const pullRequest = entry.pullRequest
  return pullRequest
    ? pullRequestViewRoute(
        { provider: pullRequest.provider, host: pullRequest.hostBaseUrl, repository: pullRequest.repositoryId, number: pullRequest.number },
        { clientId: props.clientId, from: 'pull-requests' },
      )
    : null
}

// The marks of the running answers end with the answers, so the open list is read again while it holds one.
const refreshing = computed(() => open.value && props.conversations.some(entry => entry.runningTurn !== null))
watch(refreshing, (active, _, onCleanup) => {
  if (!active) return
  const timer = setInterval(() => emit('refresh'), REFRESH_INTERVAL_MS)
  onCleanup(() => clearInterval(timer))
})

function toggle(): void {
  open.value = !open.value
  renaming.value = null
  if (open.value) emit('list')
}

function close(): void {
  open.value = false
  renaming.value = null
}

function select(entry: ChatConversation): void {
  close()
  trigger.value?.focus()
  emit('select', entry.id)
}

async function startRename(entry: ChatConversation): Promise<void> {
  title.value = entry.title ?? ''
  renaming.value = entry.id
  await nextTick()
  titleInput.value[0]?.select()
}

function saveTitle(entry: ChatConversation): void {
  emit('rename', entry.id, title.value.trim())
  renaming.value = null
}

function confirmDelete(): void {
  if (deleting.value) emit('remove', deleting.value)
  deleting.value = null
}

// Escape closes the menu and leaves the panel open.
function onEscape(event: KeyboardEvent): void {
  if (!open.value) return
  event.stopPropagation()
  if (deleting.value !== null) return
  close()
  trigger.value?.focus()
}

function onDocumentClick(event: MouseEvent): void {
  if (open.value && deleting.value === null && event.target instanceof Node && event.target.isConnected && !root.value?.contains(event.target)) close()
}

onMounted(() => document.addEventListener('click', onDocumentClick))
onBeforeUnmount(() => document.removeEventListener('click', onDocumentClick))
</script>

<style scoped>
.chat-menu-list {
  position: absolute;
  top: 100%;
  right: 0.5rem;
  left: 0.5rem;
  z-index: 2;
  max-height: min(28rem, 60vh);
  padding: 0.4rem;
  overflow-y: auto;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  background: var(--color-surface);
  box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.chat-menu-list ul {
  margin: 0;
  padding: 0;
  list-style: none;
}

.chat-menu-entry {
  display: flex;
  align-items: center;
  border-radius: var(--radius-sm);
}

.chat-menu-entry:hover,
.chat-menu-entry--current {
  background: var(--surface-hover);
}

.chat-menu-open {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 0.1rem;
  min-width: 0;
  padding: 0.45rem 0.5rem;
  border: 0;
  background: none;
  color: inherit;
  font: inherit;
  text-align: left;
  cursor: pointer;
}

.chat-menu-title {
  overflow: hidden;
  font-size: 0.85rem;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.chat-menu-details {
  font-size: 0.73rem;
  color: var(--color-text-muted);
}

.chat-menu-running {
  color: var(--color-accent);
}

.chat-menu-rename {
  display: flex;
  flex: 1;
  gap: 0.4rem;
  padding: 0.3rem;
}

.chat-menu-rename input {
  flex: 1;
  min-width: 0;
}

.chat-menu-text,
.chat-menu-error {
  margin: 0;
  padding: 0.5rem;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.chat-menu-error {
  color: var(--color-danger);
}

.chat-menu-more {
  width: 100%;
  margin-top: 0.4rem;
}
</style>
