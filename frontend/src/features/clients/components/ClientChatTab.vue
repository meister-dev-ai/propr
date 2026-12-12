<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
  <section class="section-card client-chat-tab" data-testid="chat-scope">
    <div class="section-card-header">
      <div>
        <h3>Chat scope</h3>
        <p class="chat-scope-subtitle">
          Choose what a chat in this client reads: the SCM scopes and repositories, and the ProCursor sources. The chat
          reads only pull requests and repositories that the pull request list of the client covers. Select the chat
          models under AI Providers → Chat models.
        </p>
      </div>
    </div>

    <div class="section-card-body">
      <ChatUnlicensedNotice v-if="store.unlicensedMessage.value" :message="store.unlicensedMessage.value" />

      <p v-if="settings && store.loadError.value" class="chat-scope-refresh-error" role="alert" data-testid="chat-scope-refresh-error">
        <span>{{ store.loadError.value }} The page shows the chat scope of an earlier read, which can be out of date.</span>
        <button type="button" class="btn-secondary btn-sm" data-testid="chat-scope-reread" @click="store.refresh()">Read again</button>
      </p>

      <p v-if="!settings && store.status.value !== 'error'" class="muted">Loading the chat scope…</p>

      <p v-else-if="!settings" class="chat-scope-load-error" data-testid="chat-scope-load-error">
        <span class="error">{{ store.loadError.value }}</span>
        <button type="button" class="btn-secondary btn-sm" data-testid="chat-scope-retry" @click="store.load()">Try again</button>
      </p>

      <p v-else-if="!settings.chatAllowed" class="muted" data-testid="chat-scope-disabled">
        The tenant of this client does not allow chat. A tenant administrator allows it in the Compliance section of the
        tenant settings. ProPR keeps the chat scope of the client until then.
      </p>

      <template v-else>
        <div v-if="removalItems.length > 0" class="chat-scope-removals" role="note" data-testid="chat-scope-removals">
          <p>
            <i class="fi fi-rr-info" aria-hidden="true"></i>
            A save of the chat scope or of the chat models removes these entries from the stored chat scope.
          </p>
          <ul>
            <li v-for="item in removalItems" :key="item" data-testid="chat-scope-removal">{{ item }}</li>
          </ul>
        </div>

        <div class="chat-scope-part" data-testid="chat-scope-scm">
          <h4 class="field-section-label">SCM scopes</h4>
          <div class="chat-scope-choices" role="radiogroup" aria-label="SCM scopes">
            <label class="chat-scope-radio">
              <input
                type="radio"
                :name="`chat-scm-mode-${clientId}`"
                :checked="draft.scmScopeMode === 'all'"
                :disabled="locked"
                :title="lockTitle"
                data-testid="chat-scm-mode-all"
                @change="setScmMode('all')"
              />
              <span>Every enabled scope of the client's SCM connections</span>
            </label>
            <label class="chat-scope-radio">
              <input
                type="radio"
                :name="`chat-scm-mode-${clientId}`"
                :checked="draft.scmScopeMode === 'selected'"
                :disabled="locked"
                :title="lockTitle"
                data-testid="chat-scm-mode-selected"
                @change="setScmMode('selected')"
              />
              <span>Selected scopes</span>
            </label>
          </div>

          <div v-if="draft.scmScopeMode === 'selected'" class="chat-scope-candidates">
            <p v-if="scopeGroups.length === 0" class="muted" data-testid="chat-scope-no-candidates">
              This client has no enabled scope on an active SCM connection. Add a scope under SCM Providers.
            </p>
            <div v-for="group in scopeGroups" :key="group.connectionId" class="chat-scope-connection">
              <h5 class="chat-scope-connection-name">
                {{ group.connectionName }}
                <span class="chip chip-sm chip-muted">{{ group.providerName }}</span>
              </h5>
              <div
                v-for="candidate in group.scopes"
                :key="candidate.scopeId ?? ''"
                class="chat-scope-entry"
                data-testid="chat-scope-entry"
                :data-scope-name="candidate.displayName"
              >
                <label class="chat-scope-check">
                  <input
                    type="checkbox"
                    :checked="isScopeSelected(candidate)"
                    :disabled="locked"
                    :title="lockTitle"
                    data-testid="chat-scope-select"
                    @change="toggleScope(candidate, ($event.target as HTMLInputElement).checked)"
                  />
                  <span class="chat-scope-name">{{ candidate.displayName }}</span>
                  <span class="chat-scope-path">{{ candidate.scopePath }}</span>
                </label>

                <div
                  v-if="isScopeSelected(candidate) && isOrganizationScope(candidate)"
                  class="chat-scope-repositories"
                  data-testid="chat-scope-repositories"
                >
                  <p v-if="(candidate.repositories ?? []).length === 0" class="muted chat-scope-note">
                    The pull request list covers no repository in this scope yet. The chat reads every repository that the
                    list covers in this scope.
                  </p>
                  <template v-else>
                    <p class="muted chat-scope-note">
                      Select repositories to limit the chat to them. Without a selection, the chat reads every repository
                      that the pull request list covers in this scope.
                    </p>
                    <input
                      v-if="(candidate.repositories ?? []).length > REPOSITORY_FILTER_THRESHOLD"
                      v-model="repositoryFilters[candidate.scopeId ?? '']"
                      type="search"
                      class="form-input-sm chat-scope-filter"
                      placeholder="Filter repositories"
                      :aria-label="`Filter the repositories of ${candidate.displayName}`"
                      data-testid="chat-repository-filter"
                    />
                    <ul class="chat-scope-repository-list">
                      <li v-for="repository in visibleRepositories(candidate)" :key="repository.repositoryId ?? ''">
                        <label class="chat-scope-check">
                          <input
                            type="checkbox"
                            :checked="isRepositorySelected(candidate, repository)"
                            :disabled="locked"
                            :title="lockTitle"
                            data-testid="chat-repository-select"
                            :data-repository="repository.displayPath"
                            @change="toggleRepository(candidate, repository, ($event.target as HTMLInputElement).checked)"
                          />
                          <span>{{ repository.displayPath || repository.repositoryId }}</span>
                        </label>
                      </li>
                    </ul>
                  </template>
                </div>
              </div>
            </div>
          </div>
        </div>

        <div v-if="settings.proCursorAvailable" class="chat-scope-part" data-testid="chat-scope-procursor">
          <h4 class="field-section-label">ProCursor sources</h4>
          <div class="chat-scope-choices" role="radiogroup" aria-label="ProCursor sources">
            <label v-for="choice in sourceChoices" :key="choice.value" class="chat-scope-radio">
              <input
                type="radio"
                :name="`chat-source-mode-${clientId}`"
                :checked="draft.proCursorSourceMode === choice.value"
                :disabled="locked"
                :title="lockTitle"
                :data-testid="`chat-source-mode-${choice.value}`"
                @change="setSourceMode(choice.value)"
              />
              <span>{{ choice.label }}</span>
            </label>
          </div>

          <div v-if="draft.proCursorSourceMode === 'selected'" class="chat-scope-candidates">
            <p v-if="sources.length === 0" class="muted" data-testid="chat-source-no-candidates">
              This client has no ProCursor source. Add one under ProCursor.
            </p>
            <label v-for="source in sources" :key="source.sourceId ?? ''" class="chat-scope-check chat-scope-source">
              <input
                type="checkbox"
                :checked="draft.proCursorSourceIds.includes(source.sourceId ?? '')"
                :disabled="locked"
                :title="lockTitle"
                data-testid="chat-source-select"
                :data-source-name="source.displayName"
                @change="toggleSource(source.sourceId ?? '', ($event.target as HTMLInputElement).checked)"
              />
              <span class="chat-scope-name">{{ source.displayName }}</span>
              <span class="chip chip-sm chip-muted">{{ formatSourceKind(source.sourceKind) }}</span>
            </label>
          </div>
        </div>

        <p v-if="scopeEmpty" class="chat-scope-warning" role="note" data-testid="chat-scope-empty">
          <i class="fi fi-rr-triangle-warning" aria-hidden="true"></i>
          The chat scope contains no SCM scope and no ProCursor source, so the users of this client cannot chat.
        </p>

        <div class="chat-scope-actions">
          <button
            type="button"
            class="btn-primary btn-sm"
            data-testid="chat-scope-save"
            :disabled="locked || store.reading.value || !store.scopeChanged.value"
            :title="lockTitle"
            @click="store.save('scope')"
          >
            {{ store.saving.value === 'scope' ? 'Saving…' : 'Save chat scope' }}
          </button>
          <button
            v-if="edited && !store.unlicensedMessage.value"
            type="button"
            class="btn-secondary btn-sm"
            data-testid="chat-scope-discard"
            :disabled="locked"
            @click="store.discard('scope')"
          >
            Discard changes
          </button>
          <span v-if="store.saved.scope" class="muted" role="status" data-testid="chat-scope-saved">{{ store.saved.scope }}</span>
        </div>
        <p v-if="store.errors.scope" class="error" role="alert" data-testid="chat-scope-error">{{ store.errors.scope }}</p>
      </template>
    </div>
  </section>
