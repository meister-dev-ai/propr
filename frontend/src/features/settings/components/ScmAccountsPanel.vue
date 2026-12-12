<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import { formatDateTime } from '@/components/usageDashboardFormatters'
import { formatProvider } from '@/features/provider-connections/utils/formatters'
import ScmAccountDialog from '@/features/settings/components/ScmAccountDialog.vue'
import {
  deletePersonalScmCredential,
  getPersonalScmCredentialOptions,
  listPersonalScmCredentials,
  verifyPersonalScmCredential,
  type PersonalScmCredential,
  type PersonalScmCredentialOptions,
} from '@/services/personalScmCredentialsService'

const credentials = ref<PersonalScmCredential[]>([])
const options = ref<PersonalScmCredentialOptions | null>(null)
const loading = ref(true)
const loaded = ref(false)
// The tokens with a verification or deletion in progress. Each token has its own entry, so the buttons of a token stay
// disabled while its request runs, also when the user starts a request on another token.
const busy = reactive(new Set<string>())
// A failed load offers a retry; a failed verification or deletion of one token does not replace that message.
const loadError = ref('')
const actionError = ref('')
const dialogOpen = ref(false)
const editing = ref<PersonalScmCredential | null>(null)
const deleting = ref<PersonalScmCredential | null>(null)

const permitted = computed(() => options.value?.personalTokensPermitted === true && options.value.targets.length > 0)

function scopeName(credential: PersonalScmCredential) {
  const target = options.value?.targets.find((candidate) =>
    candidate.provider === credential.provider && candidate.hostBaseUrl === credential.hostBaseUrl)
  return target?.scopes.find((scope) => scope.scopePath === credential.scopePath)?.displayName ?? credential.scopePath
}

function coverage(credential: PersonalScmCredential) {
  if (credential.repositorySelection === 'all') return 'Every repository'
  const count = credential.repositories.length
  return count === 1 ? credential.repositories[0]!.projectPath : `${count} selected repositories`
}

// The tokens and the hosts load independently. When only the hosts fail, the stored tokens stay listed, so the
// user can still delete a token.
async function load() {
  loading.value = true
  loadError.value = ''
  const [loadedOptions, loadedCredentials] = await Promise.allSettled([getPersonalScmCredentialOptions(), listPersonalScmCredentials()])
  if (loadedOptions.status === 'fulfilled') options.value = loadedOptions.value
  if (loadedCredentials.status === 'fulfilled') credentials.value = loadedCredentials.value
  const failure = [loadedCredentials, loadedOptions].find((result) => result.status === 'rejected')
  if (failure) {
    loadError.value = failure.reason instanceof Error ? failure.reason.message : 'Your source control accounts could not be loaded.'
  } else {
    loaded.value = true
  }
  loading.value = false
}

function openAdd() {
  editing.value = null
  dialogOpen.value = true
}

function openEdit(credential: PersonalScmCredential) {
  editing.value = credential
  dialogOpen.value = true
}

function onSaved(saved: PersonalScmCredential) {
  const index = credentials.value.findIndex((credential) => credential.id === saved.id)
  if (index >= 0) credentials.value.splice(index, 1, saved)
  else credentials.value.unshift(saved)
}

// A verification answers only for a token that is still listed, so an answer cannot bring back a deleted token.
async function verify(credential: PersonalScmCredential) {
  busy.add(credential.id)
  actionError.value = ''
  try {
    const verified = await verifyPersonalScmCredential(credential.id)
    const index = credentials.value.findIndex((candidate) => candidate.id === verified.id)
    if (index >= 0) credentials.value.splice(index, 1, verified)
  } catch (cause) {
    actionError.value = cause instanceof Error ? cause.message : 'The token could not be verified.'
  } finally {
    busy.delete(credential.id)
  }
}

async function confirmDelete() {
  const credential = deleting.value
  deleting.value = null
  if (!credential) return
  busy.add(credential.id)
  actionError.value = ''
  try {
    await deletePersonalScmCredential(credential.id)
    credentials.value = credentials.value.filter((candidate) => candidate.id !== credential.id)
  } catch (cause) {
    actionError.value = cause instanceof Error ? cause.message : 'The token could not be deleted.'
  } finally {
    busy.delete(credential.id)
  }
}

onMounted(load)
</script>

