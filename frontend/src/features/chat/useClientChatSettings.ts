// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, reactive, ref, type ComputedRef, type InjectionKey, type Ref } from 'vue'
import { useChatLicense } from '@/features/chat/chatLicense'
import {
  defaultScopeDraft,
  modelDraftsEqual,
  modelsRequest,
  reduceScope,
  reduceStoredScope,
  scopeDraftsEqual,
  scopeRequest,
  storedModelDraft,
  storedScopeDraft,
  unreducedStoredScope,
  type ChatModelDraft,
  type ChatScopeDraft,
  type ChatScopeRemovals,
} from '@/features/chat/clientChatSettingsDraft'
import {
  ChatSettingsError,
  getChatSettings,
  replaceChatSettings,
  type ChatSettings,
} from '@/services/chatSettingsService'

/** The part of the chat settings that one section of the client page edits. */
export type ChatSettingsPart = 'models' | 'scope'

export interface ClientChatSettings {
  /** The settings as ProPR stored them at the last read or save, or null before the first successful read. */
  settings: Ref<ChatSettings | null>
  status: Ref<'idle' | 'loading' | 'loaded' | 'error'>
  loadError: Ref<string>
  modelDraft: Ref<ChatModelDraft[]>
  scopeDraft: Ref<ChatScopeDraft>
  /** The part whose save runs, or null. */
  saving: Ref<ChatSettingsPart | null>
  errors: Record<ChatSettingsPart, string>
  saved: Record<ChatSettingsPart, string>
  modelsChanged: ComputedRef<boolean>
  scopeChanged: ComputedRef<boolean>
  /** What a save of either part removes from the stored chat scope, because ProPR no longer accepts it. */
  removals: ComputedRef<ChatScopeRemovals>
  /** Whether a read runs. The saves wait for it, so a replacement never starts from the settings of an earlier read. */
  reading: ComputedRef<boolean>
  unlicensedMessage: ComputedRef<string | null>
  /**
   * Reads the settings again; a section calls it when it becomes visible. The connections, scopes and sources of the
   * client can change on the other tabs of the client page, so each visit reads the candidates again. A draft with
   * unsaved changes stays as it is, and a draft without changes takes the stored value of the new read.
   */
  refresh: () => Promise<void>
  load: () => Promise<void>
  save: (part: ChatSettingsPart) => Promise<void>
  /** Puts the stored value of the part back into its draft. */
  discard: (part: ChatSettingsPart) => void
}

export const ClientChatSettingsKey: InjectionKey<ClientChatSettings> = Symbol('clientChatSettings')

const SAVED_MESSAGES: Record<ChatSettingsPart, string> = {
  models: 'Chat models saved.',
  scope: 'Chat scope saved.',
}

/**
 * The chat settings of one client, shared by the Chat models section of the AI Providers tab and the Chat tab. ProPR
 * replaces the chat models and the chat scope with one request, so each section edits its own draft and sends it with
 * the stored value of the other part. After a save, the response becomes the stored value of both parts, so a later
 * save of the other section sends the models or the scope that the first save stored. A draft that the administrator
 * has not saved stays in its section when the other section saves.
 */
function offeredModels(draft: ChatModelDraft[], settings: ChatSettings): ChatModelDraft[] {
  const offered = new Set((settings.models ?? []).map((model) => model.configuredModelId))
  const models = draft.filter((model) => offered.has(model.configuredModelId))
  // ProPR needs exactly one default, so the first remaining model takes the place of a default that left.
  return models.length > 0 && !models.some((model) => model.isDefault)
    ? models.map((model, index) => ({ ...model, isDefault: index === 0 }))
    : models
}

// A draft with unsaved changes follows the same rule as the stored scope: a repository that the new read no longer lists
// leaves its scope, and a scope whose listed repositories all left the index leaves the draft, so that it never turns
// into a scope without a list, which covers every repository.
function offeredScope(draft: ChatScopeDraft, settings: ChatSettings): ChatScopeDraft {
  return reduceScope(draft, settings).draft
}