</template>

<script setup lang="ts">
import { computed, inject, reactive, watch } from 'vue'
import ChatUnlicensedNotice from '@/features/chat/components/ChatUnlicensedNotice.vue'
import {
  isOrganizationScope,
  repositoryKey,
  sameRepository,
  scopeDraftsEqual,
  scopeListText,
  storedScopeDraft,
  type ChatScopeDraft,
} from '@/features/chat/clientChatSettingsDraft'
import { ClientChatSettingsKey, createClientChatSettings } from '@/features/chat/useClientChatSettings'
import { formatSourceKind } from '@/features/clients/components/clientProCursorFormatters'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import type {
  ChatProCursorSourceMode,
  ChatRepository,
  ChatScmScopeMode,
  ChatScopeCandidate,
} from '@/services/chatSettingsService'

const props = withDefaults(defineProps<{
  clientId: string
  // Whether the tab is on screen. The settings are read each time it becomes visible.
  active?: boolean
}>(), { active: true })

// A scope with more repositories than this offers a filter above its list.
const REPOSITORY_FILTER_THRESHOLD = 8

// The client page shares one store between this tab and the Chat models section, because ProPR replaces the chat models
// and the chat scope together. Mounted on its own, the tab keeps a store of its own.
const store = inject(ClientChatSettingsKey, null) ?? createClientChatSettings(() => props.clientId)
const settings = computed(() => store.settings.value)
const draft = computed(() => store.scopeDraft.value)
const sources = computed(() => settings.value?.proCursorSources ?? [])
const locked = computed(() => !!store.saving.value || !!store.unlicensedMessage.value)
const lockTitle = computed(() => store.unlicensedMessage.value ?? undefined)
const repositoryFilters = reactive<Record<string, string>>({})

