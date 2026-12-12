<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * The dialog that shows one instruction, skill or agent with its saved versions. It edits a definition of the owner and
 * shows a definition of the tenant or of ProPR without input. The editor keeps the version that it read, and ProPR
 * refuses a save when another administrator saved a newer one in the meantime.
 */
import { computed, onMounted, ref, useId } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import { formatDateTime } from '@/components/usageDashboardFormatters'
import { useModalDialog } from '@/composables/useModalDialog'
import AiAgentFields from '@/features/chat/definitions/AiAgentFields.vue'
import AiInstructionRepositories from '@/features/chat/definitions/AiInstructionRepositories.vue'
import AiSkillFiles from '@/features/chat/definitions/AiSkillFiles.vue'
import AiSkillPackage from '@/features/chat/definitions/AiSkillPackage.vue'
import {
  draftOf,
  emptyDraft,
  estimatedTokens,
  KINDS,
  missingIn,
  requestOf,
  sameDraft,
  tokenText,
  type AiDefinitionChoices,
  type AiDefinitionDraft,
} from '@/features/chat/definitions/aiDefinitionDraft'
import {
  AiDefinitionError,
  createAiDefinition,
  getAiDefinition,
  getAiDefinitionVersion,
  listAiDefinitionVersions,
  replaceAiDefinition,
  type AiDefinitionKind,
  type AiDefinitionOwner,
  type AiDefinitionSummary,
  type AiDefinitionVersionSummary,
} from '@/services/aiDefinitionsService'

const props = defineProps<{
  owner: AiDefinitionOwner
  kind: AiDefinitionKind
  /** The definition to show, or null for a new one. */
  definition: AiDefinitionSummary | null
  readOnly: boolean
  choices: AiDefinitionChoices
  /** The skills that the owner can use, for the selection of an agent. */
  skills: AiDefinitionSummary[]
}>()

const emit = defineEmits<{
  saved: []
  close: []
  /** A save that ProPR refused, so that the page can disable the controls that the license does not cover. */
  refused: [error: unknown]
}>()

const id = useId()
const part = KINDS.find((entry) => entry.kind === props.kind)!
const draft = ref<AiDefinitionDraft>(emptyDraft())
const stored = ref<AiDefinitionDraft>(emptyDraft())
const version = ref(0)
const loading = ref(props.definition !== null)
const loadError = ref('')
const saving = ref(false)
const importing = ref(false)
const saveError = ref('')
const conflict = ref(false)
const confirmingClose = ref(false)
const versions = ref<AiDefinitionVersionSummary[] | null>(null)
const versionsError = ref('')
const reading = ref<{ version: number; draft: AiDefinitionDraft } | null>(null)

const title = computed(() => {
  if (!props.definition) return `Add ${part.one}`
  return `${props.readOnly ? 'Read' : 'Edit'} ${part.one}`
})
const shown = computed(() => reading.value?.draft ?? draft.value)
const locked = computed(() => props.readOnly || saving.value || importing.value || reading.value !== null)
const changed = computed(() => !sameDraft(props.kind, draft.value, stored.value))
const missing = computed(() => missingIn(props.kind, draft.value))
// A skill of ProPR has no saved versions.
const hasVersions = computed(() => props.definition !== null && props.definition.owner !== 'builtIn')
const tokens = computed(() => tokenText(estimatedTokens(shown.value.text), props.choices))

// Each read of an earlier version has a number, so a slower answer does not replace the version that the user selected last.
let newestVersionRead = 0

const { dialog, onKeydown, onCancel } = useModalDialog(() => true, requestClose)

onMounted(() => {
  if (props.definition) void load()
})

async function load(): Promise<void> {
  loading.value = true
  loadError.value = ''
  try {
    const answer = await getAiDefinition(props.owner, props.definition!.id!)
    stored.value = draftOf(answer.content)
    draft.value = draftOf(answer.content)
    version.value = answer.definition?.version ?? 0
    conflict.value = false
    saveError.value = ''
    reading.value = null
  } catch (error) {
    loadError.value = messageOf(error, 'The definition could not be loaded.')
  }

  loading.value = false
  if (versions.value) await loadVersions()
}

