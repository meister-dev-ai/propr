<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/**
 * The repositories of an instruction. The list holds the repositories of the client and the bound ones that the client
 * no longer lists, so that an administrator can remove those.
 */
import { computed, ref } from 'vue'
import { isBound, listedRepositories, type AiDefinitionChoices } from '@/features/chat/definitions/aiDefinitionDraft'
import type { ChatRepository } from '@/services/chatSettingsService'

const FILTER_THRESHOLD = 8

const props = defineProps<{ choices: AiDefinitionChoices }>()
const bound = defineModel<ChatRepository[]>({ required: true })

const filter = ref('')
const listed = computed(() => listedRepositories(bound.value, props.choices.repositories))
const visible = computed(() => {
  const needle = filter.value.trim().toLowerCase()
  return listed.value.filter((entry) => !needle || (entry.repository.displayPath ?? '').toLowerCase().includes(needle))
})

function toggle(repository: ChatRepository, checked: boolean): void {
  bound.value = checked ? [...bound.value, repository] : bound.value.filter((entry) => !isBound([entry], repository))
}
</script>

<template>
  <div class="ai-instruction-repositories" data-testid="ai-definition-repositories">
    <h4 class="field-section-label">Repositories</h4>
    <p class="ai-instruction-repositories-hint">
      Without a selection, the instruction applies to every answer. With a selection, it applies when the conversation is
      about a pull request of a selected repository, and the model loads it before it explains code of one.
    </p>
    <p v-if="listed.length === 0" class="muted">The pull request list of this client covers no repository yet.</p>
    <template v-else>
      <input
        v-if="listed.length > FILTER_THRESHOLD || filter"
        v-model="filter"
        type="search"
        class="form-input-sm"
        placeholder="Filter repositories"
        aria-label="Filter repositories"
        data-testid="ai-definition-repository-filter"
      />
      <ul>
        <li v-for="entry in visible" :key="`${entry.repository.providerScopePath}|${entry.repository.providerProjectKey}|${entry.repository.repositoryId}`">
          <label>
            <input
              type="checkbox"
              :checked="isBound(bound, entry.repository)"
              data-testid="ai-definition-repository"
              :data-repository="entry.repository.displayPath"
              @change="toggle(entry.repository, ($event.target as HTMLInputElement).checked)"
            />
            <span>{{ entry.repository.displayPath }}</span>
            <span v-if="!entry.known" class="chip chip-sm chip-warning">Not in the pull request list</span>
          </label>
        </li>
      </ul>
    </template>
  </div>
</template>

<style scoped>
.ai-instruction-repositories h4 {
  margin: 0 0 0.35rem;
}

.ai-instruction-repositories-hint {
  margin: 0 0 0.6rem;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.ai-instruction-repositories ul {
  display: grid;
  gap: 0.35rem;
  max-height: 14rem;
  margin: 0.5rem 0 0;
  padding: 0;
  overflow-y: auto;
  list-style: none;
}

.ai-instruction-repositories label {
  display: inline-flex;
  align-items: center;
  gap: 0.6rem;
  margin: 0;
  font-size: 0.9rem;
  font-weight: 400;
  color: var(--color-text);
}
</style>