const sourceChoices: Array<{ value: ChatProCursorSourceMode; label: string }> = [
  { value: 'all', label: 'Every ProCursor source of the client' },
  { value: 'selected', label: 'Selected sources' },
  { value: 'none', label: 'No ProCursor source' },
]

watch(() => props.active, (active) => {
  if (active) void store.refresh()
}, { immediate: true })

// The discard button shows only for an edit. A reduction of the stored scope counts as a change for the save, but a
// discard returns to the reduced scope, so it cannot undo the reduction.
const edited = computed(() => !scopeDraftsEqual(draft.value, storedScopeDraft(settings.value)))

// Everything that a save removes from the stored scope is named before the save. A scope whose listed repositories all
// left the index stays named until the administrator selects it again.
const removalItems = computed(() => {
  const removals = store.removals.value
  const items: string[] = []
  for (const candidate of removals.scopesWithoutRepositories) {
    if (draft.value.scmScopes.some((entry) => entry.scopeId === candidate.scopeId)) continue
    items.push(`${scopeName(candidate)}: the pull request list covers none of the repositories that limited it. Select it again to give the chat every repository of the scope or to choose other repositories.`)
  }
  for (const { scope, repository } of removals.repositories) {
    items.push(`The repository ${repository.displayPath || repository.repositoryId} in ${scopeListText([scope])}: the pull request list no longer covers it.`)
  }
  if (removals.unavailableScopes > 0) {
    items.push(removals.unavailableScopes === 1
      ? '1 scope that is no longer an enabled scope of an active SCM connection.'
      : `${removals.unavailableScopes} scopes that are no longer enabled scopes of an active SCM connection.`)
  }
  if (removals.sources > 0) {
    const one = removals.sources === 1
    items.push(removals.withoutProCursor
      ? `${one ? 'The selected ProCursor source' : `The ${removals.sources} selected ProCursor sources`}: ProPR runs without ProCursor, so this tab cannot show the sources or check that they are still enabled.`
      : `${one ? '1 ProCursor source that is' : `${removals.sources} ProCursor sources that are`} no longer enabled.`)
  }
  return items
})