/** Keeps the text of the editor and takes the newest version as the base, so the next save adds a version after it. */
async function keepDraft(): Promise<void> {
  saving.value = true
  saveError.value = ''
  try {
    const answer = await getAiDefinition(props.owner, props.definition!.id!)
    stored.value = draftOf(answer.content)
    version.value = answer.definition?.version ?? 0
    conflict.value = false
  } catch (error) {
    saveError.value = messageOf(error, 'The definition could not be loaded.')
  }

  saving.value = false
  if (versions.value) await loadVersions()
}

async function save(): Promise<void> {
  if (locked.value || missing.value || !changed.value) return
  saving.value = true
  saveError.value = ''
  try {
    const content = requestOf(props.kind, draft.value)
    if (props.definition) {
      await replaceAiDefinition(props.owner, props.definition.id!, version.value, content)
    } else {
      await createAiDefinition(props.owner, props.kind, content, true)
    }

    emit('saved')
  } catch (error) {
    conflict.value = error instanceof AiDefinitionError && error.code === 'definition_changed'
    saveError.value = conflict.value ? '' : messageOf(error, 'The definition could not be saved.')
    emit('refused', error)
  } finally {
    saving.value = false
  }
}

async function loadVersions(): Promise<void> {
  versionsError.value = ''
  try {
    versions.value = await listAiDefinitionVersions(props.owner, props.definition!.id!)
  } catch (error) {
    versionsError.value = messageOf(error, 'The versions could not be loaded.')
  }
}

function toggleVersions(): void {
  if (versions.value) {
    newestVersionRead++
    versions.value = null
    reading.value = null
    return
  }

  void loadVersions()
}

async function readVersion(entry: AiDefinitionVersionSummary): Promise<void> {
  const read = ++newestVersionRead
  versionsError.value = ''
  try {
    const content = await getAiDefinitionVersion(props.owner, props.definition!.id!, entry.version!)
    if (read !== newestVersionRead) return
    reading.value = { version: entry.version!, draft: draftOf(content) }
  } catch (error) {
    if (read === newestVersionRead) versionsError.value = messageOf(error, 'The version could not be loaded.')
  }
}

function restoreVersion(): void {
  if (!reading.value) return
  draft.value = reading.value.draft
  reading.value = null
}

function requestClose(): void {
  if (saving.value) return
  // A save that the license refuses makes the editor read-only, and the text that is not saved is still in it.
  if (changed.value) {
    confirmingClose.value = true
    return
  }

  emit('close')
}

function messageOf(error: unknown, fallback: string): string {
  return error instanceof AiDefinitionError ? error.message : fallback
}
</script>

