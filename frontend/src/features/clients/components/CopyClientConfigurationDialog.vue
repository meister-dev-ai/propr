<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
import { computed, nextTick, ref, useId, watch } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'
import {
  copyClientConfiguration,
  listConfigurationSourceConnections,
  listConfigurationSources,
  type ClientConfigurationCopyRequest,
  type ClientConfigurationSource,
  type ClientConfigurationSourceConnections,
} from '@/services/clientConfigurationCopyService'

const props = defineProps<{
  isOpen: boolean
  clientId: string
  clientName: string
  tenantName?: string | null
  budgetAvailable: boolean
  proCursorAvailable: boolean
  codeInsightsAvailable: boolean
  chatAvailable: boolean
}>()
const emit = defineEmits<{
  'update:isOpen': [open: boolean]
  copied: [selection: ClientConfigurationCopyRequest]
}>()

const id = useId()
const { dialog, onKeydown, onCancel } = useModalDialog(() => props.isOpen, close)
const confirmHeading = ref<HTMLElement>()
const sources = ref<ClientConfigurationSource[]>([])
const sourceId = ref('')
const sourceConnections = ref<ClientConfigurationSourceConnections>()
const categories = computed(() => [
  { key: 'clientSettings', label: 'Client settings', available: true },
  { key: 'scmConnections', label: 'SCM connections', available: true },
  { key: 'aiConnections', label: 'AI connection settings', available: true },
  { key: 'budgetSettings', label: 'Budget settings', available: props.budgetAvailable },
  { key: 'proCursorSettings', label: 'ProCursor settings', available: props.proCursorAvailable },
  { key: 'codeInsightsSettings', label: 'Code Insights settings', available: props.codeInsightsAvailable },
  { key: 'aiDefinitions', label: 'Instructions, skills and agents of the chat', available: props.chatAvailable },
] as const)
type Category = typeof categories.value[number]['key']
const selected = ref<Category[]>([])
const connectionGroups = [
  { key: 'scmConnections', label: 'Select SCM connections', empty: 'The source has no SCM connections.' },
  { key: 'aiConnections', label: 'Select AI connections', empty: 'The source has no AI connections.' },
] as const
const connectionIds = ref({ scmConnections: [] as string[], aiConnections: [] as string[] })
const loadingSources = ref(false)
const loadingConnections = ref(false)
const sourceError = ref('')
const connectionError = ref('')
const copyError = ref('')
const confirming = ref(false)
const copying = ref(false)
let sourceLoad = 0
let connectionLoad = 0
const source = computed(() => sources.value.find(item => item.id === sourceId.value))
const selectedCategories = computed(() => categories.value.filter(category => category.available && selected.value.includes(category.key)))
const canContinue = computed(() =>
  !!source.value && selectedCategories.value.length > 0 &&
  connectionGroups.every(group => !isSelected(group.key) || connectionIds.value[group.key].length > 0),
)

watch(() => props.isOpen, (open) => {
  if (!open) {
    sourceLoad++
    connectionLoad++
    return
  }
  sourceId.value = ''
  sourceConnections.value = undefined
  selected.value = []
  connectionIds.value = { scmConnections: [], aiConnections: [] }
  connectionError.value = ''
  copyError.value = ''
  confirming.value = false
  void loadSources()
}, { immediate: true })

watch(sourceId, () => {
  connectionIds.value = { scmConnections: [], aiConnections: [] }
  void loadConnections()
})

function isSelected(key: Category): boolean {
  return selectedCategories.value.some(category => category.key === key)
}

async function loadSources(): Promise<void> {
  const request = ++sourceLoad
  loadingSources.value = true
  sources.value = []
  sourceError.value = ''
  try {
    const clients = await listConfigurationSources(props.clientId)
    if (request === sourceLoad) sources.value = clients
  } catch (error) {
    if (request === sourceLoad) {
      sourceError.value = error instanceof Error ? error.message : 'Could not load source clients.'
    }
  } finally {
    if (request === sourceLoad) loadingSources.value = false
  }
}

