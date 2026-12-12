<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * Whether the clients of a tenant may use each tenant AI connection for chat. The tenant pays for the calls of its
 * connections, so chat is forbidden on a tenant connection until a tenant administrator allows it. The switch applies
 * at once, as the other actions on a connection do; it changes neither the verification nor the configuration of the
 * connection.
 */

import { computed, onMounted, reactive, ref, watch } from 'vue'

import ChatUnlicensedNotice from '@/features/chat/components/ChatUnlicensedNotice.vue'
import { useChatLicense } from '@/features/chat/chatLicense'
import { verificationChipClass, verificationLabel } from '@/features/clients/components/aiConnectionsFormatters'
import {
  chatUseTick,
  chatUseWriteOf,
  startChatUseWrite,
  type ChatUseWrite,
  type ChatUseWriteResult,
} from '@/features/tenants/tenantChatUseWrites'
import {
  ChatSettingsError,
  listTenantChatConnections,
  setConnectionChatUse,
  type TenantAiConnection,
} from '@/services/chatSettingsService'

const props = defineProps<{ tenantId: string }>()

const connections = ref<TenantAiConnection[]>([])
const loading = ref(false)
const loaded = ref(false)
// The connections whose write runs, and the connections whose permission ProPR confirmed neither by the write nor by a
// read after it.
const busyIds = reactive(new Set<string>())
const unknownIds = reactive(new Set<string>())
const errorMessage = ref('')
const savedMessage = ref('')
const { unlicensedMessage, refuse } = useChatLicense()
const unknownNames = computed(() => connections.value
  .filter((connection) => unknownIds.has(connection.id ?? ''))
  .map((connection) => connection.displayName)
  .join(', '))

let newestRead = 0

onMounted(load)
watch(() => props.tenantId, () => {
  savedMessage.value = ''
  void load()
})

function lockedFor(connection: TenantAiConnection): boolean {
  return busyIds.has(connection.id ?? '') || !!unlicensedMessage.value
}

async function load(): Promise<void> {
  const read = ++newestRead
  const tenantId = props.tenantId
  const startedAt = chatUseTick()
  loading.value = true
  loaded.value = false
  errorMessage.value = ''
  try {
    const listed = await listTenantChatConnections(tenantId)
    if (read !== newestRead) return
    connections.value = listed
    unknownIds.clear()
    loaded.value = true
    // A write that this or an earlier section started can still run, or it finished after this read started. Its
    // result then replaces the permission of the read.
    for (const connection of listed) {
      const write = connection.id ? chatUseWriteOf(tenantId, connection.id) : undefined
      if (!write || !connection.id) continue
      if (!write.result) void follow(tenantId, connection.id, write)
      else if (write.finishedAt > startedAt) apply(connection.id, write.result)
    }
  } catch (error) {
    if (read !== newestRead) return
    errorMessage.value = error instanceof Error ? error.message : 'The AI connections of the tenant could not be loaded.'
  } finally {
    if (read === newestRead) loading.value = false
  }
}

function chatModelNames(connection: TenantAiConnection): string {
  const names = (connection.configuredModels ?? [])
    .filter((model) => model.supportsChat)
    .map((model) => model.displayName || model.remoteModelId || '')
    .filter((name) => name.length > 0)
  return names.length > 0 ? names.join(', ') : 'No chat model'
}

/** Applies the result of a write to the connection that this section shows. */
function apply(connectionId: string, result: ChatUseWriteResult): void {
  const connection = connections.value.find((candidate) => candidate.id === connectionId)
  if (!connection) return
  if (result.allowed === null) unknownIds.add(connectionId)
  else {
    unknownIds.delete(connectionId)
    connection.chatUseAllowed = result.allowed
  }

  if (result.error) {
    if (result.error instanceof ChatSettingsError && result.error.unlicensedMessage) refuse(result.error.unlicensedMessage)
    else {
      const message = result.error instanceof Error ? result.error.message : 'The chat permission of the connection could not be saved.'
      errorMessage.value = result.allowed === null ? message : `${message} The checkbox shows the permission that ProPR stores.`
    }
  } else {
    savedMessage.value = result.allowed
      ? `Clients may now use ${connection.displayName} for chat.`
      : `Clients may no longer use ${connection.displayName} for chat.`
  }
}

async function follow(tenantId: string, connectionId: string, write: ChatUseWrite, input?: HTMLInputElement): Promise<void> {
  busyIds.add(connectionId)
  const result = await write.done
  busyIds.delete(connectionId)
  if (tenantId !== props.tenantId) return
  apply(connectionId, result)
  // The checkbox shows the stored permission again. Vue does not set it when the stored value did not change.
  const connection = connections.value.find((candidate) => candidate.id === connectionId)
  if (input && connection) {
    input.checked = connection.chatUseAllowed === true
    input.indeterminate = unknownIds.has(connectionId)
  }
}

// The answer to a write can get lost after ProPR stored the change, so after a failed write the section reads the
// connection again and shows the permission that ProPR stores.
async function storedPermission(tenantId: string, connectionId: string): Promise<boolean | null> {
  try {
    const listed = await listTenantChatConnections(tenantId)
    const connection = listed.find((candidate) => candidate.id === connectionId)
    return connection ? connection.chatUseAllowed === true : null
  } catch {
    return null
  }
}

