// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, ref, shallowRef } from 'vue'
import type { ChatTurnUsage } from '@/features/chat/chatContextMeter'
import type { ChatTurnEvent } from '@/features/chat/chatStream'
import { applyTurnEvent, endNote, newLiveTurn, turnsOf, type ChatLiveTurn, type ChatTurnSetup, type ChatTurnView } from '@/features/chat/chatTurns'
import { followChatTurn, type ChatTurnFollower } from '@/features/chat/useChatTurnEvents'
import {
  ChatRequestError,
  chatTurnEventsUrl,
  createChatConversation,
  getChatConversation,
  sendChatMessage,
  stopChatTurn,
  type ChatAgent,
  type ChatConversation,
  type ChatMessage,
  type ChatPreparedCommentState,
  type ChatPullRequest,
  type ChatSkill,
  type ChatViewContext,
} from '@/services/chatService'

/** A message that the user sends. */
export interface ChatDraftMessage {
  text: string
  modelId: string | null
  viewContext: ChatViewContext | null
  /** The pull request that a new conversation belongs to, or null for a general chat. */
  pullRequest: ChatPullRequest | null
  /** The selected agent, or null for the agent "General". */
  agent: Pick<ChatAgent, 'id' | 'name'> | null
  skill: Pick<ChatSkill, 'id' | 'name'> | null
}

/** The turn whose events this tab reads, with its conversation, which the panel can have left. */
export interface ChatFollowedTurn {
  clientId: string
  conversationId: string
  title: string
  turn: ChatLiveTurn
}

/** How long a turn waits in the queue before the panel shows the waiting. */
const QUEUE_NOTE_DELAY_MS = 2_000
const TITLE_LENGTH = 60

function messageOf(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback
}

/**
 * The conversation that the panel shows, and the turn that the tab follows. A tab reads the events of one turn at most.
 * It goes on reading them while the panel is closed or shows a conversation without a running turn.
 *
 * @param onFollowedEnd Called with the final event of the followed turn.
 */