async function loadConnections(): Promise<void> {
  const request = ++connectionLoad
  const requestedSource = sourceId.value
  sourceConnections.value = undefined
  connectionError.value = ''
  loadingConnections.value = !!requestedSource
  if (!requestedSource) return

  try {
    const connections = await listConfigurationSourceConnections(props.clientId, requestedSource)
    if (request === connectionLoad) sourceConnections.value = connections
  } catch (error) {
    if (request === connectionLoad) {
      connectionError.value = error instanceof Error ? error.message : 'Could not load the source connections.'
    }
  } finally {
    if (request === connectionLoad) loadingConnections.value = false
  }
}

function close(): void {
  if (!copying.value) emit('update:isOpen', false)
}

function chooseAgain(): void {
  confirming.value = false
  copyError.value = ''
}

async function submit(): Promise<void> {
  if (!canContinue.value || copying.value) return
  if (!confirming.value) {
    confirming.value = true
    await nextTick()
    confirmHeading.value?.focus()
    return
  }

  const selection: ClientConfigurationCopyRequest = {
    sourceClientId: sourceId.value,
    clientSettings: isSelected('clientSettings'),
    budgetSettings: isSelected('budgetSettings'),
    proCursorSettings: isSelected('proCursorSettings'),
    codeInsightsSettings: isSelected('codeInsightsSettings'),
    aiDefinitions: isSelected('aiDefinitions'),
    scmConnections: isSelected('scmConnections'),
    aiConnections: isSelected('aiConnections'),
    scmConnectionIds: isSelected('scmConnections') ? connectionIds.value.scmConnections : [],
    aiConnectionIds: isSelected('aiConnections') ? connectionIds.value.aiConnections : [],
  }
  copyError.value = ''
  copying.value = true
  try {
    await copyClientConfiguration(props.clientId, selection)
    emit('copied', selection)
    emit('update:isOpen', false)
  } catch (error) {
    copyError.value = error instanceof Error ? error.message : 'Could not copy the configuration.'
  } finally {
    copying.value = false
  }
}
</script>

