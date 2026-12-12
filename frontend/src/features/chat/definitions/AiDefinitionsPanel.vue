<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * The instructions, skills and agents of a tenant or a client. A client also lists those of its tenant and the skills of
 * ProPR, which a client administrator reads and, except for the instructions of the tenant, switches off for the client.
 */
import { computed, ref, watch } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import ChatUnlicensedNotice from '@/features/chat/components/ChatUnlicensedNotice.vue'
import AiDefinitionEditor from '@/features/chat/definitions/AiDefinitionEditor.vue'
import { KINDS, ownerLabel, tokenText, type AiDefinitionChoices } from '@/features/chat/definitions/aiDefinitionDraft'
import { useAiDefinitions } from '@/features/chat/definitions/useAiDefinitions'
import type { AiDefinitionKind, AiDefinitionOwner, AiDefinitionSummary } from '@/services/aiDefinitionsService'

const props = withDefaults(defineProps<{
  owner: AiDefinitionOwner
  choices: AiDefinitionChoices
  /** Whether the page shows the panel. The panel reads the list each time it becomes visible. */
  active?: boolean
}>(), { active: true })

const store = useAiDefinitions(() => props.owner)
const { definitions, status, loadError, actionError, busy, chatUnlicensedMessage, agentsUnlicensedMessage, agentsOffered } = store
const editing = ref<{ kind: AiDefinitionKind; definition: AiDefinitionSummary | null } | null>(null)
const deleting = ref<AiDefinitionSummary | null>(null)

const isClient = computed(() => props.owner.kind === 'client')
const shownKinds = computed(() => KINDS.filter((part) => part.kind !== 'agent' || agentsOffered.value))
const skills = computed(() => definitions.value.filter((definition) => definition.kind === 'skill'))
const deleteMessage = computed(() => {
  const definition = deleting.value
  if (!definition) return ''
  const label = KINDS.find((entry) => entry.kind === definition.kind)!.one
  return `Delete the ${label} "${definition.name}" and all its versions? The deletion cannot be undone.`
})

watch(() => [props.owner.kind, props.owner.id, props.active] as const, ([kind, id, active], before) => {
  if (before && (before[0] !== kind || before[1] !== id)) {
    editing.value = null
    deleting.value = null
    store.reset()
  }

  if (active) void store.load()
}, { immediate: true })

function entriesOf(kind: AiDefinitionKind): AiDefinitionSummary[] {
  return definitions.value.filter((definition) => definition.kind === kind)
}

function isOwn(definition: AiDefinitionSummary): boolean {
  return definition.owner === props.owner.kind
}

function lockMessage(kind: AiDefinitionKind): string | null {
  return chatUnlicensedMessage.value ?? (kind === 'agent' ? agentsUnlicensedMessage.value : null)
}

/** Whether the page can switch the definition: its own, and the ones that a client administrator can switch off. */
function canSwitch(definition: AiDefinitionSummary): boolean {
  if (isOwn(definition)) return true
  return isClient.value && definition.kind !== 'instruction' && definition.enabled === true
}

function inUse(definition: AiDefinitionSummary): boolean {
  return definition.enabled === true && definition.available === true
}

// The browser has already changed the checkbox. When ProPR refuses the change, the bound value stays the same and Vue does
// not write it again, so the checkbox gets the stored value here.
async function switchUse(definition: AiDefinitionSummary, event: Event): Promise<void> {
  const box = event.target as HTMLInputElement
  await store.setInUse(definition, box.checked)
  const current = definitions.value.find((entry) => entry.id === definition.id)
  if (current) box.checked = inUse(current)
}

function fixedUse(definition: AiDefinitionSummary): string {
  if (!definition.enabled) return 'Disabled by the tenant'
  return isClient.value ? 'Applies to every client' : 'Offered to every client'
}

function canMove(definition: AiDefinitionSummary, step: -1 | 1): boolean {
  const own = entriesOf(definition.kind!).filter(isOwn)
  return own[own.indexOf(definition) + step] !== undefined
}

async function confirmDelete(): Promise<void> {
  const definition = deleting.value
  deleting.value = null
  if (definition) await store.remove(definition)
}

