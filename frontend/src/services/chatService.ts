// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { adminApiBaseUrl, authedFetch, createAdminClient, getApiErrorMessage } from '@/services/api'
import { chatUnlicensedMessageOf } from '@/features/chat/chatLicense'

export type ChatConversationKind = components['schemas']['ChatConversationKind']
export type ChatMessageRole = components['schemas']['ChatMessageRole']
export type ChatMessageStatus = components['schemas']['ChatMessageStatus']
export type ChatToolOutcome = components['schemas']['ChatToolOutcome']
export type ChatViewContext = components['schemas']['ChatViewContext']
export type ScmProvider = components['schemas']['ScmProvider']

/** A client of the installation that the user can open, as the client selector of the chat lists it. */
export interface ChatClient {
  id: string
  name: string
}

/** A chat model that the user can choose. */
export interface ChatModel {
  id: string
  name: string
  connectionName: string
  isDefault: boolean
  /** The input tokens that the model accepts. */
  contextTokens: number
}

/** The owner of a definition: the tenant, the client, or ProPR for a skill that it ships. */
export type ChatDefinitionOwner = components['schemas']['AiDefinitionOwnerKind']

export interface ChatInstruction {
  id: string
  owner: ChatDefinitionOwner
  name: string
  /** The paths of the repositories to which the instruction is bound. Empty when it applies to every answer. */
  repositories: string[]
}

/** A skill that the user can select for a message. */
export interface ChatSkill {
  id: string
  owner: ChatDefinitionOwner
  name: string
  description: string
}

/** An agent that the user can select for a message. */
export interface ChatAgent {
  id: string
  owner: ChatDefinitionOwner
  name: string
  description: string
  /** The preferred model, which can be a model that the client does not offer. */
  modelId: string | null
  /** The skills that the agent offers, or null when it offers every skill. */
  skillIds: string[] | null
}

/** The instructions, skills and agents that apply to the chat in a client. */
export interface ChatDefinitions {
  instructions: ChatInstruction[]
  skills: ChatSkill[]
  agents: ChatAgent[]
}

/** The text of an instruction, a skill or an agent, with the files of a skill. */
export interface ChatDefinitionText {
  text: string
  files: { path: string; text: string }[]
}

/** Whether the user can chat in a client, and otherwise the first condition that fails. */
export interface ChatAvailability {
  available: boolean
  code: string | null
  message: string | null
  models: ChatModel[]
  maxMessageCharacters: number
  retentionDays: number
  definitions: ChatDefinitions
}

/** The pull request of a PR chat. */
export interface ChatPullRequest {
  provider: ScmProvider
  hostBaseUrl: string
  repositoryId: string
  number: number
}

/** The queued or running turn of a conversation. */
export interface ChatActiveTurn {
  id: string
  status: 'queued' | 'running'
  createdAt: string
}

/** A conversation of the user without its messages. */
export interface ChatConversation {
  id: string
  kind: ChatConversationKind
  pullRequest: ChatPullRequest | null
  title: string | null
  lastMessageAt: string
  lastModelId: string | null
  /** The agent of the last message, or null for the agent "General". */
  lastAgentId: string | null
  runningTurn: ChatActiveTurn | null
}

/** The tokens and the cost of the model call that wrote a message. */
export interface ChatMessageUsage {
  inputTokens: number
  outputTokens: number
  costUsd: number | null
}

/** A stored message of a conversation: a message of the user, a text of the model or the step of a tool. */
/** What the user did with a comment that the chat prepared. */
export type ChatPreparedCommentState = 'open' | 'inReview' | 'posted' | 'discarded'

/** A comment that the chat prepared. ProPR posts it only when the user decides so. */
export interface ChatPreparedComment {
  pullRequest: ChatPullRequest
  repositoryPath: string
  kind: 'comment' | 'line' | 'reply' | 'status'
  /** The prepared text, or null for a thread status. The user can post another text. */
  text: string | null
  threadKey: string | null
  /** For a reply or a status, the author and the beginning of the thread. */
  threadText: string | null
  status: string | null
  anchor: components['schemas']['PullRequestLineCommentRequest'] | null
  state: ChatPreparedCommentState
}

