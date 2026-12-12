<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import ModalDialog from '@/components/dialogs/ModalDialog.vue'
import { formatProvider } from '@/features/provider-connections/utils/formatters'
import {
  checkPersonalScmToken,
  createPersonalScmCredential,
  listPersonalScmCredentialRepositories,
  updatePersonalScmCredential,
  type PersonalScmCredential,
  type PersonalScmRepository,
  type PersonalScmRepositorySelection,
  type PersonalScmTarget,
} from '@/services/personalScmCredentialsService'

const props = defineProps<{
  isOpen: boolean
  targets: PersonalScmTarget[]
  credential: PersonalScmCredential | null
}>()

const emit = defineEmits<{
  (e: 'update:isOpen', value: boolean): void
  (e: 'saved', credential: PersonalScmCredential): void
}>()

const hostKey = ref('')
const scopePath = ref('')
const displayName = ref('')
const token = ref('')
const selection = ref<PersonalScmRepositorySelection>('all')
const selectedIds = ref<string[]>([])
const repositories = ref<PersonalScmRepository[]>([])
const accountLogin = ref('')
const repositoryFilter = ref('')
const checking = ref(false)
const saving = ref(false)
const error = ref('')

const isEdit = computed(() => props.credential !== null)
const title = computed(() => (isEdit.value ? 'Change source control token' : 'Add source control token'))

function keyOf(target: { provider: string; hostBaseUrl: string }) {
  return `${target.provider}|${target.hostBaseUrl}`
}

const selectedTarget = computed(() => props.targets.find((target) => keyOf(target) === hostKey.value) ?? null)
const scopes = computed(() => selectedTarget.value?.scopes ?? [])
const filteredRepositories = computed(() => {
  const filter = repositoryFilter.value.trim().toLowerCase()
  return filter ? repositories.value.filter((repository) => repository.projectPath.toLowerCase().includes(filter)) : repositories.value
})
const canCheck = computed(() => (isEdit.value ? true : Boolean(selectedTarget.value && scopePath.value && token.value.trim())))
const canSave = computed(() =>
  Boolean(displayName.value.trim()) &&
  (isEdit.value || (selectedTarget.value && scopePath.value && token.value.trim())) &&
  (selection.value === 'all' || selectedIds.value.length > 0) &&
  !saving.value,
)

// Each check is numbered. A check answers for the host, organization and token it was sent with, so an answer that
// arrives after one of them changed is dropped.
let latestCheck = 0
let resetting = false
// Each opening of the dialog starts a new session. A save that completes after the dialog was closed and opened again
// still reports the saved token, but it does not close the new session or change its input.
let session = 0

watch(() => props.isOpen, (open) => {
  if (open) reset()
})

watch(hostKey, () => {
  if (!isEdit.value && !scopes.value.some((scope) => scope.scopePath === scopePath.value)) {
    scopePath.value = scopes.value.length === 1 ? scopes.value[0]!.scopePath : ''
  }
})

// The account and the repositories of a check belong to the host, organization and token it was sent with. When one
// of them changes, the dialog drops the result and a new check is needed before repositories can be selected. A new
// token keeps the selection of a stored token, because the server checks it against the new token on save.
watch([hostKey, scopePath, token], () => {
  if (resetting) return
  latestCheck++
  checking.value = false
  accountLogin.value = ''
  repositories.value = []
  if (!isEdit.value) selectedIds.value = []
}, { flush: 'sync' })

function reset() {
  session++
  resetting = true
  try {
    resetFields()
  } finally {
    resetting = false
  }
}

function resetFields() {
  latestCheck++
  checking.value = false
  saving.value = false
  error.value = ''
  token.value = ''
  repositoryFilter.value = ''
  repositories.value = []
  accountLogin.value = ''
  const credential = props.credential
  if (credential) {
    hostKey.value = keyOf(credential)
    scopePath.value = credential.scopePath
    displayName.value = credential.displayName
    selection.value = credential.repositorySelection
    selectedIds.value = credential.repositories.map((repository) => repository.externalRepositoryId)
    accountLogin.value = credential.accountLogin
    if (credential.repositorySelection === 'selected') {
      repositories.value = [...credential.repositories]
    }
  } else {
    hostKey.value = props.targets.length === 1 ? keyOf(props.targets[0]!) : ''
    scopePath.value = scopes.value.length === 1 ? scopes.value[0]!.scopePath : ''
    displayName.value = ''
    selection.value = 'all'
    selectedIds.value = []
  }
}

async function check() {
  const current = ++latestCheck
  checking.value = true
  error.value = ''
  try {
    const result = isEdit.value && !token.value.trim()
      ? await listPersonalScmCredentialRepositories(props.credential!.id)
      : await checkPersonalScmToken({
        provider: (props.credential ?? selectedTarget.value!).provider,
        hostBaseUrl: (props.credential ?? selectedTarget.value!).hostBaseUrl,
        scopePath: scopePath.value,
        token: token.value.trim(),
      })
    if (current !== latestCheck) return
    accountLogin.value = result.accountLogin
    repositories.value = result.repositories
    const reachable = new Set(result.repositories.map((repository) => repository.externalRepositoryId))
    selectedIds.value = selectedIds.value.filter((id) => reachable.has(id))
  } catch (cause) {
    if (current !== latestCheck) return
    error.value = cause instanceof Error ? cause.message : 'The token could not be checked.'
  } finally {
    if (current === latestCheck) checking.value = false
  }
}

