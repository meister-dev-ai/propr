<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
  <div class="pr-list-picker">
    <p class="muted-hint">
      Only the repositories selected here appear in the pull request list. Without a selection, the pull request list
      shows no pull request of this connection. ProPR reads the pull requests of the selected repositories when someone
      opens the list.
    </p>

    <div class="provider-detail-panel">
      <div class="provider-detail-panel-header">
        <h4>Selected repositories</h4>
        <span class="chip chip-muted chip-sm" data-testid="pr-list-selected-count">
          {{ selected.length }} repositor{{ selected.length === 1 ? 'y' : 'ies' }}
        </span>
      </div>
      <div v-if="loading" class="loading-state compact-loading-state"><span>Loading the selection…</span></div>
      <p v-else-if="loadError" class="error">{{ loadError }}</p>
      <div v-else-if="selected.length === 0" class="filters-empty-hint" data-testid="pr-list-empty">
        No repository is selected. The pull request list shows nothing from this connection.
      </div>
      <ul v-else class="provider-detail-list">
        <li v-for="repository in selected" :key="repository.id" class="provider-detail-item" data-testid="pr-list-selected">
          <div>
            <strong>{{ repository.displayPath }}</strong>
            <p v-if="scopeName(repository.scopeId)">{{ scopeName(repository.scopeId) }}</p>
          </div>
          <button class="btn-danger btn-sm" :disabled="saving" @click="remove(repository.id)">Remove</button>
        </li>
      </ul>
    </div>

    <div class="provider-detail-panel">
      <div class="provider-detail-panel-header">
        <h4>Add or change repositories</h4>
      </div>
      <p v-if="enabledScopes.length === 0" class="muted-hint" data-testid="pr-list-no-scopes">
        This connection has no enabled scope. Add or enable a scope on the Scopes page first.
      </p>
      <template v-else>
        <div class="provider-form-grid provider-form-grid-tight">
          <div class="form-field">
            <label>Scope
              <select v-model="scopeId" data-testid="pr-list-scope" @change="scopeChanged">
                <option value="" disabled>Select a scope</option>
                <option v-for="scope in enabledScopes" :key="scope.id" :value="scope.id">{{ scope.displayName }}</option>
              </select>
            </label>
          </div>
          <div v-if="needsProject" class="form-field">
            <label>{{ projectLabel }}
              <select v-model="projectId" data-testid="pr-list-project" :disabled="projectsLoading" @change="loadOptions">
                <option value="" disabled>{{ projectsLoading ? 'Loading…' : `Select a ${projectLabel?.toLowerCase()}` }}</option>
                <option v-for="project in projects" :key="project.projectId ?? project.projectName ?? ''" :value="project.projectId">{{ project.projectName }}</option>
              </select>
            </label>
          </div>
        </div>

        <div v-if="optionsLoading" class="loading-state compact-loading-state"><span>Loading repositories…</span></div>
        <div v-else-if="optionsLoaded && options.length === 0" class="filters-empty-hint">The connection reaches no repository here.</div>
        <ul v-else-if="options.length > 0" class="pr-list-options" data-testid="pr-list-options">
          <li v-for="option in options" :key="option.repositoryId ?? ''">
            <label class="toggle-checkbox">
              <input v-model="checked" type="checkbox" :value="option.repositoryId" />
              <span>{{ option.displayPath }}</span>
            </label>
          </li>
        </ul>
        <p v-if="error" class="error">{{ error }}</p>
        <div v-if="optionsLoaded && options.length > 0" class="form-actions">
          <button class="btn-primary btn-sm" data-testid="pr-list-save" :disabled="saving" @click="save">Save selection</button>
        </div>
      </template>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { ClientScmScopeDto } from '@/services/providerConnectionsService'
import {
  getPullRequestListSelection,
  listPullRequestListOptions,
  listPullRequestListProjects,
  removePullRequestListRepository,
  savePullRequestListRepositories,
  type PullRequestListProject,
  type PullRequestListRepository,
  type PullRequestListRepositoryOption,
} from '@/services/pullRequestListService'

const props = defineProps<{
  clientId: string
  connectionId: string
  scopes: ClientScmScopeDto[]
}>()

const selected = ref<PullRequestListRepository[]>([])
const projectLabel = ref<string | null>(null)
const loading = ref(false)
const loadError = ref('')
const scopeId = ref('')
const projectId = ref('')
const projects = ref<PullRequestListProject[]>([])
const projectsLoading = ref(false)
const options = ref<PullRequestListRepositoryOption[]>([])
const optionsLoading = ref(false)
const optionsLoaded = ref(false)
const checked = ref<string[]>([])
const saving = ref(false)
const error = ref('')