function onSaved(): void {
  editing.value = null
  void store.load()
}
</script>

<template>
  <div class="ai-definitions" data-testid="ai-definitions">
    <ChatUnlicensedNotice v-if="chatUnlicensedMessage" :message="chatUnlicensedMessage" />

    <p v-if="status === 'error'" class="ai-definitions-load-error" role="alert" data-testid="ai-definitions-load-error">
      <span class="error">{{ loadError }}</span>
      <button type="button" class="btn-secondary btn-sm" data-testid="ai-definitions-retry" @click="store.load()">Try again</button>
    </p>
    <p v-else-if="status !== 'loaded'" class="muted">Loading the definitions…</p>

    <template v-if="status === 'loaded'">
      <section v-for="part in shownKinds" :key="part.kind" class="section-card" :data-testid="`ai-definitions-${part.kind}`">
        <div class="section-card-header">
          <div>
            <h3>{{ part.title }}</h3>
            <p class="ai-definitions-purpose">{{ part.purpose }}</p>
          </div>
          <button
            v-if="part.kind !== 'agent' || !agentsUnlicensedMessage"
            type="button"
            class="btn-primary btn-sm ai-definitions-add"
            :disabled="busy || !!lockMessage(part.kind)"
            :title="lockMessage(part.kind) ?? undefined"
            :data-testid="`ai-definition-add-${part.kind}`"
            @click="editing = { kind: part.kind, definition: null }"
          >
            <i class="fi fi-rr-plus" aria-hidden="true"></i> Add {{ part.one }}
          </button>
        </div>

        <div class="section-card-body">
          <p
            v-if="part.kind === 'agent' && agentsUnlicensedMessage && !chatUnlicensedMessage"
            class="premium-unavailable-state ai-definitions-notice"
            role="note"
            data-testid="ai-agents-unlicensed"
          >
            <i class="fi fi-rr-lock" aria-hidden="true"></i>
            <span>{{ agentsUnlicensedMessage }}</span>
          </p>
          <p v-if="actionError?.kind === part.kind" class="error" role="alert" data-testid="ai-definition-action-error">{{ actionError.message }}</p>
          <p v-if="entriesOf(part.kind).length === 0" class="muted" :data-testid="`ai-definitions-empty-${part.kind}`">
            No {{ part.title.toLowerCase() }} yet.
          </p>

          <div v-else class="ai-definitions-scroll">
            <table class="admin-table ai-definitions-table">
              <thead>
                <tr>
                  <th class="ai-definitions-use">In use</th>
                  <th>Name</th>
                  <th class="ai-definitions-owner">Owner</th>
                  <th class="ai-definitions-size">Text</th>
                  <th class="ai-definitions-actions text-right">Actions</th>
                </tr>
              </thead>
              <tbody>
                <tr
                  v-for="definition in entriesOf(part.kind)"
                  :key="definition.id"
                  data-testid="ai-definition-row"
                  :data-name="definition.name"
                  :data-owner="definition.owner"
                >
                  <td>
                    <input
                      v-if="canSwitch(definition)"
                      type="checkbox"
                      :checked="inUse(definition)"
                      :disabled="busy || !!lockMessage(part.kind)"
                      :title="lockMessage(part.kind) ?? undefined"
                      :aria-label="`Use ${definition.name}`"
                      data-testid="ai-definition-use"
                      @change="switchUse(definition, $event)"
                    />
                    <span v-else class="muted ai-definitions-fixed" data-testid="ai-definition-fixed">{{ fixedUse(definition) }}</span>
                  </td>
                  <td>
                    <span class="ai-definitions-name">{{ definition.name }}</span>
                    <span v-if="definition.description" class="ai-definitions-description">{{ definition.description }}</span>
                  </td>
                  <td><span class="chip chip-sm chip-muted">{{ ownerLabel(definition) }}</span></td>
                  <td class="ai-definitions-tokens">
                    {{ tokenText(definition.estimatedTokens ?? 0, choices) }}
                    <span v-if="definition.fileCount"> and {{ definition.fileCount }} {{ definition.fileCount === 1 ? 'file' : 'files' }}</span>
                  </td>
                  <td class="text-right">
                    <span class="ai-definitions-buttons">
                      <template v-if="isOwn(definition)">
                        <button
                          type="button"
                          class="btn-ghost btn-xs"
                          :disabled="busy || !!lockMessage(part.kind) || !canMove(definition, -1)"
                          :aria-label="`Move ${definition.name} up`"
                          title="Move up"
                          data-testid="ai-definition-up"
                          @click="store.move(definition, -1)"
                        >
                          <i class="fi fi-rr-angle-small-up" aria-hidden="true"></i>
                        </button>
                        <button
                          type="button"
                          class="btn-ghost btn-xs"
                          :disabled="busy || !!lockMessage(part.kind) || !canMove(definition, 1)"
                          :aria-label="`Move ${definition.name} down`"
                          title="Move down"
                          data-testid="ai-definition-down"
                          @click="store.move(definition, 1)"
                        >
                          <i class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
                        </button>
                      </template>
                      <button
                        type="button"
                        class="btn-secondary btn-xs"
                        :aria-label="`${isOwn(definition) && !lockMessage(part.kind) ? 'Edit' : 'Read'} ${definition.name}`"
                        data-testid="ai-definition-open"
                        @click="editing = { kind: part.kind, definition }"
                      >
                        {{ isOwn(definition) && !lockMessage(part.kind) ? 'Edit' : 'Read' }}
                      </button>
                      <button
                        v-if="isOwn(definition)"
                        type="button"
                        class="btn-danger btn-xs"
                        :disabled="busy || !!chatUnlicensedMessage"
                        :aria-label="`Delete ${definition.name}`"
                        title="Delete"
                        data-testid="ai-definition-delete"
                        @click="deleting = definition"
                      >
                        <i class="fi fi-rr-trash" aria-hidden="true"></i>
                      </button>
                    </span>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </div>
      </section>
    </template>

    <AiDefinitionEditor
      v-if="editing"
      :key="`${editing.kind}-${editing.definition?.id ?? 'new'}`"
      :owner="owner"
      :kind="editing.kind"
      :definition="editing.definition"
      :read-only="!!lockMessage(editing.kind) || (editing.definition !== null && !isOwn(editing.definition))"
      :choices="choices"
      :skills="skills"
      @saved="onSaved"
      @close="editing = null"
      @refused="store.noteRefusal"
    />

    <ConfirmDialog
      :open="deleting !== null"
      :message="deleteMessage"
      confirm-label="Delete"
      @confirm="confirmDelete"
      @cancel="deleting = null"
    />
  </div>