function scopeName(candidate: ChatScopeCandidate): string {
  const text = scopeListText([candidate])
  return `${text.charAt(0).toUpperCase()}${text.slice(1)}`
}

// The scopes grouped by their SCM connection, in the order of the settings.
const scopeGroups = computed(() => {
  const groups: Array<{ connectionId: string; connectionName: string; providerName: string; scopes: ChatScopeCandidate[] }> = []
  for (const candidate of settings.value?.scopeCandidates ?? []) {
    const connectionId = candidate.connectionId ?? ''
    let group = groups.find((entry) => entry.connectionId === connectionId)
    if (!group) {
      group = {
        connectionId,
        connectionName: candidate.connectionDisplayName ?? 'SCM connection',
        providerName: candidate.provider ? providerLabel(candidate.provider) : '',
        scopes: [],
      }
      groups.push(group)
    }

    group.scopes.push(candidate)
  }

  return groups
})

// The availability answers scope_empty for a scope without an SCM scope and without a ProCursor source, so the tab says
// so before the save.
const scopeEmpty = computed(() => {
  const current = draft.value
  const candidates = settings.value?.scopeCandidates ?? []
  const noScm = current.scmScopeMode === 'all' ? candidates.length === 0 : current.scmScopes.length === 0
  const noSource = !settings.value?.proCursorAvailable
    || current.proCursorSourceMode === 'none'
    || (current.proCursorSourceMode === 'all' ? sources.value.length === 0 : current.proCursorSourceIds.length === 0)
  return noScm && noSource
})

function update(change: (current: ChatScopeDraft) => ChatScopeDraft): void {
  store.saved.scope = ''
  store.scopeDraft.value = change(store.scopeDraft.value)
}

function setScmMode(mode: ChatScmScopeMode): void {
  update((current) => ({ ...current, scmScopeMode: mode }))
}

function setSourceMode(mode: ChatProCursorSourceMode): void {
  update((current) => ({ ...current, proCursorSourceMode: mode }))
}

function entryOf(candidate: ChatScopeCandidate) {
  return draft.value.scmScopes.find((entry) => entry.scopeId === candidate.scopeId)
}

function isScopeSelected(candidate: ChatScopeCandidate): boolean {
  return !!entryOf(candidate)
}

function toggleScope(candidate: ChatScopeCandidate, checked: boolean): void {
  const scopeId = candidate.scopeId
  if (!scopeId) return
  update((current) => ({
    ...current,
    scmScopes: checked
      ? [...current.scmScopes.filter((entry) => entry.scopeId !== scopeId), { scopeId, repositories: [] }]
      : current.scmScopes.filter((entry) => entry.scopeId !== scopeId),
  }))
}

function isRepositorySelected(candidate: ChatScopeCandidate, repository: ChatRepository): boolean {
  const key = repositoryKey(repository)
  return entryOf(candidate)?.repositories.some((listed) => sameRepository(listed, key)) === true
}