const enabledScopes = computed(() => props.scopes.filter((scope) => scope.isEnabled))
const currentScope = computed(() => enabledScopes.value.find((scope) => scope.id === scopeId.value))
// A provider with projects (Azure DevOps) lists the repositories of one project of an organization scope.
const needsProject = computed(() => projectLabel.value !== null && currentScope.value?.scopeType === 'organization')

function scopeName(id: string | undefined) {
  return props.scopes.find((scope) => scope.id === id)?.displayName ?? ''
}

function message(cause: unknown, fallback: string) {
  return cause instanceof Error ? cause.message : fallback
}

async function loadSelection() {
  if (!props.clientId || !props.connectionId) return
  loading.value = true
  loadError.value = ''
  try {
    const selection = await getPullRequestListSelection(props.clientId, props.connectionId)
    selected.value = selection.repositories ?? []
    projectLabel.value = selection.projectLabel ?? null
  } catch (cause) {
    loadError.value = message(cause, 'The selected repositories could not be loaded.')
  } finally {
    loading.value = false
  }
}

function clearOptions() {
  options.value = []
  optionsLoaded.value = false
  checked.value = []
  error.value = ''
}

async function scopeChanged() {
  projectId.value = ''
  projects.value = []
  clearOptions()
  if (!scopeId.value) return
  if (!needsProject.value) {
    await loadOptions()
    return
  }
  projectsLoading.value = true
  try {
    projects.value = await listPullRequestListProjects(props.clientId, props.connectionId, scopeId.value)
  } catch (cause) {
    error.value = message(cause, 'The projects could not be loaded.')
  } finally {
    projectsLoading.value = false
  }
}

async function loadOptions() {
  clearOptions()
  if (!scopeId.value || (needsProject.value && !projectId.value)) return
  optionsLoading.value = true
  try {
    options.value = await listPullRequestListOptions(
      props.clientId, props.connectionId, scopeId.value, needsProject.value ? projectId.value : undefined)
    checked.value = options.value.filter((option) => option.isSelected).map((option) => option.repositoryId ?? '')
    optionsLoaded.value = true
  } catch (cause) {
    error.value = message(cause, 'The repositories could not be loaded.')
  } finally {
    optionsLoading.value = false
  }
}

async function save() {
  saving.value = true
  error.value = ''
  try {
    selected.value = await savePullRequestListRepositories(
      props.clientId, props.connectionId, scopeId.value, needsProject.value ? projectId.value : undefined, checked.value)
  } catch (cause) {
    error.value = message(cause, 'The selection could not be saved.')
  } finally {
    saving.value = false
  }
}

async function remove(selectionId: string | undefined) {
  if (!selectionId) return
  saving.value = true
  error.value = ''
  try {
    await removePullRequestListRepository(props.clientId, props.connectionId, selectionId)
    const removed = selected.value.find((repository) => repository.id === selectionId)
    selected.value = selected.value.filter((repository) => repository.id !== selectionId)
    if (removed && removed.scopeId === scopeId.value) {
      checked.value = checked.value.filter((id) => id !== removed.repositoryId)
    }
  } catch (cause) {
    loadError.value = message(cause, 'The repository could not be removed.')
  } finally {
    saving.value = false
  }
}

watch(() => [props.clientId, props.connectionId], () => {
  scopeId.value = ''
  projectId.value = ''
  projects.value = []
  clearOptions()
  void loadSelection()
}, { immediate: true })
</script>

<style scoped>
.pr-list-picker {
  display: grid;
  gap: 1rem;
}

.provider-detail-panel {
  border: 1px solid var(--color-border);
  border-radius: var(--radius-xl);
  padding: 1rem;
  background: var(--color-surface);
}

.provider-detail-panel-header,
.provider-detail-item {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  gap: 0.75rem;
}

.provider-detail-panel-header h4,
.provider-detail-item strong {
  margin: 0;
}

.provider-detail-item p,
.muted-hint {
  margin: 0.25rem 0 0;
}

.provider-form-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
  gap: 0.85rem;
}

.provider-form-grid-tight {
  margin-top: 0.75rem;
}

.provider-detail-list,
.pr-list-options {
  list-style: none;
  padding: 0;
  margin: 1rem 0 0;
  display: grid;
  gap: 0.65rem;
}

.pr-list-options {
  max-height: 22rem;
  overflow-y: auto;
  gap: 0.35rem;
}

.provider-detail-item {
  padding: 0.8rem 0.9rem;
  border-radius: var(--radius-xl);
  background: var(--color-bg);
  border: 1px solid var(--color-border);
}

.toggle-checkbox {
  display: inline-flex;
  align-items: center;
  gap: 0.6rem;
}
</style>