</template>

<style scoped>
.ai-definitions {
  display: grid;
  gap: 1.25rem;
}

.ai-definitions .section-card {
  margin: 0;
}

.ai-definitions-purpose {
  margin: 0.35rem 0 0;
  max-width: 56rem;
  font-size: 0.85rem;
  color: var(--color-text-muted);
}

.ai-definitions-add {
  flex: none;
  white-space: nowrap;
}

.ai-definitions-notice {
  display: flex;
  align-items: baseline;
  gap: 0.5rem;
  margin: 0 0 0.75rem;
  font-size: 0.85rem;
}

.ai-definitions-load-error {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.ai-definitions-load-error .error {
  margin: 0;
}

.ai-definitions-scroll {
  overflow-x: auto;
}

.ai-definitions-table {
  min-width: 50rem;
  table-layout: fixed;
}

.ai-definitions-use {
  width: 8rem;
}

.ai-definitions-owner {
  width: 6rem;
}

.ai-definitions-size {
  width: 11rem;
}

.ai-definitions-actions {
  width: 17rem;
}

.ai-definitions-name,
.ai-definitions-description {
  display: block;
  overflow-wrap: anywhere;
}

.ai-definitions-name {
  font-weight: 600;
}

.ai-definitions-description,
.ai-definitions-fixed,
.ai-definitions-tokens {
  font-size: 0.82rem;
}

.ai-definitions-description,
.ai-definitions-tokens {
  color: var(--color-text-muted);
}

.ai-definitions-buttons {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
}
</style>
