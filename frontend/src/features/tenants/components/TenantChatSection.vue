<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * The chat policy of a tenant and the retention period of its conversations. A chat sends repository content to an AI
 * provider and counts against the budgets of the client and the tenant, so a tenant administrator decides it for every
 * client of the tenant. The policy has three values, because "follow the installation default" has to stay expressible: a tenant that has
 * never stated a policy is on it, and returning to it removes the override. The installation value is named beside the
 * choice, because "default" means nothing without it.
 */

import { computed, onMounted, ref, watch } from 'vue'

import ChatUnlicensedNotice from '@/features/chat/components/ChatUnlicensedNotice.vue'
import { chatUnlicensedMessageOf, useChatLicense } from '@/features/chat/chatLicense'
import { getTenant, updateTenant, type ChatPolicy } from '@/services/tenantAdminService'
import { TenantApiError } from '@/services/tenantApiClient'

const props = defineProps<{ tenantId: string }>()

const MIN_DAYS = 1
const MAX_DAYS = 365

const policy = ref<ChatPolicy>('installationDefault')
const installationAllows = ref(false)
const installationDays = ref(30)
const retentionMode = ref<'installation' | 'tenant'>('installation')
const retentionDays = ref<number | string>('')
// The values of the last read. A save sends only the fields that differ from them, so it keeps a change that another
// administrator made to the other field after this read.
const loadedPolicy = ref<ChatPolicy>('installationDefault')
const loadedDays = ref<number | null>(null)
const loading = ref(false)
// The form stays hidden until a read has succeeded, so a failed read cannot be saved over with the initial values.
const loaded = ref(false)
const saving = ref(false)
const errorMessage = ref('')
const savedMessage = ref('')
const { unlicensedMessage, refuse } = useChatLicense()
const locked = computed(() => saving.value || !!unlicensedMessage.value)

const choices: Array<{ value: ChatPolicy; label: string }> = [
  { value: 'installationDefault', label: 'Follow the installation default' },
  { value: 'allowed', label: 'Allow chat' },
  { value: 'forbidden', label: 'Forbid chat' },
]

const installationSummary = computed(() =>
  installationAllows.value
    ? 'The installation default is currently on: if this tenant follows it, its clients can chat.'
    : 'The installation default is currently off: if this tenant follows it, its clients cannot chat.',
)

const allowsChat = computed(() =>
  policy.value === 'allowed' || (policy.value === 'installationDefault' && installationAllows.value))

const effectSummary = computed(() =>
  allowsChat.value
    ? "The users of this tenant's clients can chat once a client administrator selects chat models for their client."
    : "The users of this tenant's clients cannot chat. ProPR keeps the chat models and the chat scope of the clients, and they apply again when chat is allowed.",
)

// The retention period that the form holds: null for the installation value, otherwise the days of the tenant.
const formDays = computed<number | null>(() => (retentionMode.value === 'tenant' ? Number(retentionDays.value) : null))
const policyChanged = computed(() => policy.value !== loadedPolicy.value)
const daysChanged = computed(() => formDays.value !== loadedDays.value)

const daysError = computed(() => {
  if (retentionMode.value !== 'tenant') return ''
  const days = Number(retentionDays.value)
  return String(retentionDays.value).trim() !== '' && Number.isInteger(days) && days >= MIN_DAYS && days <= MAX_DAYS
    ? ''
    : `Enter a whole number of days from ${MIN_DAYS} to ${MAX_DAYS}.`
})

// Each read is numbered and only the newest one may write to the section, because the tenant detail route reuses this
// component across tenants.
let newestRead = 0

onMounted(load)
watch(() => props.tenantId, () => {
  savedMessage.value = ''
  void load()
})

