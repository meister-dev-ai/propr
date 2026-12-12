<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<script setup lang="ts">
/**
 * Whether members of this tenant may store personal source-control tokens, with which ProPR acts on the pull
 * requests of the tenant's clients under the members' own accounts.
 */

import { onMounted, ref, watch } from 'vue'

import { getTenant, updateTenant } from '@/services/tenantAdminService'

const props = defineProps<{ tenantId: string }>()

const enabled = ref(true)
const loading = ref(false)
// The form stays hidden until a read has succeeded, so a failed read cannot be saved over with the initial value.
const loaded = ref(false)
const saving = ref(false)
const errorMessage = ref('')
const savedMessage = ref('')

// Each read is numbered and only the newest one may write to the section, because the tenant detail route reuses
// this component across tenants.
let newestRead = 0

onMounted(load)
watch(() => props.tenantId, () => {
  savedMessage.value = ''
  void load()
})

async function load(): Promise<void> {
  const read = ++newestRead
  loading.value = true
  loaded.value = false
  errorMessage.value = ''
  try {
    const tenant = await getTenant(props.tenantId)
    if (read !== newestRead) return
    enabled.value = tenant.personalScmTokensEnabled !== false
    loaded.value = true
  } catch (error) {
    if (read !== newestRead) return
    errorMessage.value = error instanceof Error ? error.message : 'The setting for personal tokens could not be loaded.'
  } finally {
    if (read === newestRead) loading.value = false
  }
}

async function save(): Promise<void> {
  // The confirmation and the error belong to the tenant that was saved, so neither is shown once the route has
  // moved on to another tenant.
  const tenantId = props.tenantId
  saving.value = true
  errorMessage.value = ''
  savedMessage.value = ''
  try {
    await updateTenant(tenantId, { personalScmTokensEnabled: enabled.value })
    if (tenantId !== props.tenantId) return
    await load()
    if (tenantId === props.tenantId) savedMessage.value = 'Setting saved.'
  } catch (error) {
    if (tenantId !== props.tenantId) return
    errorMessage.value = error instanceof Error ? error.message : 'The setting for personal tokens could not be saved.'
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <section class="section-card" data-testid="tenant-personal-tokens">
    <div class="section-card-header">
      <div>
        <h2>Personal source control tokens</h2>
        <p class="section-subtitle">
          Members can store a personal access token in their settings, so that ProPR acts with their own account on the
          pull requests of this tenant's clients. When this setting is off, ProPR does not offer the hosts of this
          tenant's clients for personal tokens and does not act with tokens already stored.
        </p>
      </div>
    </div>
    <div class="section-card-body">
      <p v-if="errorMessage" class="error" data-testid="tenant-personal-tokens-error">{{ errorMessage }}</p>
      <p v-if="loading" class="muted-hint">Loading the setting…</p>
      <p v-else-if="!loaded" class="muted-hint">
        The setting was not read, so it is not shown and cannot be saved over.
        <button type="button" class="btn-secondary btn-sm" data-testid="tenant-personal-tokens-retry" @click="load">Try again</button>
      </p>
      <template v-else>
        <label class="personal-tokens-toggle">
          <input v-model="enabled" type="checkbox" :disabled="saving" data-testid="tenant-personal-tokens-enabled" @change="savedMessage = ''" />
          <span>Members may store personal tokens</span>
        </label>
        <div class="personal-tokens-actions">
          <button type="button" class="btn-primary btn-sm" :disabled="saving" data-testid="tenant-personal-tokens-save" @click="save">
            {{ saving ? 'Saving…' : 'Save' }}
          </button>
          <span v-if="savedMessage" class="muted" data-testid="tenant-personal-tokens-saved">{{ savedMessage }}</span>
        </div>
      </template>
    </div>
  </section>
</template>

<style scoped>
.personal-tokens-toggle {
  display: inline-flex;
  align-items: center;
  gap: 0.6rem;
  font-size: 0.9rem;
}

.personal-tokens-actions {
  display: flex;
  align-items: center;
  gap: 0.75rem;
  margin-block-start: 0.75rem;
}
</style>
