<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <div class="chat-models-section" data-testid="chat-models-section">
    <div class="chat-models-header">
      <h5>Chat models</h5>
      <p class="muted">
        Select the models that the users of this client can chat with, and the model that a new conversation starts with.
        A chat model needs the operation kind chat and support for tool calls. The models of a tenant connection can be
        selected while the tenant allows chat on that connection.
      </p>
    </div>

    <ChatUnlicensedNotice v-if="store.unlicensedMessage.value" :message="store.unlicensedMessage.value" />

    <p v-if="settings && store.loadError.value" class="chat-models-refresh-error" role="alert" data-testid="chat-models-refresh-error">
      <span>{{ store.loadError.value }} The section shows the chat models of an earlier read, which can be out of date.</span>
      <button type="button" class="btn-secondary btn-sm" data-testid="chat-models-reread" @click="store.refresh()">Read again</button>
    </p>

    <p v-if="!settings && store.status.value !== 'error'" class="muted">Loading the chat models…</p>

    <p v-else-if="!settings" class="chat-models-load-error" data-testid="chat-models-load-error">
      <span class="error">{{ store.loadError.value }}</span>
      <button type="button" class="btn-secondary btn-sm" data-testid="chat-models-retry" @click="store.load()">Try again</button>
    </p>

    <p v-else-if="!settings.chatAllowed" class="muted" data-testid="chat-models-disabled">
      The tenant of this client does not allow chat. A tenant administrator allows it in the Compliance section of the
      tenant settings. ProPR keeps the chat models of the client until then.
    </p>

    <p v-else-if="models.length === 0" class="muted" data-testid="chat-models-empty">
      No AI connection of this client or its tenant has a model with the operation kind chat. Add such a model to a
      connection under Connections.
    </p>

    <template v-else>
      <table class="chat-models-table" data-testid="chat-models-table">
        <thead>
          <tr>
            <th class="chat-models-check">Chat</th>
            <th>Model</th>
            <th>Connection</th>
            <th class="chat-models-default">Default</th>
            <th>Reasoning level</th>
          </tr>
        </thead>
        <tbody>
          <tr
            v-for="model in models"
            :key="model.configuredModelId ?? ''"
            data-testid="chat-model-row"
            :data-model-name="model.name"
            :data-connection-name="model.connectionName"
          >
            <td class="chat-models-check">
              <input
                type="checkbox"
                :checked="isSelected(model)"
                :disabled="lockedFor(model)"
                :title="store.unlicensedMessage.value ?? undefined"
                :aria-label="`Chat with ${model.name}`"
                data-testid="chat-model-select"
                @change="toggle(model, ($event.target as HTMLInputElement).checked)"
              />
            </td>
            <td>
              <span class="chat-model-name">{{ model.name }}</span>
              <span v-if="model.remoteModelId && model.remoteModelId !== model.name" class="chat-model-remote">{{ model.remoteModelId }}</span>
              <span v-if="model.reason" class="chat-model-reason" data-testid="chat-model-reason">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                {{ model.reason }}
              </span>
              <span v-if="model.reason && isSelected(model)" class="chat-model-reason" data-testid="chat-model-blocked">
                ProPR saves neither the chat models nor the chat scope while this model is selected. Clear its checkbox and
                save the chat models.
              </span>
            </td>
            <td>
              <span>{{ model.connectionName }}</span>
              <span v-if="model.tenantConnection" class="chip chip-sm chip-muted chat-model-tenant">Tenant</span>
            </td>
            <td class="chat-models-default">
              <input
                type="radio"
                :name="`chat-default-model-${clientId}`"
                :checked="isDefault(model)"
                :disabled="!isSelected(model) || locked"
                :title="store.unlicensedMessage.value ?? undefined"
                :aria-label="`${model.name} is the default chat model`"
                data-testid="chat-model-default"
                @change="setDefault(model)"
              />
            </td>
            <td>
              <ReasoningLevelSelect
                :model-value="levelOf(model)"
                :levels="model.reasoningLevels ?? null"
                :inherited-level="model.defaultReasoningLevel ?? null"
                inherited-from="the model"
                :inherited-label="model.defaultReasoningLevel ? `Model default (${model.defaultReasoningLevel})` : undefined"
                class="form-input-sm chat-model-level"
                :disabled="!isSelected(model) || locked"
                :title="store.unlicensedMessage.value ?? undefined"
                :aria-label="`Reasoning level of ${model.name}`"
                test-id="chat-model-level"
                @update:model-value="setLevel(model, $event)"
              />
            </td>
          </tr>
        </tbody>
      </table>

      <p class="muted chat-models-hint">
        A chat starts with the default model, and the user can choose another selected model. Without a reasoning level,
        ProPR sends the default level of the model.
      </p>
      <p v-if="scopeNote" class="chat-models-scope-note" role="note" data-testid="chat-models-scope-note">
        <i class="fi fi-rr-info" aria-hidden="true"></i>
        {{ scopeNote }}
      </p>

      <div class="chat-models-actions">
        <button
          type="button"
          class="btn-primary btn-sm"
          data-testid="chat-models-save"
          :disabled="locked || store.reading.value || !store.modelsChanged.value"
          :title="store.unlicensedMessage.value ?? undefined"
          @click="store.save('models')"
        >
          {{ store.saving.value === 'models' ? 'Saving…' : 'Save chat models' }}
        </button>
        <button
          v-if="store.modelsChanged.value && !store.unlicensedMessage.value"
          type="button"
          class="btn-secondary btn-sm"
          data-testid="chat-models-discard"
          :disabled="locked"
          @click="store.discard('models')"
        >
          Discard changes
        </button>
        <span v-if="store.saved.models" class="muted" role="status" data-testid="chat-models-saved">{{ store.saved.models }}</span>
      </div>
      <p v-if="store.errors.models" class="error" role="alert" data-testid="chat-models-error">{{ store.errors.models }}</p>
    </template>
  </div>