<template>
  <div class="scm-accounts">
    <div class="settings-page-header">
      <h2 class="view-title">Source control accounts</h2>
      <p class="settings-description">
        A personal access token lets ProPR act with your own account at a source control host. Store a token for each
        organization of your clients in which ProPR should act for you. ProPR keeps each token encrypted, checks which
        repositories the token reaches, and uses the token only on pull requests of your clients.
      </p>
    </div>

    <div class="section-card">
      <div class="section-card-header">
        <h3>Personal tokens</h3>
        <button
          v-if="permitted"
          type="button"
          class="btn-primary"
          data-testid="scm-accounts-add"
          :disabled="loading"
          @click="openAdd"
        >
          Add token
        </button>
      </div>
      <div class="section-card-body scm-accounts-body">
        <p v-if="loadError" class="error" role="alert" data-testid="scm-accounts-load-error">{{ loadError }}</p>
        <button v-if="loadError" type="button" class="btn-secondary" data-testid="scm-accounts-retry" :disabled="loading" @click="load">
          Retry loading accounts
        </button>
        <p v-if="actionError" class="error" role="alert" data-testid="scm-accounts-action-error">{{ actionError }}</p>
        <p v-if="loading" class="muted-hint" role="status">Loading accounts…</p>
        <p v-else-if="loaded && !permitted" class="muted-hint" data-testid="scm-accounts-not-permitted">
          You cannot store personal tokens: none of your clients connects to a source control host, or the organizations
          of your clients do not permit personal tokens.
        </p>
        <p v-else-if="loaded && !credentials.length" class="muted-hint" data-testid="scm-accounts-empty">
          You have not stored a token. ProPR acts with your own account only after you store a token.
        </p>

        <ul v-if="credentials.length" class="scm-accounts-list" data-testid="scm-accounts-list">
          <li v-for="credential in credentials" :key="credential.id" class="scm-account-row">
            <div class="scm-account-main">
              <strong>{{ credential.displayName }}</strong>
              <span class="muted-hint">
                {{ formatProvider(credential.provider) }} · {{ credential.hostBaseUrl }} · {{ scopeName(credential) }}
              </span>
              <span class="muted-hint">Account {{ credential.accountLogin }} · {{ coverage(credential) }}</span>
              <span v-if="credential.lastVerificationError" class="error" data-testid="scm-account-error">
                {{ credential.lastVerificationError }}
              </span>
              <span v-else-if="credential.lastVerifiedAt" class="muted-hint">Verified {{ formatDateTime(credential.lastVerifiedAt) }}</span>
            </div>
            <div class="scm-account-actions">
              <button type="button" class="btn-secondary" :disabled="busy.has(credential.id)" @click="verify(credential)">Verify</button>
              <button type="button" class="btn-secondary" :disabled="busy.has(credential.id)" @click="openEdit(credential)">Change</button>
              <button type="button" class="btn-danger" :disabled="busy.has(credential.id)" @click="deleting = credential">Delete</button>
            </div>
          </li>
        </ul>
      </div>
    </div>

    <ScmAccountDialog
      v-model:is-open="dialogOpen"
      :targets="options?.targets ?? []"
      :credential="editing"
      @saved="onSaved"
    />
    <ConfirmDialog
      :open="deleting !== null"
      :message="`Delete the token ${deleting?.displayName ?? ''}? ProPR can no longer act with this account.`"
      @confirm="confirmDelete"
      @cancel="deleting = null"
    />
  </div>
</template>

<style scoped>
.settings-page-header {
  margin-bottom: 1.5rem;
}

.settings-description {
  color: var(--color-text-muted);
  margin: 0.5rem 0 0;
  max-width: 60rem;
}

.scm-accounts-body {
  display: flex;
  flex-direction: column;
  gap: 0.75rem;
}

.scm-accounts-body > p {
  margin: 0;
}

.scm-accounts-list {
  display: flex;
  flex-direction: column;
  gap: 0.75rem;
  margin: 0;
  padding: 0;
  list-style: none;
}

.scm-account-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 1rem;
  padding-bottom: 0.75rem;
  border-bottom: 1px solid var(--color-border);
}

.scm-account-row:last-child {
  border-bottom: none;
  padding-bottom: 0;
}

.scm-account-main {
  display: flex;
  flex-direction: column;
  gap: 0.2rem;
}

.scm-account-actions {
  display: flex;
  gap: 0.5rem;
}
</style>