<template>
  <Teleport to="body">
    <dialog
      v-if="isOpen"
      ref="dialog"
      class="configuration-copy-dialog"
      :aria-labelledby="`${id}-title`"
      tabindex="-1"
      @keydown="onKeydown"
      @cancel="onCancel"
    >
      <form class="configuration-copy-form" @submit.prevent="submit">
        <h3 :id="`${id}-title`">Copy config from</h3>

        <template v-if="!confirming">
          <label class="form-field">
            <span>Source client</span>
            <select v-model="sourceId" :disabled="loadingSources || sources.length === 0">
              <option value="">{{ loadingSources ? 'Loading clients…' : 'Select a client' }}</option>
              <option v-for="item in sources" :key="item.id" :value="item.id">
                {{ item.displayName }}{{ item.tenantDisplayName ? ` (${item.tenantDisplayName})` : '' }}
              </option>
            </select>
          </label>
          <div v-if="sourceError">
            <p class="error" role="alert">{{ sourceError }}</p>
            <button type="button" class="btn-secondary" @click="loadSources">Retry</button>
          </div>
          <p v-else-if="!loadingSources && sources.length === 0">No other clients are available to copy from.</p>

          <fieldset v-if="source" class="configuration-copy-categories">
            <legend>Configuration to copy</legend>
            <label v-for="category in categories" :key="category.key" class="checkbox-field">
              <input v-model="selected" type="checkbox" :value="category.key" :disabled="!category.available">
              <span>{{ category.label }}{{ category.available ? '' : ' (unavailable)' }}</span>
            </label>
          </fieldset>

          <template v-if="isSelected('scmConnections') || isSelected('aiConnections')">
            <p v-if="loadingConnections" role="status">Loading connections…</p>
            <div v-else-if="connectionError">
              <p class="error" role="alert">{{ connectionError }}</p>
              <button type="button" class="btn-secondary" @click="loadConnections">Retry</button>
            </div>
            <template v-else>
              <template v-for="group in connectionGroups" :key="group.key">
                <template v-if="isSelected(group.key)">
                  <v-autocomplete
                    v-if="sourceConnections?.[group.key]?.length"
                    v-model="connectionIds[group.key]"
                    :items="sourceConnections?.[group.key] ?? []"
                    :item-title="item => item.provider ? `${item.displayName} · ${item.provider}` : item.displayName ?? ''"
                    :label="group.label"
                    :menu-props="{ attach: true, maxHeight: 240 }"
                    item-value="id"
                    multiple
                    chips
                    closable-chips
                    clear-on-select
                    hide-details
                  />
                  <p v-else>{{ group.empty }}</p>
                </template>
              </template>
            </template>
          </template>
        </template>

        <template v-else>
          <h4 ref="confirmHeading" tabindex="-1">Are you sure you want to copy this configuration?</h4>
          <p>
            Copy from <strong>{{ source?.displayName }}{{ source?.tenantDisplayName ? ` (${source.tenantDisplayName})` : '' }}</strong>
            to <strong>{{ clientName }}{{ tenantName ? ` (${tenantName})` : '' }}</strong>.
          </p>
          <ul class="configuration-copy-summary">
            <li v-for="category in selectedCategories" :key="category.key">
              {{ category.label }}<template v-if="category.key === 'scmConnections' || category.key === 'aiConnections'">
                <ul>
                  <li v-for="connection in sourceConnections?.[category.key]?.filter(item => item.id && connectionIds[category.key].includes(item.id))" :key="connection.id">
                    {{ connection.displayName }}
                  </li>
                </ul>
              </template>
            </li>
          </ul>
          <p v-if="isSelected('clientSettings')">
            Client settings replace the destination’s review settings and review pass list.
          </p>
          <p v-if="isSelected('budgetSettings')">Budget settings replace the destination’s budget caps.</p>
          <p v-if="isSelected('codeInsightsSettings')">Code Insights settings replace the destination’s collection setting and add new custom finding types.</p>
          <p v-if="isSelected('aiDefinitions')">
            The instructions, skills and agents are added to those of the destination. ProPR refuses the copy if the
            destination already has one of the same kind and name. Between clients of one tenant, the destination also takes
            over which skills and agents of the tenant and of ProPR are switched off. A copied agent has no preferred model
            if the copy does not include the AI connection of that model.
          </p>
          <p v-if="isSelected('scmConnections') || isSelected('aiConnections')">
            Copied connections start inactive. Configure any required credentials before activating them.
          </p>
          <p v-if="isSelected('aiConnections')">
            Existing logical models and purpose routes retain their bindings.
            Re-enter any custom AI HTTP headers or query parameters on the destination.
          </p>
          <p v-if="copyError" class="error" role="alert">{{ copyError }}</p>
        </template>

        <div class="configuration-copy-actions">
          <button type="button" class="btn-secondary" :disabled="copying" @click="confirming ? chooseAgain() : close()">
            {{ confirming ? 'Back' : 'Cancel' }}
          </button>
          <button type="submit" class="btn-primary" :disabled="!canContinue || copying">
            {{ copying ? 'Copying…' : confirming ? 'Copy configuration' : 'Continue' }}
          </button>
        </div>
      </form>
    </dialog>
  </Teleport>
</template>

<style scoped>
.configuration-copy-dialog {
  width: min(36rem, calc(100vw - 2rem));
  max-height: calc(100dvh - 2rem);
  margin: auto;
  padding: 1.5rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-xl);
  background: var(--color-surface);
  color: var(--color-text);
}

.configuration-copy-dialog::backdrop {
  background: rgba(0, 0, 0, 0.6);
}

.configuration-copy-form,
.configuration-copy-categories {
  display: grid;
  gap: 0.75rem;
  min-width: 0;
}

.configuration-copy-categories {
  padding: 0.5rem 0;
  border: 0;
}

.configuration-copy-summary,
.configuration-copy-summary ul {
  padding-inline-start: 1.25rem;
}

.configuration-copy-actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 0.75rem;
}
</style>