<template>
  <dialog
    ref="dialog"
    class="ai-definition-editor"
    :aria-labelledby="`${id}-title`"
    tabindex="-1"
    data-testid="ai-definition-editor"
    @keydown="onKeydown"
    @cancel="onCancel"
  >
    <header class="ai-definition-editor-header">
      <h2 :id="`${id}-title`">{{ title }}</h2>
      <button type="button" class="btn-ghost btn-sm" aria-label="Close" :disabled="saving" data-testid="ai-definition-close" @click="requestClose">✕</button>
    </header>

    <div class="ai-definition-editor-body">
      <p v-if="loading" class="muted">Loading the {{ part.one }}…</p>
      <p v-else-if="loadError" class="ai-definition-editor-line" role="alert">
        <span class="error" data-testid="ai-definition-load-error">{{ loadError }}</span>
        <button type="button" class="btn-secondary btn-sm" @click="load">Try again</button>
      </p>

      <template v-else>
        <p v-if="reading" class="ai-definition-editor-line ai-definition-reading" role="status" data-testid="ai-definition-reading">
          <span>Version {{ reading.version }} is shown.</span>
          <button v-if="!readOnly" type="button" class="btn-secondary btn-sm" data-testid="ai-definition-restore" @click="restoreVersion">
            Use this version as my text
          </button>
          <button type="button" class="btn-ghost btn-sm" data-testid="ai-definition-leave-version" @click="reading = null">
            {{ readOnly ? 'Back to the current version' : 'Back to my text' }}
          </button>
        </p>

        <AiSkillPackage v-if="kind === 'skill'" v-model:busy="importing" :skill="shown" :read-only="readOnly" :locked="locked" @import="Object.assign(draft, $event)" />

        <fieldset class="ai-definition-fields" :disabled="locked">
          <legend class="sr-only">{{ part.one }}</legend>
          <div class="form-field">
            <label :for="`${id}-name`">Name</label>
            <input :id="`${id}-name`" v-model="shown.name" type="text" maxlength="64" data-testid="ai-definition-name" />
          </div>

          <div class="form-field">
            <label :for="`${id}-description`">Description{{ kind === 'skill' ? '' : ' (optional)' }}</label>
            <textarea :id="`${id}-description`" v-model="shown.description" rows="2" maxlength="1024" data-testid="ai-definition-description" />
            <p v-if="kind === 'skill'" class="ai-definition-hint">
              The model reads the name and the description of every skill and selects a skill by them. Describe the requests
              for which the skill is meant.
            </p>
          </div>

          <div class="form-field">
            <label :for="`${id}-text`">{{ kind === 'agent' ? 'Text (optional)' : 'Text' }}</label>
            <textarea
              :id="`${id}-text`"
              v-model="shown.text"
              class="ai-definition-text"
              rows="14"
              maxlength="100000"
              spellcheck="false"
              data-testid="ai-definition-text"
            />
            <p class="ai-definition-hint" data-testid="ai-definition-tokens">
              {{ tokens }}. Every member who can chat in the client can read this text, and the model can repeat it. Do not
              enter passwords, tokens or other secrets.
            </p>
          </div>

          <AiInstructionRepositories v-if="kind === 'instruction' && (owner.kind === 'client' || shown.repositories.length > 0)" v-model="shown.repositories" :choices="choices" />
          <AiSkillFiles v-if="kind === 'skill'" v-model="shown.files" :read-only="locked" />
          <AiAgentFields v-if="kind === 'agent'" :draft="shown" :choices="choices" :skills="skills" @change="Object.assign(shown, $event)" />
        </fieldset>

        <section v-if="hasVersions" class="ai-definition-versions">
          <button type="button" class="btn-secondary btn-sm" :aria-expanded="versions !== null" data-testid="ai-definition-versions" @click="toggleVersions">
            {{ versions ? 'Hide versions' : 'Show versions' }}
          </button>
          <p v-if="versionsError" class="error" role="alert">{{ versionsError }}</p>
          <ul v-if="versions">
            <li v-for="entry in versions" :key="entry.version" data-testid="ai-definition-version">
              <span class="ai-definition-version-number">Version {{ entry.version }}</span>
              <span class="muted">{{ formatDateTime(entry.savedAt) }}{{ entry.savedByName ? `, ${entry.savedByName}` : '' }}</span>
              <span class="muted">{{ tokenText(entry.estimatedTokens ?? 0, { ...choices, models: [] }) }}</span>
              <button
                type="button"
                class="btn-ghost btn-xs"
                :disabled="saving || importing || reading?.version === entry.version"
                :aria-label="`Show version ${entry.version}`"
                data-testid="ai-definition-read-version"
                @click="readVersion(entry)"
              >
                Show
              </button>
            </li>
          </ul>
        </section>
      </template>
    </div>

    <footer class="ai-definition-editor-footer">
      <div v-if="conflict" class="ai-definition-conflict" role="alert" data-testid="ai-definition-conflict">
        <p>Another administrator changed this {{ part.one }} after you opened it.</p>
        <div class="ai-definition-editor-line">
          <button type="button" class="btn-secondary btn-sm" :disabled="saving || importing" data-testid="ai-definition-load-newest" @click="load">
            Load the newest version and drop my text
          </button>
          <button type="button" class="btn-secondary btn-sm" :disabled="saving || importing" data-testid="ai-definition-keep-draft" @click="keepDraft">
            Keep my text and save it after the newest version
          </button>
        </div>
        <p v-if="saveError" class="error" data-testid="ai-definition-recovery-error">{{ saveError }}</p>
      </div>
      <p v-else-if="saveError" class="error" role="alert" data-testid="ai-definition-save-error">{{ saveError }}</p>
      <p v-else-if="!readOnly && !loading && !loadError && changed && missing" class="muted" data-testid="ai-definition-missing">{{ missing }}</p>

      <div class="ai-definition-editor-actions">
        <button type="button" class="btn-secondary" :disabled="saving" data-testid="ai-definition-cancel" @click="requestClose">
          {{ readOnly ? 'Close' : 'Cancel' }}
        </button>
        <button
          v-if="!readOnly"
          type="button"
          class="btn-primary"
          :disabled="loading || !!loadError || locked || conflict || !changed || !!missing"
          data-testid="ai-definition-save"
          @click="save"
        >
          {{ saving ? 'Saving…' : 'Save' }}
        </button>
      </div>
    </footer>
  </dialog>

  <ConfirmDialog
    :open="confirmingClose"
    message="Close the editor and drop the changes that are not saved?"
    confirm-label="Drop changes"
    cancel-label="Keep editing"
    @confirm="emit('close')"
    @cancel="confirmingClose = false"
  />