async function save() {
  const current = session
  saving.value = true
  error.value = ''
  try {
    const repositoryIds = selection.value === 'selected' ? selectedIds.value : []
    const saved = isEdit.value
      ? await updatePersonalScmCredential(props.credential!.id, {
        displayName: displayName.value.trim(),
        repositorySelection: selection.value,
        repositoryIds,
        token: token.value.trim() || null,
      })
      : await createPersonalScmCredential({
        provider: selectedTarget.value!.provider,
        hostBaseUrl: selectedTarget.value!.hostBaseUrl,
        scopePath: scopePath.value,
        displayName: displayName.value.trim(),
        token: token.value.trim(),
        repositorySelection: selection.value,
        repositoryIds,
      })
    emit('saved', saved)
    if (current !== session) return
    token.value = ''
    emit('update:isOpen', false)
  } catch (cause) {
    if (current !== session) return
    error.value = cause instanceof Error ? cause.message : 'The token could not be saved.'
  } finally {
    if (current === session) saving.value = false
  }
}
</script>

<template>
  <ModalDialog :is-open="isOpen" :title="title" @update:is-open="emit('update:isOpen', $event)">
    <form class="scm-account-form" data-testid="scm-account-form" @submit.prevent="save">
      <div class="scm-account-grid">
        <div class="form-field">
          <label for="scm-account-host">Host</label>
          <select id="scm-account-host" v-model="hostKey" :disabled="isEdit" data-testid="scm-account-host">
            <option value="" disabled>Select a host</option>
            <option v-for="target in targets" :key="keyOf(target)" :value="keyOf(target)">
              {{ formatProvider(target.provider) }} · {{ target.hostBaseUrl }}
            </option>
            <option v-if="isEdit && credential && !selectedTarget" :value="keyOf(credential)">
              {{ formatProvider(credential.provider) }} · {{ credential.hostBaseUrl }}
            </option>
          </select>
        </div>
        <div class="form-field">
          <label for="scm-account-scope">Organization</label>
          <select id="scm-account-scope" v-model="scopePath" :disabled="isEdit || !selectedTarget" data-testid="scm-account-scope">
            <option value="" disabled>Select an organization</option>
            <option v-for="scope in scopes" :key="scope.scopePath" :value="scope.scopePath">{{ scope.displayName }}</option>
            <option v-if="isEdit && credential && !scopes.some((scope) => scope.scopePath === credential!.scopePath)" :value="credential.scopePath">
              {{ credential.scopePath }}
            </option>
          </select>
        </div>
        <div class="form-field">
          <label for="scm-account-label">Label</label>
          <input id="scm-account-label" v-model="displayName" type="text" maxlength="128" data-testid="scm-account-label" />
        </div>
        <div class="form-field">
          <label for="scm-account-token">{{ isEdit ? 'Replacement token' : 'Personal access token' }}</label>
          <input
            id="scm-account-token"
            v-model="token"
            type="password"
            autocomplete="off"
            data-testid="scm-account-token"
            :placeholder="isEdit ? 'Leave empty to keep the stored token' : ''"
          />
        </div>
      </div>

      <div class="scm-account-check">
        <button type="button" class="btn-secondary" :disabled="!canCheck || checking" data-testid="scm-account-check" @click="check">
          {{ checking ? 'Checking…' : isEdit && !token.trim() ? 'Load repositories' : 'Check token' }}
        </button>
        <span v-if="accountLogin" class="muted-hint" data-testid="scm-account-login">Account: <strong>{{ accountLogin }}</strong></span>
      </div>

      <fieldset class="scm-account-coverage">
        <legend>Repositories</legend>
        <label class="scm-account-radio">
          <input v-model="selection" type="radio" value="all" data-testid="scm-account-all" />
          Every repository of the organization
        </label>
        <label class="scm-account-radio">
          <input v-model="selection" type="radio" value="selected" data-testid="scm-account-selected" />
          Selected repositories
        </label>
        <template v-if="selection === 'selected'">
          <p v-if="!repositories.length" class="muted-hint">Check the token to list the repositories it reaches.</p>
          <template v-else>
            <input v-model="repositoryFilter" type="search" class="scm-account-filter" placeholder="Filter repositories" aria-label="Filter repositories" data-testid="scm-account-filter" />
            <ul class="scm-account-repositories" data-testid="scm-account-repositories">
              <li v-for="repository in filteredRepositories" :key="repository.externalRepositoryId">
                <label>
                  <input v-model="selectedIds" type="checkbox" :value="repository.externalRepositoryId" />
                  {{ repository.projectPath }}
                </label>
              </li>
            </ul>
          </template>
        </template>
      </fieldset>

      <p v-if="error" class="error" role="alert">{{ error }}</p>
    </form>
    <template #footer>
      <button type="button" class="btn-secondary" @click="emit('update:isOpen', false)">Cancel</button>
      <button type="button" class="btn-primary" :disabled="!canSave" data-testid="scm-account-save" @click="save">
        {{ saving ? 'Saving…' : 'Save' }}
      </button>
    </template>
  </ModalDialog>
</template>

<style scoped>
.scm-account-form {
  display: flex;
  flex-direction: column;
  gap: 1rem;
}

.scm-account-grid {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 0.75rem;
}

.scm-account-check {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.scm-account-coverage {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  border: 1px solid var(--color-border);
  border-radius: var(--radius-md);
  padding: 0.75rem 1rem;
}

.scm-account-radio {
  display: flex;
  align-items: center;
  gap: 0.5rem;
}

.scm-account-filter {
  max-width: 24rem;
}

.scm-account-repositories {
  max-height: 14rem;
  overflow-y: auto;
  margin: 0;
  padding: 0;
  list-style: none;
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
}

.scm-account-repositories label {
  display: flex;
  align-items: center;
  gap: 0.5rem;
}

@media (max-width: 760px) {
  .scm-account-grid {
    grid-template-columns: 1fr;
  }
}
</style>