export function createClientChatSettings(clientId: () => string): ClientChatSettings {
  const license = useChatLicense()
  const settings = ref<ChatSettings | null>(null)
  const status = ref<'idle' | 'loading' | 'loaded' | 'error'>('idle')
  const loadError = ref('')
  const modelDraft = ref<ChatModelDraft[]>([])
  const scopeDraft = ref<ChatScopeDraft>(defaultScopeDraft())
  const saving = ref<ChatSettingsPart | null>(null)
  const errors = reactive<Record<ChatSettingsPart, string>>({ models: '', scope: '' })
  const saved = reactive<Record<ChatSettingsPart, string>>({ models: '', scope: '' })

  const modelsChanged = computed(() => !modelDraftsEqual(modelDraft.value, storedModelDraft(settings.value)))
  // The draft is compared with the stored scope as ProPR holds it, so a reduction of the stored scope counts as a change.
  const scopeChanged = computed(() => !scopeDraftsEqual(scopeDraft.value, unreducedStoredScope(settings.value)))
  const removals = computed(() => reduceStoredScope(settings.value).removals)
  const reading = computed(() => status.value === 'loading')

  // Each read is numbered, and only the newest one may write the state, so a slow first read cannot replace a later one.
  // A save takes a number as well, so a read that started before the save cannot replace its answer.
  let newestRead = 0
  let pending: Promise<void> | null = null

  async function load(): Promise<void> {
    const read = ++newestRead
    status.value = 'loading'
    loadError.value = ''
    try {
      const loaded = await getChatSettings(clientId())
      if (read !== newestRead) return
      // A draft with unsaved changes stays. It loses only the entries that the new read no longer offers, because the
      // section cannot show them and ProPR would refuse them.
      const modelsDirty = settings.value !== null && modelsChanged.value
      const scopeDirty = settings.value !== null && !scopeDraftsEqual(scopeDraft.value, storedScopeDraft(settings.value))
      settings.value = loaded
      modelDraft.value = modelsDirty ? offeredModels(modelDraft.value, loaded) : storedModelDraft(loaded)
      scopeDraft.value = scopeDirty ? offeredScope(scopeDraft.value, loaded) : storedScopeDraft(loaded)
      status.value = 'loaded'
    } catch (error) {
      if (read !== newestRead) return
      loadError.value = error instanceof Error && error.message ? error.message : 'The chat settings could not be loaded.'
      // Settings from an earlier read stay on screen; the error replaces the form only when no read has succeeded.
      status.value = settings.value ? 'loaded' : 'error'
    }
  }

  function refresh(): Promise<void> {
    if (!pending && !saving.value) {
      pending = load().finally(() => {
        pending = null
      })
    }

    return pending ?? Promise.resolve()
  }

  async function save(part: ChatSettingsPart): Promise<void> {
    if (saving.value || reading.value || !settings.value || license.unlicensedMessage.value) return
    saving.value = part
    errors[part] = ''
    saved.models = ''
    saved.scope = ''
    const stored = settings.value
    try {
      const answer = await replaceChatSettings(clientId(), {
        models: modelsRequest(part === 'models' ? modelDraft.value : storedModelDraft(stored)),
        scope: scopeRequest(part === 'scope' ? scopeDraft.value : storedScopeDraft(stored)),
      })
      newestRead++
      settings.value = answer
      if (part === 'models') modelDraft.value = storedModelDraft(answer)
      else scopeDraft.value = storedScopeDraft(answer)
      saved[part] = SAVED_MESSAGES[part]
    } catch (error) {
      if (error instanceof ChatSettingsError && error.unlicensedMessage) {
        license.refuse(error.unlicensedMessage)
      } else {
        errors[part] = error instanceof Error && error.message ? error.message : 'The chat settings could not be saved.'
      }
    } finally {
      saving.value = null
    }
  }

  function discard(part: ChatSettingsPart): void {
    errors[part] = ''
    saved[part] = ''
    if (part === 'models') modelDraft.value = storedModelDraft(settings.value)
    else scopeDraft.value = storedScopeDraft(settings.value)
  }

  return {
    settings,
    status,
    loadError,
    modelDraft,
    scopeDraft,
    saving,
    errors,
    saved,
    modelsChanged,
    scopeChanged,
    removals,
    reading,
    unlicensedMessage: license.unlicensedMessage,
    refresh,
    load,
    save,
    discard,
  }
}