export function useChatConversation(onFollowedEnd: (followed: ChatFollowedTurn, final: ChatTurnEvent) => void = () => undefined) {
  const clientId = ref<string | null>(null)
  const conversation = shallowRef<ChatConversation | null>(null)
  const messages = shallowRef<ChatMessage[]>([])
  const followed = shallowRef<ChatFollowedTurn | null>(null)
  const loading = ref(false)
  const loadError = ref('')
  const sending = ref(false)
  const sendError = ref('')
  /** The code of the refusal of the last message, such as `agent_not_available`. */
  const sendErrorCode = ref<string | null>(null)
  const stopping = ref(false)
  const waiting = ref(false)
  const reconnecting = ref(false)
  /** ProPR refused the events of the shown turn, although the turn still runs. */
  const interrupted = ref(false)
  /** The notes that a final event added to an answer, by turn. The stored messages do not hold them. */
  const endNotes = ref<Record<string, string>>({})

  /** The text that the user writes. Each conversation and each new chat has its own, so no text moves to another target. */
  const draft = ref('')
  const drafts = new Map<string, string>()
  let draftKey = ''

  let generation = 0
  let session = 0
  // The conversation of the last reading, which a failed reading leaves without a shown conversation.
  let opened: string | null = null
  // Counts the requests to stop a turn. Only the newest one decides whether the stop is still on its way.
  let stops = 0
  let follower: ChatTurnFollower | null = null
  let waitTimer: ReturnType<typeof setTimeout> | null = null

  /** The followed turn while the panel shows its conversation. */
  const live = computed(() => (followed.value && followed.value.conversationId === conversation.value?.id ? followed.value.turn : null))

  // While the panel follows a turn, its events describe the turn. The stored messages of the same turn hold a part of it
  // only, so they stay out until the turn ends.
  const turns = computed<ChatTurnView[]>(() => {
    const running = live.value
    const stored = turnsOf(messages.value.filter(message => !running || message.turnId !== running.id))
    if (!running) return stored
    return [...stored, {
      id: running.id,
      question: running.question,
      setup: running.setup,
      steps: running.steps,
      answer: { text: running.text, status: running.status === 'queued' ? 'queued' : 'running' },
    }]
  })
  const active = computed(() => live.value !== null)
  /**
   * The tokens and the cost of the model calls of the last turn, or null before the first answer. The input of the last call
   * holds the whole conversation that the model read, so it measures how much of the context window the conversation fills.
   */
  const lastUsage = computed<ChatTurnUsage | null>(() => {
    const turnId = messages.value.findLast(message => message.usage)?.turnId
    if (!turnId) return null
    const calls = messages.value.flatMap(message => (message.turnId === turnId && message.usage ? [message.usage] : []))
    const costs = calls.flatMap(call => (call.costUsd === null ? [] : [call.costUsd]))
    return {
      calls: calls.length,
      lastCallInputTokens: calls[calls.length - 1]!.inputTokens,
      inputTokens: calls.reduce((sum, call) => sum + call.inputTokens, 0),
      outputTokens: calls.reduce((sum, call) => sum + call.outputTokens, 0),
      // Without the price of one call, the cost of the answer is not known.
      costUsd: costs.length === calls.length ? costs.reduce((sum, cost) => sum + cost, 0) : null,
    }
  })

  function stopFollowing(): void {
    follower?.close()
    follower = null
    if (waitTimer) clearTimeout(waitTimer)
    waitTimer = null
    waiting.value = false
    reconnecting.value = false
    stops += 1
    stopping.value = false
    followed.value = null
  }

  function showDraft(key: string): void {
    if (key === draftKey) return
    drafts.set(draftKey, draft.value)
    draftKey = key
    draft.value = drafts.get(key) ?? ''
  }

  // The user can have opened another conversation or written the next text while the message was on its way.
  function dropSentDraft(key: string, text: string): void {
    if (key === draftKey && draft.value === text) draft.value = ''
    else if (key !== draftKey && drafts.get(key) === text) drafts.delete(key)
  }

  /**
   * Shows an empty conversation, which ProPR creates with its first message.
   *
   * @param target The conversation, or the client and the subject of a new one, to which the text of the user belongs.
   */
  function startNew(client: string | null, target = client ?? ''): void {
    generation += 1
    opened = null
    showDraft(target)
    clientId.value = client
    conversation.value = null
    messages.value = []
    loading.value = false
    loadError.value = ''
    sendError.value = ''
    interrupted.value = false
  }

  /** Ends everything that belongs to the session of the user. */
  function reset(): void {
    session += 1
    stopFollowing()
    startNew(null)
    drafts.clear()
    draft.value = ''
    sending.value = false
    endNotes.value = {}
  }

  function follow(client: string, target: ChatConversation, turnId: string, eventsUrl: string, question: string, setup: ChatTurnSetup): void {
    stopFollowing()
    interrupted.value = false
    const title = target.title ?? question.replace(/\s+/g, ' ').trim().slice(0, TITLE_LENGTH)
    followed.value = { clientId: client, conversationId: target.id, title, turn: newLiveTurn(turnId, question, setup) }
    waitTimer = setTimeout(() => {
      waiting.value = followed.value?.turn.status === 'queued'
    }, QUEUE_NOTE_DELAY_MS)
    follower = followChatTurn(eventsUrl, {
      onEvent(event) {
        if (!followed.value) return
        followed.value = { ...followed.value, turn: applyTurnEvent(followed.value.turn, event) }
        if (followed.value.turn.status !== 'queued') waiting.value = false
        const note = endNote(event)
        if (note) endNotes.value = { ...endNotes.value, [turnId]: note }
      },
      onReconnecting(value) {
        reconnecting.value = value
      },
      onEnd(final) {
        const ended = followed.value
        if (!ended) return
        follower = null
        if (final) onFollowedEnd(ended, final)
        if (live.value) void readAgain(final === null)
        else stopFollowing()
      },
    })
  }

  // The stored messages replace the state that the events built. The events of a turn can be refused while the turn runs,
  // so the user then decides when to try again.
  async function readAgain(refused: boolean): Promise<void> {
    const client = clientId.value
    const id = conversation.value?.id
    const own = generation
    const changes = commentChanges
    if (!client || !id) return
    try {
      const detail = await getChatConversation(client, id)
      if (own === generation) {
        conversation.value = detail.conversation
        messages.value = detail.messages
        if (changes !== commentChanges) void refreshComments()
        interrupted.value = refused && detail.conversation.runningTurn !== null
      }
    } catch (error) {
      if (own === generation) loadError.value = messageOf(error, 'The conversation could not be loaded.')
    } finally {
      // The user can have opened the conversation again, which follows the turn anew.
      if (!follower) stopFollowing()
    }
  }

  /** Reads a conversation and follows its running turn. Returns false when the conversation does not exist. */
  async function open(client: string, id: string): Promise<boolean> {
    startNew(client, id)
    opened = id
    const own = generation
    loading.value = true
    try {
      const detail = await getChatConversation(client, id)
      if (own !== generation) return true
      conversation.value = detail.conversation
      messages.value = detail.messages
      const turn = detail.conversation.runningTurn
      if (turn && (followed.value?.turn.id !== turn.id || !follower)) {
        const sent = detail.messages.findLast(message => message.role === 'user')
        const setup = { agent: sent?.agent ?? null, skill: sent?.skill ?? null }
        follow(client, detail.conversation, turn.id, chatTurnEventsUrl(client, id, turn.id), sent?.text ?? '', setup)
      } else if (!turn && followed.value?.conversationId === id) {
        // The turn ended before its final event arrived here, and the stored messages hold its answer.
        stopFollowing()
      }
      return true
    } catch (error) {
      if (own !== generation) return true
      if (error instanceof ChatRequestError && error.status === 404) {
        leave(id)
        return false
      }
      loadError.value = messageOf(error, 'The conversation could not be loaded.')
      return true
    } finally {
      if (own === generation) loading.value = false
    }
  }

  /** Ends the reading of the turn of a conversation that does not exist any more. */
  function leave(id: string): void {
    if (followed.value?.conversationId === id) stopFollowing()
  }

  /** Sends a message, after the creation of the conversation for the first one. Returns false when ProPR refused it. */
  async function send(message: ChatDraftMessage): Promise<boolean> {
    const client = clientId.value
    if (!client || sending.value) return false
    const own = generation
    const ownSession = session
    sending.value = true
    sendError.value = ''
    sendErrorCode.value = null
    try {
      const target = conversation.value ?? await createChatConversation(client, message.pullRequest)
      if (own !== generation) return false
      conversation.value = target
      // The text stays in the field and belongs to the created conversation from here on.
      if (draftKey !== target.id) drafts.delete(draftKey)
      draftKey = target.id
      const accepted = await sendChatMessage(client, target.id, {
        text: message.text,
        modelId: message.modelId,
        viewContext: message.viewContext,
        agentId: message.agent?.id ?? null,
        skillId: message.skill?.id ?? null,
      })
      dropSentDraft(target.id, message.text)
      // The user can have opened another conversation in the meantime. Its running turn keeps the event stream of the tab.
      if (ownSession === session && (own === generation || !live.value)) {
        follow(client, target, accepted.turnId, accepted.eventsUrl, message.text, { agent: message.agent?.name ?? null, skill: message.skill?.name ?? null })
      }
      return true
    } catch (error) {
      if (own === generation) {
        sendError.value = messageOf(error, 'The message could not be sent.')
        sendErrorCode.value = error instanceof ChatRequestError ? error.code : null
        if (sendErrorCode.value === 'turn_running') await showRunningTurn()
      }
      return false
    } finally {
      if (ownSession === session) sending.value = false
    }
  }

  // Another tab or device started a turn in the shown conversation.
  async function showRunningTurn(): Promise<void> {
    const reason = sendError.value
    await retry()
    if (!loadError.value) sendError.value = reason
  }

  // Counts what the user did with prepared comments, and the reads of their states.
  let commentChanges = 0
  let commentReads = 0

  /** Shows what the user did with a prepared comment. */
  function setCommentState(messageId: string, state: ChatPreparedCommentState): void {
    commentChanges += 1
    messages.value = messages.value.map(message => (message.id === messageId && message.comment
      ? { ...message, comment: { ...message.comment, state } }
      : message))
  }

  /** Reads what became of the prepared comments, which the user can post or delete in the PR view as well. */
  async function refreshComments(): Promise<void> {
    const client = clientId.value
    const id = conversation.value?.id
    const own = generation
    if (!client || !id) return
    const read = ++commentReads
    const changes = commentChanges
    try {
      const detail = await getChatConversation(client, id)
      if (own !== generation || read !== commentReads) return
      // The answer can be older than what the user did during the read.
      if (changes !== commentChanges) return await refreshComments()
      const stored = new Map(detail.messages.map(message => [message.id, message.comment]))
      messages.value = messages.value.map(message => ({ ...message, comment: stored.get(message.id) ?? message.comment }))
    } catch {
      // The comments keep their state until the next read.
    }
  }

  async function stop(): Promise<void> {
    const client = clientId.value
    const id = conversation.value?.id
    if (!client || !id || stopping.value) return
    const turnId = live.value?.id
    const own = ++stops
    stopping.value = true
    sendError.value = ''
    try {
      await stopChatTurn(client, id)
      // Without the events of the turn, only the stored conversation shows its end.
      if (!turnId) {
        if (conversation.value?.id === id) await retry()
        if (own === stops) stopping.value = false
      }
    } catch (error) {
      if (own === stops) stopping.value = false
      if (conversation.value?.id !== id || live.value?.id !== turnId) return
      sendError.value = messageOf(error, 'The answer could not be stopped.')
    }
  }

  /** Reads the conversation again and follows its running turn. */
  async function retry(): Promise<void> {
    const id = conversation.value?.id ?? opened
    if (clientId.value && id) await open(clientId.value, id)
  }

  return {
    clientId, conversation, draft, turns, live, active, waiting, reconnecting, interrupted, endNotes, lastUsage,
    loading, loadError, sending, sendError, sendErrorCode, stopping,
    startNew, open, leave, send, stop, retry, reset, setCommentState, refreshComments,
  }
}

export type ChatConversationState = ReturnType<typeof useChatConversation>