export interface ChatMessage {
  id: string
  turnId: string | null
  role: ChatMessageRole
  status: ChatMessageStatus
  text: string | null
  toolName: string | null
  toolSummary: string | null
  toolOutcome: ChatToolOutcome | null
  usage: ChatMessageUsage | null
  /** Why the answer of a failed turn is missing, or null. */
  errorCode?: string | null
  /** The names of the agent and the skill that the user selected for the message. */
  agent: string | null
  skill: string | null
  /** The comment that a tool step prepared. */
  comment: ChatPreparedComment | null
  createdAt: string
}

export interface ChatConversationDetail {
  conversation: ChatConversation
  messages: ChatMessage[]
}

/** The turn that ProPR queued for a message. */
export interface ChatTurnAccepted {
  turnId: string
  eventsUrl: string
}

/** Selects the conversations of one pull request, or of one kind. */
export interface ChatConversationFilter {
  kind?: ChatConversationKind
  pullRequest?: ChatPullRequest
  limit?: number
  /** The last conversation of the page before. */
  after?: Pick<ChatConversation, 'id' | 'lastMessageAt'>
}

/** A refused request of the chat. `message` is the text of the API and `code` the code of the refusal, such as `turn_running`. */
export class ChatRequestError extends Error {
  readonly status: number
  readonly code: string | null

  constructor(message: string, status: number, code: string | null) {
    super(message)
    this.name = 'ChatRequestError'
    this.status = status
    this.code = code
  }
}

function refusal(response: Response, error: unknown, fallback: string): ChatRequestError {
  const code = error && typeof error === 'object' && typeof (error as { code?: unknown }).code === 'string'
    ? (error as { code: string }).code
    : null
  return new ChatRequestError(chatUnlicensedMessageOf(response.status, error) ?? getApiErrorMessage(error, fallback), response.status, code)
}

function conversationOf(source: components['schemas']['ChatConversationSummary']): ChatConversation {
  const pullRequest = source.pullRequest
  const turn = source.runningTurn
  return {
    id: source.id!,
    kind: source.kind!,
    pullRequest: pullRequest
      ? { provider: pullRequest.provider!, hostBaseUrl: pullRequest.hostBaseUrl!, repositoryId: pullRequest.repositoryId!, number: pullRequest.number! }
      : null,
    title: source.title ?? null,
    lastMessageAt: source.lastMessageAt!,
    lastModelId: source.lastModel?.configuredModelId ?? null,
    lastAgentId: source.lastAgentId ?? null,
    runningTurn: turn ? { id: turn.id!, status: turn.status === 'queued' ? 'queued' : 'running', createdAt: turn.createdAt! } : null,
  }
}

function commentOf(source: components['schemas']['ChatPreparedCommentView']): ChatPreparedComment {
  return {
    pullRequest: source.pullRequest as ChatPullRequest,
    repositoryPath: source.repositoryPath ?? '',
    kind: source.kind as ChatPreparedComment['kind'],
    text: source.text ?? null,
    threadKey: source.threadKey ?? null,
    threadText: source.threadText ?? null,
    status: source.status ?? null,
    anchor: source.anchor ?? null,
    state: source.state ?? 'open',
  }
}

function messageOf(source: components['schemas']['ChatMessageView']): ChatMessage {
  const usage = source.usage
  return {
    id: source.id!,
    turnId: source.turnId ?? null,
    role: source.role!,
    status: source.status!,
    text: source.text ?? null,
    toolName: source.toolName ?? null,
    toolSummary: source.toolSummary ?? null,
    toolOutcome: source.toolOutcome ?? null,
    usage: usage ? { inputTokens: usage.inputTokens ?? 0, outputTokens: usage.outputTokens ?? 0, costUsd: usage.estimatedCostUsd ?? null } : null,
    agent: source.agent?.name ?? null,
    skill: source.skill?.name ?? null,
    comment: source.comment ? commentOf(source.comment) : null,
    createdAt: source.createdAt!,
  }
}

