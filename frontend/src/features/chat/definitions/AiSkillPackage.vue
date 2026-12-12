<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * The import and the export of a skill in the format SKILL.md. An import fills the editor and saves nothing, so the
 * administrator reads the text before the model follows it.
 */
import { computed, ref } from 'vue'
import type { AiDefinitionDraft } from '@/features/chat/definitions/aiDefinitionDraft'

type SkillContent = Pick<AiDefinitionDraft, 'name' | 'description' | 'text' | 'files'>

const props = defineProps<{
  /** The shown content, which the export writes. */
  skill: SkillContent
  readOnly: boolean
  locked: boolean
}>()
const emit = defineEmits<{ import: [content: SkillContent] }>()
/** Whether an import reads its files. The editor is locked meanwhile, because the import replaces its text. */
const busy = defineModel<boolean>('busy', { required: true })

const fileInput = ref<HTMLInputElement | null>(null)
const folderInput = ref<HTMLInputElement | null>(null)
const error = ref('')
const result = ref<{ name: string; notes: string[] } | null>(null)
const exportable = computed(() => Boolean(props.skill.name.trim() && props.skill.text.trim()) && props.skill.files.every((file) => file.path.trim()))

async function readSelection(event: Event): Promise<void> {
  const input = event.target as HTMLInputElement
  const selected = [...input.files ?? []]
  // The browser reports the same file a second time only after the input was emptied.
  input.value = ''
  if (selected.length === 0) return

  busy.value = true
  error.value = ''
  result.value = null
  try {
    const { readSkill, SKILL_FILE, unpackArchive } = await import('@/features/chat/definitions/skillPackage')
    const bytesOf = async (file: File): Promise<Uint8Array> => new Uint8Array(await file.arrayBuffer())
    const [first] = selected
    let files
    if (input === folderInput.value) {
      files = selected.map((file) => ({ path: file.webkitRelativePath || file.name, size: file.size, read: () => bytesOf(file) }))
    } else if (/\.zip$/i.test(first!.name)) {
      files = unpackArchive(await bytesOf(first!))
    } else {
      // A download can have another name, for example "SKILL (1).md".
      files = [{ path: SKILL_FILE, size: first!.size, read: () => bytesOf(first!) }]
    }

    const { content, notes } = await readSkill(files)
    emit('import', content)
    result.value = { name: content.name, notes }
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : 'The skill could not be read.'
  } finally {
    busy.value = false
  }
}

async function download(): Promise<void> {
  error.value = ''
  try {
    const { packSkill } = await import('@/features/chat/definitions/skillPackage')
    const { fileName, bytes } = packSkill(props.skill)
    const url = URL.createObjectURL(new Blob([bytes as BlobPart], { type: 'application/zip' }))
    const link = document.createElement('a')
    link.href = url
    link.download = fileName
    link.click()
    URL.revokeObjectURL(url)
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : 'The skill could not be written.'
  }
}
</script>

<template>
  <div class="ai-skill-package" data-testid="ai-skill-package">
    <p class="ai-skill-package-hint">
      {{ readOnly
        ? 'Other tools read the ZIP file as a skill in the format SKILL.md.'
        : 'Import a skill in the format SKILL.md from a ZIP file, a folder or a single file. The import fills the fields below and saves nothing.' }}
    </p>
    <div class="ai-skill-package-actions">
      <template v-if="!readOnly">
        <button type="button" class="btn-secondary btn-sm" :disabled="locked" data-testid="ai-skill-import-file" @click="fileInput?.click()">
          Import ZIP or SKILL.md
        </button>
        <button type="button" class="btn-secondary btn-sm" :disabled="locked" data-testid="ai-skill-import-folder" @click="folderInput?.click()">
          Import folder
        </button>
      </template>
      <button type="button" class="btn-secondary btn-sm" :disabled="!exportable || busy" data-testid="ai-skill-export" @click="download">
        Download as ZIP
      </button>
    </div>
    <input ref="fileInput" type="file" accept=".zip,.md" hidden data-testid="ai-skill-file-input" @change="readSelection" />
    <input ref="folderInput" type="file" webkitdirectory hidden data-testid="ai-skill-folder-input" @change="readSelection" />

    <p v-if="error" class="error" role="alert" data-testid="ai-skill-package-error">{{ error }}</p>
    <div v-if="result" class="ai-skill-package-result" role="status" data-testid="ai-skill-imported">
      <p>The fields below hold the skill{{ result.name ? ` "${result.name}"` : '' }}. Read the text and the files before you save, because the model follows them.</p>
      <p v-for="note in result.notes" :key="note">{{ note }}</p>
    </div>
  </div>
</template>

<style scoped>
.ai-skill-package {
  display: grid;
  gap: 0.6rem;
  margin-bottom: 1.25rem;
}

.ai-skill-package p {
  margin: 0;
}

.ai-skill-package-hint {
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.ai-skill-package-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 0.5rem;
}

.ai-skill-package-result {
  display: grid;
  gap: 0.35rem;
  padding: 0.6rem 0.8rem;
  border-radius: var(--radius-md);
  background: var(--color-surface-raised);
  font-size: 0.85rem;
  overflow-wrap: anywhere;
}
</style>
