<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * The Chat agents tab of the client page: the instructions, skills and agents that the chat of the client uses. The chat
 * settings of the client supply the repositories and the chat models that the editor offers.
 */
import { computed, inject, watch } from 'vue'
import AiDefinitionsPanel from '@/features/chat/definitions/AiDefinitionsPanel.vue'
import { clientChoices } from '@/features/chat/definitions/aiDefinitionDraft'
import { ClientChatSettingsKey, createClientChatSettings } from '@/features/chat/useClientChatSettings'

const props = defineProps<{ clientId: string; active: boolean }>()

const settings = inject(ClientChatSettingsKey, () => createClientChatSettings(() => props.clientId), true)
const owner = computed(() => ({ kind: 'client' as const, id: props.clientId }))
const choices = computed(() => ({
  ...clientChoices(settings.settings.value),
  modelsLoading: !settings.settings.value && settings.status.value !== 'error',
}))

watch(() => [props.active, props.clientId], () => {
  if (props.active) void settings.refresh()
}, { immediate: true })
</script>

<template>
  <div data-testid="client-chat-agents">
    <p v-if="settings.settings.value && !settings.settings.value.chatAllowed" class="muted" data-testid="client-chat-agents-disabled">
      The tenant of this client does not allow chat. The definitions take effect when a tenant administrator allows it.
    </p>
    <p v-else-if="settings.status.value === 'error'" class="error" role="alert" data-testid="client-chat-agents-settings-error">
      The repositories and chat models of the client could not be loaded, so the editor does not offer them.
      <button type="button" class="btn-secondary btn-sm" @click="settings.load()">Try again</button>
    </p>
    <p v-else-if="settings.loadError.value" class="error" role="alert" data-testid="client-chat-agents-settings-outdated">
      The repositories and chat models of the client could not be read again. The editor offers the ones of the last read.
      <button type="button" class="btn-secondary btn-sm" @click="settings.load()">Try again</button>
    </p>
    <AiDefinitionsPanel :owner="owner" :choices="choices" :active="active" />
  </div>
</template>