function definitionsOf(source: components['schemas']['ChatAvailableDefinitions'] | undefined): ChatDefinitions {
  return {
    instructions: (source?.instructions ?? []).map(entry => ({
      id: entry.id!, owner: entry.owner!, name: entry.name ?? '', repositories: entry.repositories ?? [],
    })),
    skills: (source?.skills ?? []).map(entry => ({
      id: entry.id!, owner: entry.owner!, name: entry.name ?? '', description: entry.description ?? '',
    })),
    agents: (source?.agents ?? []).map(entry => ({
      id: entry.id!,
      owner: entry.owner!,
      name: entry.name ?? '',
      description: entry.description ?? '',
      modelId: entry.configuredModelId ?? null,
      skillIds: entry.skillIds ?? null,
    })),
  }
}

/** Lists the clients that the user can open, ordered by name. */
export async function listChatClients(): Promise<ChatClient[]> {
  const { data, error, response } = await createAdminClient().GET('/clients', {})
  if (!response.ok || !data) throw refusal(response, error, 'The clients could not be loaded.')
  return data
    .filter(client => client.id && client.isActive !== false)
    .map(client => ({ id: client.id!, name: client.displayName ?? client.id! }))
    .sort((left, right) => left.name.localeCompare(right.name))
}

export async function getChatAvailability(clientId: string): Promise<ChatAvailability> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/chat/availability', { params: { path: { clientId } } })
  if (!response.ok || !data) throw refusal(response, error, 'ProPR could not check whether the chat is available.')
  return {
    available: data.available === true,
    code: data.code ?? null,
    message: data.message ?? null,
    models: (data.models ?? []).map(model => ({
      id: model.id!,
      name: model.name ?? '',
      connectionName: model.connectionName ?? '',
      isDefault: model.isDefault === true,
      contextTokens: model.contextTokens ?? 0,
    })),
    maxMessageCharacters: data.maxMessageCharacters ?? 16_000,
    retentionDays: data.retentionDays ?? 30,
    definitions: definitionsOf(data.definitions),
  }
}

/** Reads the text of an instruction, a skill or an agent that applies in the client. */
export async function getChatDefinitionText(clientId: string, definitionId: string): Promise<ChatDefinitionText> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/chat/definitions/{definitionId}', {
    params: { path: { clientId, definitionId } },
  })
  if (!response.ok || !data) throw refusal(response, error, 'The text could not be loaded.')
  return {
    text: data.content?.text ?? '',
    files: (data.content?.files ?? []).map(file => ({ path: file.path ?? '', text: file.text ?? '' })),
  }
}

/** Lists the conversations of the user in a client, the newest last message first. */
export async function listChatConversations(clientId: string, filter: ChatConversationFilter = {}): Promise<ChatConversation[]> {
  const pullRequest = filter.pullRequest
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/chat/conversations', {
    params: {
      path: { clientId },
      query: {
        kind: filter.kind,
        provider: pullRequest?.provider,
        host: pullRequest?.hostBaseUrl,
        repository: pullRequest?.repositoryId,
        number: pullRequest?.number,
        before: filter.after?.lastMessageAt,
        beforeId: filter.after?.id,
        limit: filter.limit,
      },
    },
  })
  if (!response.ok || !data) throw refusal(response, error, 'The conversations could not be loaded.')
  return data.map(conversationOf)
}

/** Creates a general chat, or the chat of a pull request. */
export async function createChatConversation(clientId: string, pullRequest: ChatPullRequest | null): Promise<ChatConversation> {
  const { data, error, response } = await createAdminClient().POST('/clients/{clientId}/chat/conversations', {
    params: { path: { clientId } },
    body: pullRequest
      ? {
          kind: 'pullRequest',
          pullRequest: { provider: pullRequest.provider, host: pullRequest.hostBaseUrl, repository: pullRequest.repositoryId, number: pullRequest.number },
        }
      : { kind: 'general' },
  })
  if (!response.ok || !data) throw refusal(response, error, 'The conversation could not be created.')
  return conversationOf(data)
}