function toggleRepository(candidate: ChatScopeCandidate, repository: ChatRepository, checked: boolean): void {
  const key = repositoryKey(repository)
  update((current) => ({
    ...current,
    scmScopes: current.scmScopes.map((entry) => {
      if (entry.scopeId !== candidate.scopeId) return entry
      const others = entry.repositories.filter((listed) => !sameRepository(listed, key))
      return { ...entry, repositories: checked ? [...others, key] : others }
    }),
  }))
}

function visibleRepositories(candidate: ChatScopeCandidate): ChatRepository[] {
  const filter = (repositoryFilters[candidate.scopeId ?? ''] ?? '').trim().toLowerCase()
  const repositories = candidate.repositories ?? []
  // A selected repository stays in the list while a filter hides the others, so the filter never hides a selection.
  return filter
    ? repositories.filter((repository) =>
      (repository.displayPath ?? repository.repositoryId ?? '').toLowerCase().includes(filter)
      || isRepositorySelected(candidate, repository))
    : repositories
}

function toggleSource(sourceId: string, checked: boolean): void {
  if (!sourceId) return
  update((current) => ({
    ...current,
    proCursorSourceIds: checked
      ? [...current.proCursorSourceIds.filter((id) => id !== sourceId), sourceId]
      : current.proCursorSourceIds.filter((id) => id !== sourceId),
  }))
}
</script>

<style scoped>
.chat-scope-subtitle {
  margin: 0.35rem 0 0;
  max-width: 56rem;
  font-size: 0.85rem;
  color: var(--color-text-muted);
}

.chat-scope-part + .chat-scope-part {
  margin-top: 1.5rem;
}

.chat-scope-part h4 {
  margin: 0 0 0.4rem;
}

.chat-scope-choices {
  display: grid;
  gap: 0.4rem;
}

.chat-scope-radio,
.chat-scope-check {
  display: inline-flex;
  align-items: center;
  gap: 0.6rem;
  margin: 0;
  font-size: 0.9rem;
  font-weight: 400;
  color: var(--color-text);
}

.chat-scope-candidates {
  display: grid;
  gap: 0.75rem;
  margin: 0.75rem 0 0 1.6rem;
}

.chat-scope-connection {
  display: grid;
  gap: 0.5rem;
}

.chat-scope-connection-name {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  margin: 0;
  font-size: 0.85rem;
  font-weight: 600;
}

.chat-scope-entry {
  display: grid;
  gap: 0.4rem;
}

.chat-scope-name {
  font-weight: 500;
}

.chat-scope-path {
  font-size: 0.8rem;
  color: var(--color-text-muted);
}

.chat-scope-repositories {
  display: grid;
  gap: 0.4rem;
  margin-left: 1.6rem;
}

.chat-scope-note {
  margin: 0;
  font-size: 0.85rem;
}

.chat-scope-filter {
  max-width: 20rem;
}

.chat-scope-repository-list {
  display: grid;
  gap: 0.3rem;
  max-height: 16rem;
  margin: 0;
  padding: 0;
  overflow-y: auto;
  list-style: none;
}

.chat-scope-source {
  display: flex;
}

.chat-scope-removals {
  margin: 0 0 1.25rem;
  font-size: 0.85rem;
  color: var(--color-warning);
}

.chat-scope-removals p {
  display: flex;
  align-items: baseline;
  gap: 0.4rem;
  margin: 0;
}

.chat-scope-removals ul {
  margin: 0.35rem 0 0;
  padding-left: 2.2rem;
}

.chat-scope-refresh-error {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem 0.75rem;
  margin: 0 0 1rem;
  font-size: 0.85rem;
  color: var(--color-danger);
}

.chat-scope-warning {
  display: flex;
  align-items: baseline;
  gap: 0.4rem;
  margin: 1.25rem 0 0;
  font-size: 0.85rem;
  color: var(--color-warning);
}

.chat-scope-actions {
  display: flex;
  align-items: center;
  gap: 0.75rem;
  margin-top: 1.25rem;
}

.chat-scope-load-error {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.chat-scope-load-error .error {
  margin: 0;
}
</style>
