<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/** The instructions, skills and agents of a tenant, which apply to the chat of all its clients. */
import { computed, ref, watch } from 'vue'
import { useSession } from '@/composables/useSession'
import AiDefinitionsPanel from '@/features/chat/definitions/AiDefinitionsPanel.vue'
import { tenantChoices } from '@/features/chat/definitions/aiDefinitionDraft'
import { listTenantChatConnections, type TenantAiConnection } from '@/services/chatSettingsService'

const props = defineProps<{
  tenantId: string
  /** Whether the tenant has AI connections of its own. The System tenant has none. */
  hasConnections: boolean
}>()

const { isProCursorConfigured } = useSession()
const connections = ref<TenantAiConnection[]>([])
const connectionsError = ref(false)
const connectionsLoading = ref(false)
const owner = computed(() => ({ kind: 'tenant' as const, id: props.tenantId }))
const choices = computed(() => ({
  ...tenantChoices(connections.value, isProCursorConfigured.value),
  modelsLoading: connectionsLoading.value,
}))
let newestRead = 0

watch(() => [props.tenantId, props.hasConnections], loadConnections, { immediate: true })

async function loadConnections(): Promise<void> {
  const read = ++newestRead
  connections.value = []
  connectionsError.value = false
  connectionsLoading.value = props.hasConnections
  if (!props.hasConnections) return
  try {
    const listed = await listTenantChatConnections(props.tenantId)
    if (read === newestRead) connections.value = listed
  } catch {
    if (read === newestRead) connectionsError.value = true
  }

  if (read === newestRead) connectionsLoading.value = false
}
</script>

<template>
  <div data-testid="tenant-chat-agents">
    <p v-if="connectionsError" class="error" role="alert" data-testid="tenant-chat-agents-connections-error">
      The AI connections of the tenant could not be loaded, so the editor offers no models.
      <button type="button" class="btn-secondary btn-sm" @click="loadConnections">Try again</button>
    </p>
    <AiDefinitionsPanel :owner="owner" :choices="choices" />
  </div>
</template>