export async function getChatConversation(clientId: string, conversationId: string): Promise<ChatConversationDetail> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/chat/conversations/{conversationId}', {
    params: { path: { clientId, conversationId } },
  })
  if (!response.ok || !data?.conversation) throw refusal(response, error, 'The conversation could not be loaded.')
  return { conversation: conversationOf(data.conversation), messages: (data.messages ?? []).map(messageOf) }
}

export async function renameChatConversation(clientId: string, conversationId: string, title: string): Promise<ChatConversation> {
  const { data, error, response } = await createAdminClient().PATCH('/clients/{clientId}/chat/conversations/{conversationId}', {
    params: { path: { clientId, conversationId } },
    body: { title },
  })
  if (!response.ok || !data) throw refusal(response, error, 'The conversation could not be renamed.')
  return conversationOf(data)
}

export async function deleteChatConversation(clientId: string, conversationId: string): Promise<void> {
  const { error, response } = await createAdminClient().DELETE('/clients/{clientId}/chat/conversations/{conversationId}', {
    params: { path: { clientId, conversationId } },
  })
  if (!response.ok) throw refusal(response, error, 'The conversation could not be deleted.')
}

/**
 * Discards a comment that the chat prepared. Returns what became of it, because a comment that is in the review or posted
 * already stays as it is.
 */
export async function discardChatComment(clientId: string, conversationId: string, messageId: string): Promise<ChatPreparedCommentState> {
  const { data, error, response } = await createAdminClient().DELETE('/clients/{clientId}/chat/conversations/{conversationId}/comments/{messageId}', {
    params: { path: { clientId, conversationId, messageId } },
  })
  if (!data?.state) throw refusal(response, error, 'The comment could not be discarded.')
  return data.state
}

/** Sends a message and starts a turn. Without a model, the default chat model of the client answers. */
export async function sendChatMessage(
  clientId: string,
  conversationId: string,
  message: { text: string; modelId: string | null; viewContext: ChatViewContext | null; agentId: string | null; skillId: string | null },
): Promise<ChatTurnAccepted> {
  const { data, error, response } = await createAdminClient().POST('/clients/{clientId}/chat/conversations/{conversationId}/messages', {
    params: { path: { clientId, conversationId } },
    body: message,
  })
  if (!response.ok || !data) throw refusal(response, error, 'The message could not be sent.')
  return { turnId: data.turnId!, eventsUrl: data.eventsUrl! }
}

/** Stops the queued or running turn of a conversation. Nothing happens when the conversation has none. */
export async function stopChatTurn(clientId: string, conversationId: string): Promise<void> {
  const { error, response } = await createAdminClient().POST('/clients/{clientId}/chat/conversations/{conversationId}/stop', {
    params: { path: { clientId, conversationId } },
  })
  if (!response.ok) throw refusal(response, error, 'The answer could not be stopped.')
}

/** The path of the event stream of a turn, as the answer to a message holds it in `eventsUrl`. */
export function chatTurnEventsUrl(clientId: string, conversationId: string, turnId: string): string {
  return `/clients/${encodeURIComponent(clientId)}/chat/conversations/${encodeURIComponent(conversationId)}/turns/${encodeURIComponent(turnId)}/events`
}

/**
 * Opens the event stream of a turn after the event with the number `after`. The request carries the session of the
 * console, which a browser EventSource cannot send.
 */
export async function openChatTurnEvents(eventsUrl: string, after: number, signal: AbortSignal): Promise<ReadableStream<Uint8Array> | null> {
  const response = await authedFetch(adminApiBaseUrl().replace(/\/+$/, '') + eventsUrl, {
    headers: { Accept: 'text/event-stream', 'Last-Event-ID': String(after) },
    signal,
  })
  // The turn ended, and the caller already received its final event.
  if (response.status === 204) return null
  if (!response.ok || !response.body) {
    throw refusal(response, await response.json().catch(() => null), 'The answer could not be followed.')
  }

  return response.body
}