async function load(): Promise<void> {
  const read = ++newestRead
  loading.value = true
  loaded.value = false
  errorMessage.value = ''
  try {
    const tenant = await getTenant(props.tenantId)
    if (read !== newestRead) return
    policy.value = tenant.chatPolicy ?? 'installationDefault'
    installationAllows.value = tenant.installationDefaultAllowsChat === true
    installationDays.value = tenant.installationChatRetentionDays ?? 30
    retentionMode.value = tenant.chatRetentionDays ? 'tenant' : 'installation'
    retentionDays.value = tenant.chatRetentionDays ?? installationDays.value
    loadedPolicy.value = policy.value
    loadedDays.value = tenant.chatRetentionDays ?? null
    loaded.value = true
  } catch (error) {
    if (read !== newestRead) return
    errorMessage.value = error instanceof Error ? error.message : 'The chat settings of the tenant could not be loaded.'
  } finally {
    if (read === newestRead) loading.value = false
  }
}

function changed(): void {
  savedMessage.value = ''
}

async function save(): Promise<void> {
  if (daysError.value || locked.value || (!policyChanged.value && !daysChanged.value)) return
  // The confirmation and the error belong to the tenant that was saved, so neither is shown once the route has moved on
  // to another tenant.
  const tenantId = props.tenantId
  saving.value = true
  errorMessage.value = ''
  savedMessage.value = ''
  try {
    await updateTenant(tenantId, {
      ...(policyChanged.value ? { chatPolicy: policy.value } : {}),
      // Zero returns the tenant to the installation value.
      ...(daysChanged.value ? { chatRetentionDays: formDays.value ?? 0 } : {}),
    })
    if (tenantId !== props.tenantId) return
    await load()
    if (tenantId === props.tenantId) savedMessage.value = 'Chat settings saved.'
  } catch (error) {
    if (tenantId !== props.tenantId) return
    const unlicensed = error instanceof TenantApiError
      ? chatUnlicensedMessageOf(error.status, { error: error.error, feature: error.feature, message: error.message })
      : null
    if (unlicensed) {
      refuse(unlicensed)
      return
    }

    const saveError = error instanceof Error ? error.message : 'The chat settings of the tenant could not be saved.'
    // A refusal with a client error stores nothing, so the form keeps the change. Any other failure does not show that
    // ProPR stored nothing: the server can store the change and the answer can still be lost. The section then reads the
    // tenant again, so the form shows what ProPR holds.
    if (error instanceof TenantApiError && error.status >= 400 && error.status < 500) {
      errorMessage.value = saveError
      return
    }

    await load()
    if (tenantId !== props.tenantId) return
    errorMessage.value = loaded.value
      ? `${saveError} The form shows the chat settings that ProPR holds after the failed save.`
      : `${saveError} ProPR could not read the chat settings again, so it is not known whether the change was stored.`
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <section class="section-card tenant-chat" data-testid="tenant-chat">
    <div class="section-card-header">
      <div>
        <h2>Chat</h2>
        <p class="section-subtitle">
          Decide whether the users of this tenant's clients can chat about pull requests and repositories, and how long
          ProPR keeps a conversation after its last message. A chat sends repository content to the AI provider of the
          chat model and counts against the monthly budgets of the client and the tenant.
        </p>
      </div>
    </div>

    <div class="section-card-body">
      <ChatUnlicensedNotice v-if="unlicensedMessage" :message="unlicensedMessage" />
      <p v-if="errorMessage" class="error" data-testid="tenant-chat-error">{{ errorMessage }}</p>
      <p v-if="loading" class="muted-hint">Loading the chat settings…</p>

      <p v-else-if="!loaded" class="muted-hint">
        ProPR could not read the chat settings of the tenant. Try again to show and change them.
        <button type="button" class="btn-secondary btn-sm" data-testid="tenant-chat-retry" @click="load">Try again</button>
      </p>

      <template v-else>
        <h3 class="field-section-label tenant-chat-heading">Chat policy</h3>
        <div class="tenant-chat-choices" role="radiogroup" aria-label="Chat policy">
          <label v-for="choice in choices" :key="choice.value" class="toggle-radio">
            <input
              type="radio"
              :name="`tenant-chat-policy-${tenantId}`"
              :data-testid="`tenant-chat-policy-${choice.value}`"
              :value="choice.value"
              :checked="policy === choice.value"
              :disabled="locked"
              :title="unlicensedMessage ?? undefined"
              @change="policy = choice.value; changed()"
            />
            <span>{{ choice.label }}</span>
          </label>
        </div>
        <p class="tenant-chat-summary" data-testid="tenant-chat-installation">{{ installationSummary }}</p>
        <p class="tenant-chat-summary" data-testid="tenant-chat-effect">{{ effectSummary }}</p>

        <h3 class="field-section-label tenant-chat-heading">Retention of conversations</h3>
        <div class="tenant-chat-choices" role="radiogroup" aria-label="Retention of conversations">
          <label class="toggle-radio">
            <input
              type="radio"
              :name="`tenant-chat-retention-${tenantId}`"
              data-testid="tenant-chat-retention-installation"
              :checked="retentionMode === 'installation'"
              :disabled="locked"
              :title="unlicensedMessage ?? undefined"
              @change="retentionMode = 'installation'; changed()"
            />
            <span>Use the installation value ({{ installationDays }} days)</span>
          </label>
          <label class="toggle-radio">
            <input
              type="radio"
              :name="`tenant-chat-retention-${tenantId}`"
              data-testid="tenant-chat-retention-tenant"
              :checked="retentionMode === 'tenant'"
              :disabled="locked"
              :title="unlicensedMessage ?? undefined"
              @change="retentionMode = 'tenant'; changed()"
            />
            <span>Keep conversations for</span>
          </label>
          <div v-if="retentionMode === 'tenant'" class="tenant-chat-days">
            <input
              v-model="retentionDays"
              type="number"
              :min="MIN_DAYS"
              :max="MAX_DAYS"
              step="1"
              class="form-input-sm"
              aria-label="Days after the last message"
              data-testid="tenant-chat-retention-days"
              :disabled="locked"
              :title="unlicensedMessage ?? undefined"
              @input="changed"
            />
            <span>days after the last message</span>
          </div>
          <span v-if="daysError" class="field-error" data-testid="tenant-chat-retention-error">{{ daysError }}</span>
        </div>
        <p class="tenant-chat-summary">
          ProPR deletes a conversation when the period has passed since its last message.
        </p>

        <div class="tenant-chat-actions">
          <button
            type="button"
            class="btn-primary btn-sm"
            :disabled="locked || !!daysError || (!policyChanged && !daysChanged)"
            :title="unlicensedMessage ?? undefined"
            data-testid="tenant-chat-save"
            @click="save"
          >
            {{ saving ? 'Saving…' : 'Save chat settings' }}
          </button>
          <span v-if="savedMessage" class="muted" data-testid="tenant-chat-saved">{{ savedMessage }}</span>
        </div>
      </template>
    </div>
  </section>
</template>

<style scoped>
.tenant-chat-heading {
  margin: 0 0 0.4rem;
}

.tenant-chat-heading:not(:first-child) {
  margin-block-start: 1.25rem;
}

.tenant-chat-choices {
  display: grid;
  gap: 0.4rem;
}

.toggle-radio {
  display: inline-flex;
  align-items: center;
  gap: 0.6rem;
  font-size: 0.9rem;
}

.tenant-chat-days {
  display: flex;
  align-items: center;
  gap: 0.6rem;
  margin-inline-start: 1.6rem;
  font-size: 0.9rem;
  color: var(--color-text-muted);
}

.tenant-chat-days input {
  width: 6rem;
}

.tenant-chat-summary {
  margin-block: 0.75rem 0;
  font-size: 0.85rem;
  color: var(--color-text-muted);
}

.tenant-chat-actions {
  display: flex;
  align-items: center;
  gap: 0.75rem;
  margin-block-start: 1rem;
}
</style>
