<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/** The text files of a skill. The model reads a file with a tool when the text of the skill refers to it. */
import type { AiDefinitionFileDraft } from '@/features/chat/definitions/aiDefinitionDraft'

defineProps<{ readOnly: boolean }>()
const files = defineModel<AiDefinitionFileDraft[]>({ required: true })

function change(index: number, part: Partial<AiDefinitionFileDraft>): void {
  files.value = files.value.map((file, position) => (position === index ? { ...file, ...part } : file))
}
</script>

<template>
  <div class="ai-skill-files" data-testid="ai-definition-files">
    <h4 class="field-section-label">Files</h4>
    <p class="ai-skill-files-hint">
      A skill can have text files, for example a checklist. Refer to a file by its path in the text of the skill, so that the
      model reads it when it needs it. ProPR runs no file.
    </p>
    <div v-for="(file, index) in files" :key="index" class="ai-skill-file" data-testid="ai-definition-file">
      <div class="ai-skill-file-path">
        <input
          type="text"
          :value="file.path"
          placeholder="checklist.md"
          :aria-label="`Path of file ${index + 1}`"
          data-testid="ai-definition-file-path"
          @input="change(index, { path: ($event.target as HTMLInputElement).value })"
        />
        <button
          v-if="!readOnly"
          type="button"
          class="btn-danger btn-xs"
          :aria-label="`Remove file ${file.path || index + 1}`"
          data-testid="ai-definition-file-remove"
          @click="files = files.filter((_, position) => position !== index)"
        >
          <i class="fi fi-rr-trash" aria-hidden="true"></i>
        </button>
      </div>
      <textarea
        :value="file.text"
        rows="6"
        spellcheck="false"
        :aria-label="`Text of file ${file.path || index + 1}`"
        data-testid="ai-definition-file-text"
        @input="change(index, { text: ($event.target as HTMLTextAreaElement).value })"
      />
    </div>
    <p v-if="readOnly && files.length === 0" class="muted">This skill has no files.</p>
    <button v-if="!readOnly" type="button" class="btn-secondary btn-sm" data-testid="ai-definition-file-add" @click="files = [...files, { path: '', text: '' }]">
      <i class="fi fi-rr-plus" aria-hidden="true"></i> Add file
    </button>
  </div>
</template>

<style scoped>
.ai-skill-files h4 {
  margin: 0 0 0.35rem;
}

.ai-skill-files-hint {
  margin: 0 0 0.6rem;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.ai-skill-file {
  display: grid;
  gap: 0.4rem;
  margin-bottom: 0.9rem;
}

.ai-skill-file-path {
  display: flex;
  align-items: center;
  gap: 0.5rem;
}

.ai-skill-file-path input {
  flex: 1;
}

.ai-skill-file textarea {
  width: 100%;
  resize: vertical;
  font-family: var(--font-mono, monospace);
  font-size: 0.85rem;
}
</style>