</template>

<style scoped>
.ai-definition-editor {
  width: min(60rem, calc(100vw - 2rem));
  max-width: none;
  max-height: calc(100dvh - 2rem);
  margin: auto;
  padding: 0;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-xl);
  background: var(--color-surface);
  color: var(--color-text);
}

.ai-definition-editor[open] {
  display: flex;
  flex-direction: column;
}

.ai-definition-editor::backdrop {
  background: rgba(0, 0, 0, 0.6);
}

.ai-definition-editor-header,
.ai-definition-editor-footer {
  flex: none;
  padding: 1rem 1.5rem;
}

.ai-definition-editor-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  border-bottom: 1px solid var(--color-border);
}

.ai-definition-editor-header h2 {
  margin: 0;
  font-size: 1.1rem;
}

.ai-definition-editor-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 1.25rem 1.5rem;
}

.ai-definition-editor-footer {
  display: grid;
  gap: 0.75rem;
  border-top: 1px solid var(--color-border);
}

.ai-definition-editor-footer p {
  margin: 0;
}

.ai-definition-editor-actions {
  display: flex;
  justify-content: flex-end;
  gap: 0.75rem;
}

.ai-definition-editor-line {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem 0.75rem;
  margin: 0;
}

.ai-definition-reading {
  margin-bottom: 1rem;
  padding: 0.6rem 0.8rem;
  border-radius: var(--radius-md);
  background: var(--color-surface-raised);
}

.ai-definition-conflict {
  display: grid;
  gap: 0.6rem;
  color: var(--color-warning);
}

.ai-definition-fields {
  display: grid;
  gap: 1rem;
  min-width: 0;
  margin: 0;
  padding: 0;
  border: 0;
}

.ai-definition-fields .form-field {
  margin: 0;
}

.ai-definition-fields textarea {
  width: 100%;
  resize: vertical;
}

.ai-definition-text {
  font-family: var(--font-mono, monospace);
  font-size: 0.85rem;
  line-height: 1.5;
}

.ai-definition-hint {
  margin: 0.35rem 0 0;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.ai-definition-versions {
  margin-top: 1.25rem;
}

.ai-definition-versions ul {
  display: grid;
  gap: 0.4rem;
  margin: 0.75rem 0 0;
  padding: 0;
  list-style: none;
  font-size: 0.85rem;
}

.ai-definition-versions li {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.35rem 0.9rem;
}

.ai-definition-version-number {
  min-width: 5.5rem;
  font-weight: 600;
}

.sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip-path: inset(50%);
  white-space: nowrap;
}
</style>
