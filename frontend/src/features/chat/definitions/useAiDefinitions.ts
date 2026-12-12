// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, ref } from 'vue'
import { useSession } from '@/composables/useSession'
import { AI_CHAT_CAPABILITY, useChatLicense } from '@/features/chat/chatLicense'
import { AI_TASKS_CAPABILITY } from '@/features/chat/definitions/aiDefinitionDraft'
import {
  AiDefinitionError,
  deleteAiDefinition,
  getAiDefinition,
  listAiDefinitions,
  orderAiDefinitions,
  replaceAiDefinition,
  setAiDefinitionAvailability,
  type AiDefinitionKind,
  type AiDefinitionOwner,
  type AiDefinitionSummary,
} from '@/services/aiDefinitionsService'

/** The text of the notice above the agents when the capability carries no message. */
export const AGENTS_UNLICENSED_FALLBACK = 'AI agents require a commercial license that includes them.'

/** The definitions of one tenant or one client: the list, and the changes that the page makes without the editor. */
export function useAiDefinitions(owner: () => AiDefinitionOwner) {
  const { getCapability } = useSession()
  const chatLicense = useChatLicense()
  const definitions = ref<AiDefinitionSummary[]>([])
  const status = ref<'idle' | 'loading' | 'loaded' | 'error'>('idle')
  const loadError = ref('')
  const actionError = ref<{ kind: AiDefinitionKind; message: string } | null>(null)
  const busy = ref(false)
  const agentsRefused = ref<string | null>(null)

  const agentsUnlicensedMessage = computed(() => {
    const capability = getCapability(AI_TASKS_CAPABILITY)
    if (agentsRefused.value) return agentsRefused.value
    return capability && !capability.isAvailable ? capability.message?.trim() || AGENTS_UNLICENSED_FALLBACK : null
  })

  /**
   * Whether the page shows the agents. Without a license for AI agents, it shows them only while the owner still has
   * agents of an earlier license, so that an administrator can read and delete them.
   */
  const agentsOffered = computed(() =>
    getCapability(AI_TASKS_CAPABILITY)?.isAvailable !== false ||
    definitions.value.some((definition) => definition.kind === 'agent' && definition.owner === owner().kind))

  // Each read has a number, so the answer of a read for another owner, or of a slower earlier read, is dropped.
  let newestRead = 0
  // A change that was sent for another owner reports nothing to the page of the current one.
  let ownerNumber = 0

  async function load(): Promise<void> {
    const read = ++newestRead
    status.value = status.value === 'loaded' ? 'loaded' : 'loading'
    try {
      const listed = await listAiDefinitions(owner())
      if (read !== newestRead) return
      definitions.value = listed
      loadError.value = ''
      status.value = 'loaded'
    } catch (error) {
      if (read !== newestRead) return
      loadError.value = messageOf(error, 'The definitions could not be loaded.')
      status.value = 'error'
    }
  }

  function reset(): void {
    newestRead++
    ownerNumber++
    busy.value = false
    definitions.value = []
    actionError.value = null
    loadError.value = ''
    status.value = 'idle'
  }

  /** Records a refusal for the license, so that the controls it covers stay disabled. */
  function noteRefusal(error: unknown): void {
    if (!(error instanceof AiDefinitionError)) return
    if (error.feature === AI_CHAT_CAPABILITY) chatLicense.refuse(error.message)
    if (error.feature === AI_TASKS_CAPABILITY) agentsRefused.value = error.message
  }

  async function run(kind: AiDefinitionKind, change: () => Promise<unknown>): Promise<void> {
    if (busy.value) return
    const sentFor = ownerNumber
    busy.value = true
    actionError.value = null
    try {
      await change()
    } catch (error) {
      noteRefusal(error)
      if (sentFor === ownerNumber) actionError.value = { kind, message: messageOf(error, 'The change could not be saved.') }
    }

    if (sentFor !== ownerNumber) return

    // The list is read again after a refusal as well, because another administrator can have changed it.
    await load()
    if (sentFor === ownerNumber) busy.value = false
  }

  /** Switches a definition of the owner on or off, or one of the tenant or of ProPR for the client. */
  function setInUse(definition: AiDefinitionSummary, inUse: boolean): Promise<void> {
    const target = owner()
    return run(definition.kind!, async () => {
      if (definition.owner !== target.kind) {
        await setAiDefinitionAvailability(target.id, definition.id!, inUse)
        return
      }

      // A save replaces the whole content, so the stored content goes back unchanged and adds no version.
      const stored = await getAiDefinition(target, definition.id!)
      await replaceAiDefinition(target, definition.id!, stored.definition!.version!, storedRequest(stored.content!), inUse)
    })
  }

  function move(definition: AiDefinitionSummary, step: -1 | 1): Promise<void> {
    const target = owner()
    const ids = definitions.value.filter((entry) => entry.kind === definition.kind && entry.owner === target.kind).map((entry) => entry.id!)
    const from = ids.indexOf(definition.id!)
    const other = ids[from + step]
    if (from < 0 || other === undefined) return Promise.resolve()
    ids[from + step] = definition.id!
    ids[from] = other
    return run(definition.kind!, () => orderAiDefinitions(target, definition.kind!, ids))
  }

  function remove(definition: AiDefinitionSummary): Promise<void> {
    return run(definition.kind!, () => deleteAiDefinition(owner(), definition.id!))
  }

  return {
    definitions,
    status,
    loadError,
    actionError,
    busy,
    chatUnlicensedMessage: chatLicense.unlicensedMessage,
    agentsUnlicensedMessage,
    agentsOffered,
    load,
    reset,
    noteRefusal,
    setInUse,
    move,
    remove,
  }
}

function messageOf(error: unknown, fallback: string): string {
  return error instanceof AiDefinitionError ? error.message : fallback
}

function storedRequest(content: NonNullable<Awaited<ReturnType<typeof getAiDefinition>>['content']>) {
  return {
    name: content.name ?? '',
    description: content.description,
    text: content.text,
    repositories: content.repositories,
    files: content.files,
    agent: content.agent && {
      toolGroups: content.agent.toolGroups ?? [],
      skillMode: content.agent.skillMode ?? ('all' as const),
      skillIds: content.agent.skillIds,
      configuredModelId: content.agent.configuredModelId,
      reasoningLevel: content.agent.reasoningLevel,
    },
  }
}
