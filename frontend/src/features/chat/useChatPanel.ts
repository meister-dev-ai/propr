// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, ref, shallowRef, watch, type Ref } from 'vue'
import { chatPullRequestContext, samePullRequest } from '@/features/chat/chatPullRequestContext'
import type { ChatTurnEvent } from '@/features/chat/chatStream'
import { useChatConversation, type ChatFollowedTurn } from '@/features/chat/useChatConversation'
import {
  deleteChatConversation,
  getChatAvailability,
  listChatClients,
  listChatConversations,
  renameChatConversation,
  type ChatAgent,
  type ChatAvailability,
  type ChatClient,
  type ChatConversation,
  type ChatSkill,
} from '@/services/chatService'

export const MIN_PANEL_WIDTH = 320
export const MAX_PANEL_WIDTH = 720
const DEFAULT_PANEL_WIDTH = 420
const CONVERSATION_PAGE_SIZE = 50

const STORAGE_KEYS = {
  open: 'propr.chat.open',
  width: 'propr.chat.width',
  client: 'propr.chat.client',
  conversation: (clientId: string) => `propr.chat.conversation.${clientId}`,
} as const

function readStored(key: string): string | null {
  try {
    return localStorage.getItem(key)
  } catch {
    return null
  }
}

function writeStored(key: string, value: string | null): void {
  try {
    if (value === null) localStorage.removeItem(key)
    else localStorage.setItem(key, value)
  } catch {
    // Without storage the choices last until the page is left.
  }
}

function clampWidth(width: number): number {
  return Math.min(MAX_PANEL_WIDTH, Math.max(MIN_PANEL_WIDTH, Math.round(width)))
}

/** A turn that ended while the panel did not show its conversation. */
export interface ChatFinishedTurn {
  clientId: string
  conversationId: string
  message: string
}

/** What a chat in the PR view is about: the shown pull request, or the pull requests and repositories of the client. */
export type ChatSubject = 'pullRequest' | 'general'

/**
 * The state of the chat panel. It lives outside the router view, so the panel keeps its conversation while the user moves
 * between the pull request list and the PR view.
 *
 * @param offered Whether the current page offers the panel and the user has a session.
 */
