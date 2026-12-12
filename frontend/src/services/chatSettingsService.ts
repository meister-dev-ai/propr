// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'
import { chatUnlicensedMessageOf } from '@/features/chat/chatLicense'

export type ChatSettings = components['schemas']['ChatSettings']
export type ChatModelCandidate = components['schemas']['ChatModelCandidate']
export type ChatModelSelection = components['schemas']['ChatModelSelection']
export type ChatScopeSelection = components['schemas']['ChatScopeSelection']
export type ChatScopeRequest = components['schemas']['ChatScopeRequest']
export type ChatScmScopeSelection = components['schemas']['ChatScmScopeSelection']
export type ChatScopeCandidate = components['schemas']['ChatScopeCandidate']
export type ChatRepository = components['schemas']['ChatRepository']
export type ChatProCursorSourceCandidate = components['schemas']['ChatProCursorSourceCandidate']
export type ChatScmScopeMode = components['schemas']['ChatScmScopeMode']
export type ChatProCursorSourceMode = components['schemas']['ChatProCursorSourceMode']
export type ChatPolicy = components['schemas']['ChatPolicy']
export type ConnectionChatUse = components['schemas']['ConnectionChatUse']

/** The body of a replacement of the chat settings: the chat models and the chat scope, which ProPR replaces together. */
export interface ChatSettingsReplacement {
  models: ChatModelSelection[]
  scope: ChatScopeRequest
}

/**
 * A refused request of the chat settings. `message` is the text of the API, `code` the code of the refusal such as
 * `chat_disabled`, and `unlicensedMessage` the message of the license when the installation lacks the capability
 * `ai-chat`.
 */
export class ChatSettingsError extends Error {
  readonly status: number
  readonly code: string | null
  readonly unlicensedMessage: string | null

  constructor(message: string, status: number, code: string | null, unlicensedMessage: string | null) {
    super(message)
    this.name = 'ChatSettingsError'
    this.status = status
    this.code = code
    this.unlicensedMessage = unlicensedMessage
  }
}

function refusal(response: Response, error: unknown, fallback: string): ChatSettingsError {
  const unlicensed = chatUnlicensedMessageOf(response.status, error)
  const code = error && typeof error === 'object' && typeof (error as { code?: unknown }).code === 'string'
    ? (error as { code: string }).code
    : null
  return new ChatSettingsError(unlicensed ?? getApiErrorMessage(error, fallback), response.status, code, unlicensed)
}

/** Reads the chat models, the chat scope and the candidates of both for a client. Needs the role Client administrator. */
export async function getChatSettings(clientId: string): Promise<ChatSettings> {
  const { data, error, response } = await createAdminClient().GET('/clients/{clientId}/chat/settings', {
    params: { path: { clientId } },
  })
  if (!response.ok || !data) {
    throw refusal(response, error, 'The chat settings could not be loaded.')
  }

  return data as ChatSettings
}

/** Replaces the chat models and the chat scope of a client and returns the settings after the replacement. */
export async function replaceChatSettings(clientId: string, body: ChatSettingsReplacement): Promise<ChatSettings> {
  const { data, error, response } = await createAdminClient().PUT('/clients/{clientId}/chat/settings', {
    params: { path: { clientId } },
    body,
  })
  if (!response.ok || !data) {
    throw refusal(response, error, 'The chat settings could not be saved.')
  }

  return data as ChatSettings
}

/** Allows or forbids chat on a tenant AI connection. Needs the role Tenant administrator. */
export async function setConnectionChatUse(tenantId: string, connectionId: string, allowed: boolean): Promise<ConnectionChatUse> {
  const { data, error, response } = await createAdminClient().PUT('/tenants/{tenantId}/ai-connections/{connectionId}/chat-use', {
    params: { path: { tenantId, connectionId } },
    body: { allowed },
  })
  if (!response.ok || !data) {
    throw refusal(response, error, 'The chat permission of the connection could not be saved.')
  }

  return data as ConnectionChatUse
}

export type TenantAiConnection = components['schemas']['AiConnectionDto']

/** Lists the AI connections of a tenant with their chat permission. Needs the role Tenant administrator. */
export async function listTenantChatConnections(tenantId: string): Promise<TenantAiConnection[]> {
  const { data, error, response } = await createAdminClient().GET('/tenants/{tenantId}/ai-connections', {
    params: { path: { tenantId } },
  })
  if (!response.ok) {
    throw refusal(response, error, 'The AI connections of the tenant could not be loaded.')
  }

  return (data as TenantAiConnection[] | undefined) ?? []
}