</template>

<script setup lang="ts">
import { computed, inject, watch } from 'vue'
import ChatUnlicensedNotice from '@/features/chat/components/ChatUnlicensedNotice.vue'
import { hasRemovals } from '@/features/chat/clientChatSettingsDraft'
import { ClientChatSettingsKey, createClientChatSettings } from '@/features/chat/useClientChatSettings'
import type { ChatModelCandidate } from '@/services/chatSettingsService'
import ReasoningLevelSelect from './ReasoningLevelSelect.vue'

const props = withDefaults(defineProps<{
  clientId: string
  // Whether the section is on screen. The settings are read each time it becomes visible.
  active?: boolean
}>(), { active: true })

// The client page shares one store between this section and the Chat tab, because ProPR replaces the chat models and
// the chat scope together. Mounted on its own, the section keeps a store of its own.
const store = inject(ClientChatSettingsKey, null) ?? createClientChatSettings(() => props.clientId)
const settings = computed(() => store.settings.value)
const models = computed(() => settings.value?.models ?? [])
const locked = computed(() => !!store.saving.value || !!store.unlicensedMessage.value)

// A save of the models sends the stored scope without the entries that ProPR no longer accepts. The section says so
// before the save, and the Chat tab names the entries.
const scopeNote = computed(() => hasRemovals(store.removals.value)
  ? 'A save of the chat models also removes entries from the stored chat scope that ProPR no longer accepts. The Chat tab of the client names them.'
  : '')

watch(() => props.active, (active) => {
  if (active) void store.refresh()
}, { immediate: true })

function entryOf(model: ChatModelCandidate) {
  return store.modelDraft.value.find((entry) => entry.configuredModelId === model.configuredModelId)
}

function isSelected(model: ChatModelCandidate): boolean {
  return !!entryOf(model)
}

function isDefault(model: ChatModelCandidate): boolean {
  return entryOf(model)?.isDefault === true
}

function levelOf(model: ChatModelCandidate): string | null {
  return entryOf(model)?.reasoningLevel ?? null
}

// A model that cannot be selected can still be cleared when it is stored, because ProPR refuses every save while it is.
function lockedFor(model: ChatModelCandidate): boolean {
  return locked.value || (!model.selectable && !isSelected(model))
}

function toggle(model: ChatModelCandidate, checked: boolean): void {
  if (!model.configuredModelId) return
  store.saved.models = ''
  const draft = store.modelDraft.value.filter((entry) => entry.configuredModelId !== model.configuredModelId)
  if (checked) {
    draft.push({ configuredModelId: model.configuredModelId, isDefault: draft.length === 0, reasoningLevel: null })
  } else if (draft.length > 0 && !draft.some((entry) => entry.isDefault)) {
    // The cleared model was the default, so the first remaining model takes its place: ProPR needs exactly one default.
    draft[0] = { ...draft[0]!, isDefault: true }
  }

  store.modelDraft.value = draft
}

function setDefault(model: ChatModelCandidate): void {
  store.saved.models = ''
  store.modelDraft.value = store.modelDraft.value.map((entry) => ({
    ...entry,
    isDefault: entry.configuredModelId === model.configuredModelId,
  }))
}

function setLevel(model: ChatModelCandidate, level: string | null): void {
  store.saved.models = ''
  store.modelDraft.value = store.modelDraft.value.map((entry) =>
    entry.configuredModelId === model.configuredModelId ? { ...entry, reasoningLevel: level } : entry)
}
</script>

<style scoped>
.chat-models-header p {
  margin: 0.25rem 0 0;
  max-width: 56rem;
}

/* The notice follows the description of the section. */
.chat-unlicensed-notice {
  margin-top: 0.75rem;
}

/* Row and header styling comes from the global table rules. */
.chat-models-table {
  margin-top: 0.75rem;
}

.chat-models-check,
.chat-models-default {
  width: 1%;
  text-align: center;
  white-space: nowrap;
}

.chat-model-name {
  display: block;
  font-weight: 500;
}

.chat-model-remote {
  display: block;
  font-size: 0.8rem;
  color: var(--color-text-muted);
}

.chat-model-reason {
  display: flex;
  align-items: baseline;
  gap: 0.35rem;
  margin-top: 0.25rem;
  font-size: 0.8rem;
  color: var(--color-warning);
}

/* The select shows the whole label of the default level of a model. The select component passes the class to its
   inner select, which carries no scope attribute of this component. */
.chat-models-table :deep(.chat-model-level) {
  min-width: 14rem;
}

.chat-model-tenant {
  margin-left: 0.4rem;
}

.chat-models-hint {
  margin: 0.5rem 0 0;
  font-size: 0.85rem;
}

.chat-models-scope-note {
  display: flex;
  align-items: baseline;
  gap: 0.4rem;
  margin: 0.5rem 0 0;
  font-size: 0.85rem;
  color: var(--color-warning);
}

.chat-models-refresh-error {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem 0.75rem;
  margin: 0.75rem 0 0;
  font-size: 0.85rem;
  color: var(--color-danger);
}

.chat-models-actions {
  display: flex;
  align-items: center;
  gap: 0.75rem;
  margin-top: 0.75rem;
}

.chat-models-load-error {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.chat-models-load-error .error {
  margin: 0;
}
</style>