function toggle(connection: TenantAiConnection, allowed: boolean, input: HTMLInputElement): void {
  const connectionId = connection.id
  if (!connectionId || lockedFor(connection)) return
  const tenantId = props.tenantId
  errorMessage.value = ''
  savedMessage.value = ''
  const write = startChatUseWrite(tenantId, connectionId, async () => {
    try {
      const answer = await setConnectionChatUse(tenantId, connectionId, allowed)
      return { allowed: answer.allowed === true, error: null }
    } catch (error) {
      return { allowed: await storedPermission(tenantId, connectionId), error }
    }
  })
  void follow(tenantId, connectionId, write, input)
}
</script>

<template>
  <section class="section-card tenant-chat-connections" data-testid="tenant-chat-connections">
    <div class="section-card-header">
      <div>
        <h2>Chat on tenant connections</h2>
        <p class="section-subtitle">
          A client of this tenant can select a model of a tenant connection as a chat model only while chat is allowed on
          that connection. When you forbid chat on a connection, the clients keep their selection, but the chat does not
          use the models of the connection until you allow it again.
        </p>
      </div>
    </div>

    <div class="section-card-body">
      <ChatUnlicensedNotice v-if="unlicensedMessage" :message="unlicensedMessage" />
      <p v-if="errorMessage" class="error" data-testid="tenant-chat-connections-error">{{ errorMessage }}</p>
      <p v-if="loading" class="muted-hint">Loading the tenant connections…</p>

      <p v-else-if="!loaded" class="muted-hint">
        ProPR could not read the AI connections of the tenant. Try again to show their chat permission.
        <button type="button" class="btn-secondary btn-sm" data-testid="tenant-chat-connections-retry" @click="load">Try again</button>
      </p>

      <p v-else-if="connections.length === 0" class="muted-hint" data-testid="tenant-chat-connections-empty">
        This tenant has no AI connections. The clients can chat with the models of their own connections.
      </p>

      <template v-else>
        <table class="tenant-chat-connections-table" data-testid="tenant-chat-connections-table">
          <thead>
            <tr>
              <th>Connection</th>
              <th>Chat models</th>
              <th>Verification</th>
              <th>Chat</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="connection in connections" :key="connection.id ?? ''" data-testid="tenant-chat-connection-row">
              <td>
                <span class="tenant-chat-connection-name">{{ connection.displayName }}</span>
                <span class="tenant-chat-connection-url">{{ connection.baseUrl }}</span>
              </td>
              <td class="tenant-chat-connection-models">{{ chatModelNames(connection) }}</td>
              <td><span :class="verificationChipClass(connection.verification?.status)">{{ verificationLabel(connection.verification?.status) }}</span></td>
              <td>
                <label class="tenant-chat-connection-toggle">
                  <input
                    type="checkbox"
                    :checked="connection.chatUseAllowed === true"
                    :indeterminate="unknownIds.has(connection.id ?? '')"
                    :disabled="lockedFor(connection)"
                    :title="unlicensedMessage ?? undefined"
                    data-testid="tenant-chat-connection-toggle"
                    @change="toggle(connection, ($event.target as HTMLInputElement).checked, $event.target as HTMLInputElement)"
                  />
                  <span>Clients may use this connection for chat</span>
                </label>
              </td>
            </tr>
          </tbody>
        </table>
        <p v-if="savedMessage" class="muted tenant-chat-connections-saved" role="status" data-testid="tenant-chat-connections-saved">
          {{ savedMessage }}
        </p>
        <p v-if="unknownNames" class="tenant-chat-connections-unknown" role="alert" data-testid="tenant-chat-connections-unknown">
          ProPR confirmed neither the change nor the stored permission of {{ unknownNames }}. Read the connections again to
          see whether clients may use {{ unknownIds.size === 1 ? 'it' : 'them' }} for chat.
          <button type="button" class="btn-secondary btn-sm" data-testid="tenant-chat-connections-reread" @click="load">Read again</button>
        </p>
      </template>
    </div>
  </section>
</template>

<style scoped>
/* Row and header styling comes from the global table rules. */
.tenant-chat-connections-table {
  margin-top: 0.25rem;
}

.tenant-chat-connection-name {
  display: block;
  font-weight: 500;
}

.tenant-chat-connection-url {
  display: block;
  max-width: 22rem;
  overflow: hidden;
  font-size: 0.8rem;
  color: var(--color-text-muted);
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tenant-chat-connection-models {
  font-size: 0.85rem;
}

.tenant-chat-connection-toggle {
  display: inline-flex;
  align-items: center;
  gap: 0.5rem;
  margin: 0;
  font-size: 0.85rem;
  font-weight: 400;
  color: var(--color-text);
}

.tenant-chat-connections-saved {
  margin: 0.75rem 0 0;
  font-size: 0.85rem;
}
.tenant-chat-connections-unknown {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem 0.75rem;
  margin: 0.5rem 0 0;
  font-size: 0.85rem;
  color: var(--color-warning);
}
</style>