export function useChatPanel(offered: Ref<boolean>) {
  const open = ref(readStored(STORAGE_KEYS.open) === 'true')
  const storedWidth = Number.parseInt(readStored(STORAGE_KEYS.width) ?? '', 10)
  const width = ref(Number.isFinite(storedWidth) ? clampWidth(storedWidth) : DEFAULT_PANEL_WIDTH)
  const visible = computed(() => offered.value && open.value)

  const clients = shallowRef<ChatClient[]>([])
  const clientId = ref<string | null>(readStored(STORAGE_KEYS.client))
  const subject = ref<ChatSubject>('pullRequest')
  const availability = shallowRef<ChatAvailability | null>(null)
  const loading = ref(false)
  const loadError = ref('')
  const modelId = ref<string | null>(null)
  const agentId = ref<string | null>(null)
  const skillId = ref<string | null>(null)
  /** States that a selected agent or skill is gone, until the user sends a message or makes another choice. */
  const selectionNote = ref('')
  const chat = useChatConversation(noteEnd)
  const finished = shallowRef<ChatFinishedTurn | null>(null)
  /** Whether the user closed the notice about the finished turn. The mark on the Chat button stays. */
  const finishedDismissed = ref(false)

  const conversations = shallowRef<ChatConversation[]>([])
  const conversationsLoading = ref(false)
  const conversationsError = ref('')
  const moreConversations = ref(false)

  const context = chatPullRequestContext
  const clientName = computed(() => clients.value.find(client => client.id === clientId.value)?.name ?? '')
  /** The pull request that a new conversation belongs to, or null for a general chat. */
  const draftContext = computed(() => (subject.value === 'pullRequest' ? context.value : null))
  const targetKey = computed(() => {
    const pullRequest = draftContext.value?.pullRequest
    const about = pullRequest ? [pullRequest.provider, pullRequest.hostBaseUrl, pullRequest.repositoryId, pullRequest.number].join('|') : 'general'
    return `${clientId.value ?? ''}|${about}`
  })
  /** What the shown conversation is about. */
  const contextLine = computed(() => {
    const shown = chat.conversation.value
    const pullRequest = shown ? shown.pullRequest : draftContext.value?.pullRequest
    if (!pullRequest) return clientName.value ? `Pull requests and repositories of ${clientName.value}` : 'Pull requests and repositories'
    const path = samePullRequest(pullRequest, context.value?.pullRequest) ? context.value!.repositoryPath : repositoryPaths.get(pathKey(pullRequest))
    return `Pull request #${pullRequest.number}${path ? ` in ${path}` : ''}`
  })

  // A conversation holds the identifier of its repository and not the path. The PR view knows the path of each pull
  // request that it showed.
  const repositoryPaths = new Map<string, string>()
  const pathKey = (pullRequest: { hostBaseUrl: string; repositoryId: string }): string => `${pullRequest.hostBaseUrl}|${pullRequest.repositoryId}`

  let generation = 0
  let session = 0
  let loadedKey: string | null = null
  // The conversation that the next load opens in place of the newest one.
  let requested: { clientId: string; conversationId: string } | null = null

  watch(context, value => {
    if (!value) return
    clientId.value = value.clientId
    repositoryPaths.set(pathKey(value.pullRequest), value.repositoryPath)
  }, { immediate: true })

  // When the PR view closes, the panel keeps its conversation, so the target changes without a read. A read follows when
  // the panel shows another client, and when it shows a new chat about the pull request, whose text stays with it.
  watch(() => context.value === null, closed => {
    if (closed && chat.conversation.value && chat.clientId.value === clientId.value && loadedKey !== null) loadedKey = targetKey.value
  }, { flush: 'sync' })

  watch([visible, targetKey], () => {
    if (visible.value && targetKey.value !== loadedKey) void load()
  }, { immediate: true })

  watch(clientId, value => writeStored(STORAGE_KEYS.client, value))

  watch(chat.conversation, value => {
    if (value && clientId.value) writeStored(STORAGE_KEYS.conversation(clientId.value), value.id)
  })

  function shows(conversationId: string): boolean {
    return visible.value && chat.conversation.value?.id === conversationId
  }

  function noteEnd(followed: ChatFollowedTurn, final: ChatTurnEvent): void {
    // A user who stopped the answer in another tab knows that it ended.
    if (shows(followed.conversationId) || final.data.reason === 'user') return
    const what = final.type === 'turn.completed' ? 'finished the answer' : final.type === 'turn.failed' ? 'could not finish the answer' : 'stopped the answer'
    finished.value = { clientId: followed.clientId, conversationId: followed.conversationId, message: `ProPR ${what} in "${followed.title}".` }
    finishedDismissed.value = false
  }

  watch(() => finished.value !== null && shows(finished.value.conversationId), seen => {
    if (seen) finished.value = null
  })

  const agents = computed(() => availability.value?.definitions.agents ?? [])
  /** The selected agent, or null for the agent "General", which has every tool and every skill. */
  const agent = computed(() => agents.value.find(entry => entry.id === agentId.value) ?? null)
  /** The skills that the user can select with the selected agent. */
  const skills = computed(() => (availability.value?.definitions.skills ?? []).filter(entry => agent.value?.skillIds?.includes(entry.id) ?? true))
  const skill = computed(() => skills.value.find(entry => entry.id === skillId.value) ?? null)

  // Each choice of a skill has a number, so the end of a sent message does not remove a skill that the user chose meanwhile.
  let skillChoice = 0

  /** Selects the skill of the next message, or no skill. */
  function chooseSkill(id: string | null): void {
    skillChoice += 1
    skillId.value = id
    selectionNote.value = ''
  }

  /** Selects an agent and its preferred model, if the client offers that model. */
  function chooseAgent(id: string | null): void {
    agentId.value = id
    selectionNote.value = ''
    const preferred = agent.value?.modelId
    if (preferred && availability.value?.models.some(model => model.id === preferred)) modelId.value = preferred
    if (!skill.value) chooseSkill(null)
  }

  // A conversation continues with the model and the agent of its last message. A skill applies to one message only.
  function continueWith(conversation: ChatConversation | null): void {
    chooseModel(conversation?.lastModelId ?? null)
    agentId.value = conversation?.lastAgentId ?? null
    chooseSkill(null)
  }

  function chooseModel(lastModelId: string | null): void {
    const models = availability.value?.models ?? []
    modelId.value = (models.find(model => model.id === lastModelId) ?? models.find(model => model.isDefault) ?? models[0])?.id ?? null
  }

  // Sets the switch of the PR view to the subject of a conversation that the user opened. The conversation stays, so the
  // target changes without a read.
  function showSubject(): void {
    if (!context.value || !chat.conversation.value) return
    subject.value = samePullRequest(chat.conversation.value.pullRequest, context.value.pullRequest) ? 'pullRequest' : 'general'
    loadedKey = targetKey.value
  }

  async function load(): Promise<void> {
    const own = ++generation
    const key = targetKey.value
    loadedKey = key
    loadError.value = ''
    loading.value = true
    try {
      if (clients.value.length === 0) {
        const listed = await listChatClients()
        if (own !== generation) return
        clients.value = listed
      }

      // A stored client can be one that the user cannot open any more. The change of the client starts the next read.
      if (!context.value && !clients.value.some(client => client.id === clientId.value)) {
        const first = clients.value[0]?.id ?? null
        if (first !== clientId.value) {
          clientId.value = first
          return
        }
      }

      const client = clientId.value
      if (!client) {
        availability.value = null
        chat.startNew(null)
        return
      }

      // The controls of the client that the panel showed before must not act on this one.
      if (chat.clientId.value !== client) availability.value = null
      const answer = await getChatAvailability(client)
      if (own !== generation) return
      availability.value = answer
      conversations.value = []
      if (!answer.available) {
        chat.startNew(client, targetKey.value)
        return
      }

      await openTarget(client, () => own === generation)
    } catch (error) {
      if (own !== generation) return
      loadedKey = null
      loadError.value = error instanceof Error ? error.message : 'The chat could not be loaded.'
    } finally {
      if (own === generation) loading.value = false
    }
  }

  // Opens the newest conversation about the target, or an empty one. The conversation that the panel shows stays when it
  // is about the same pull request.
  async function openTarget(client: string, current: () => boolean): Promise<void> {
    const target = requested?.clientId === client ? requested.conversationId : null
    requested = null
    if (target && await chat.open(client, target)) {
      if (!current()) return
      showSubject()
      continueWith(chat.conversation.value)
      return
    }

    if (!current()) return
    const wanted = draftContext.value?.pullRequest ?? null
    const shown = chat.clientId.value === client ? chat.conversation.value : null
    if (wanted && shown && samePullRequest(shown.pullRequest, wanted)) return

    const last = wanted ? null : readStored(STORAGE_KEYS.conversation(client))
    if (last && await chat.open(client, last)) {
      if (!current()) return
      // In the PR view, the general side of the switch shows general chats only.
      if (!context.value || chat.conversation.value?.kind !== 'pullRequest') {
        continueWith(chat.conversation.value)
        return
      }
    }

    if (!current()) return
    const [newest] = await listChatConversations(client, wanted ? { pullRequest: wanted, limit: 1 } : { kind: 'general', limit: 1 })
    if (!current()) return
    if (newest) await chat.open(client, newest.id)
    else chat.startNew(client, targetKey.value)
    if (current()) continueWith(newest ?? null)
  }

  function setOpen(value: boolean): void {
    open.value = value
    writeStored(STORAGE_KEYS.open, String(value))
  }

  function setWidth(value: number): void {
    width.value = clampWidth(value)
    writeStored(STORAGE_KEYS.width, String(width.value))
  }

  // A choice of the user ends the loading, which would replace the chosen conversation by the newest one.
  function endLoading(): void {
    generation += 1
    loading.value = false
  }

  function newChat(): void {
    endLoading()
    if (clientId.value) writeStored(STORAGE_KEYS.conversation(clientId.value), null)
    chat.startNew(clientId.value, targetKey.value)
    chooseModel(modelId.value)
    chooseSkill(null)
  }

  async function openConversation(id: string): Promise<void> {
    const client = clientId.value
    if (!client) return
    endLoading()
    if (await chat.open(client, id)) {
      if (chat.conversation.value?.id === id) showSubject()
      continueWith(chat.conversation.value)
    } else {
      conversations.value = conversations.value.filter(entry => entry.id !== id)
      newChat()
    }
  }

  /** Opens the panel with the conversation of the finished turn. */
  async function openFinished(): Promise<void> {
    const target = finished.value
    if (!target) return
    requested = target
    finished.value = null
    clientId.value = target.clientId
    setOpen(true)
    await load()
  }

  // A message sent before the conversation is read would start a new conversation, and the panel would then show the read one.
  const ready = computed(() => !loading.value && !chat.loading.value && !chat.loadError.value)

  async function send(text: string): Promise<boolean> {
    if (!ready.value) return false
    const shown = chat.conversation.value
    const place = context.value
    const aboutShownView = !!place && (shown ? samePullRequest(shown.pullRequest, place.pullRequest) : subject.value === 'pullRequest')
    const choice = skillChoice
    selectionNote.value = ''
    const sent = await chat.send({
      text,
      modelId: modelId.value,
      viewContext: aboutShownView ? place!.view : null,
      pullRequest: draftContext.value?.pullRequest ?? null,
      agent: agent.value,
      skill: skill.value,
    })
    if (choice === skillChoice && (sent || chat.sendErrorCode.value === 'skill_not_available')) chooseSkill(null)
    if (sent) return true
    // An administrator changed the definitions after the panel read them, so the lists are read again. The refusal already
    // tells the user that the selection is gone.
    if (chat.sendErrorCode.value === 'agent_not_available') agentId.value = null
    if (chat.sendErrorCode.value === 'agent_not_available' || chat.sendErrorCode.value === 'skill_not_available') await refreshAvailability()
    return false
  }

  let refresh = 0

  /** Reads the models and the definitions of the client again without a sign of loading. */
  async function refreshAvailability(): Promise<void> {
    const client = clientId.value
    const own = generation
    if (!client) return
    const request = ++refresh
    try {
      const answer = await getChatAvailability(client)
      // A chat that became unavailable shows its reason with the next load, so a written message is not lost here.
      if (own !== generation || request !== refresh || !answer.available) return
      const before = { agent: agent.value, skill: skill.value }
      availability.value = answer
      dropMissingSelection(before)
      if (!answer.models.some(model => model.id === modelId.value)) chooseModel(null)
    } catch {
      // The panel keeps the lists of the last read.
    }
  }

  // The next message would otherwise go to the agent General or lose its skill without a word.
  function dropMissingSelection(before: { agent: ChatAgent | null; skill: ChatSkill | null }): void {
    const notes: string[] = []
    if (before.agent && !agent.value) {
      agentId.value = null
      notes.push(`The agent "${before.agent.name}" is not available any more. The next message goes to the agent General.`)
    }
    if (before.skill && !skill.value) {
      chooseSkill(null)
      notes.push(`The skill "${before.skill.name}" is not available any more. The next message has no skill.`)
    }
    if (notes.length > 0) selectionNote.value = notes.join(' ')
  }

  /** Lists the newest conversations of the client, or the next page after the listed ones. */
  async function listConversations(next = false): Promise<void> {
    const client = clientId.value
    const own = session
    if (!client || conversationsLoading.value) return
    conversationsLoading.value = true
    conversationsError.value = ''
    try {
      const after = next ? conversations.value.at(-1) : undefined
      const page = await listChatConversations(client, { limit: CONVERSATION_PAGE_SIZE, after })
      if (own !== session || client !== clientId.value) return
      conversations.value = after ? [...conversations.value, ...page] : page
      moreConversations.value = page.length === CONVERSATION_PAGE_SIZE
    } catch (error) {
      if (own === session && client === clientId.value) conversationsError.value = error instanceof Error ? error.message : 'The conversations could not be loaded.'
    } finally {
      if (own === session) conversationsLoading.value = false
    }
  }

  /** Reads as many conversations as the list shows again, without a sign of loading. */
  async function refreshConversations(): Promise<void> {
    const client = clientId.value
    const own = session
    if (!client || conversationsLoading.value) return
    try {
      const read: ChatConversation[] = []
      let full = true
      while (full && read.length < Math.max(conversations.value.length, 1)) {
        const page = await listChatConversations(client, { limit: CONVERSATION_PAGE_SIZE, after: read.at(-1) })
        if (own !== session || client !== clientId.value || conversationsLoading.value) return
        read.push(...page)
        full = page.length === CONVERSATION_PAGE_SIZE
      }

      conversations.value = read
      moreConversations.value = full
    } catch {
      // The list keeps its state until the next read.
    }
  }

  async function rename(id: string, title: string): Promise<void> {
    if (!clientId.value) return
    conversationsError.value = ''
    try {
      const renamed = await renameChatConversation(clientId.value, id, title)
      conversations.value = conversations.value.map(entry => (entry.id === id ? renamed : entry))
      if (chat.conversation.value?.id === id) chat.conversation.value = renamed
    } catch (error) {
      conversationsError.value = error instanceof Error ? error.message : 'The conversation could not be renamed.'
    }
  }

  async function remove(id: string): Promise<void> {
    if (!clientId.value) return
    conversationsError.value = ''
    try {
      await deleteChatConversation(clientId.value, id)
      conversations.value = conversations.value.filter(entry => entry.id !== id)
      chat.leave(id)
      if (finished.value?.conversationId === id) finished.value = null
      if (chat.conversation.value?.id === id) newChat()
    } catch (error) {
      conversationsError.value = error instanceof Error ? error.message : 'The conversation could not be deleted.'
    }
  }

  /** Drops the data of the user at the end of the session. The open state and the width stay for the browser. */
  function reset(): void {
    generation += 1
    session += 1
    loadedKey = null
    clients.value = []
    conversations.value = []
    conversationsLoading.value = false
    conversationsError.value = ''
    availability.value = null
    loading.value = false
    loadError.value = ''
    requested = null
    finished.value = null
    agentId.value = null
    chooseSkill(null)
    chat.reset()
  }

  return {
    open, visible, width, clients, agents, agent, skills, skill, selectionNote, clientId, clientName, subject, context, draftContext, contextLine, availability, loading, loadError, ready, modelId, chat,
    conversations, conversationsLoading, conversationsError, moreConversations, finished, finishedDismissed,
    setOpen, setWidth, load, chooseAgent, chooseSkill, refreshAvailability, newChat, openConversation, openFinished, send, listConversations, refreshConversations, rename, remove, reset,
  }
}

export type ChatPanelState = ReturnType<typeof useChatPanel>
