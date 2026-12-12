// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'

export type AiDefinition = components['schemas']['AiDefinition']
export type AiDefinitionSummary = components['schemas']['AiDefinitionSummary']
export type AiDefinitionContent = components['schemas']['AiDefinitionContent']
export type AiDefinitionContentRequest = components['schemas']['AiDefinitionContentRequest']
export type AiDefinitionKind = components['schemas']['AiDefinitionKind']
export type AiDefinitionVersionSummary = components['schemas']['AiDefinitionVersionSummary']
export type ChatToolGroup = components['schemas']['ChatToolGroup']

/** The tenant or the client whose definitions a page manages. */
export interface AiDefinitionOwner {
  kind: 'tenant' | 'client'
  id: string
}

/**
 * A refused request for a definition. `message` is the text of the API, `code` the code of the refusal such as
 * `definition_changed`, and `feature` the capability that the license does not cover.
 */
export class AiDefinitionError extends Error {
  readonly status: number
  readonly code: string | null
  readonly feature: string | null

  constructor(message: string, status: number, code: string | null = null, feature: string | null = null) {
    super(message)
    this.name = 'AiDefinitionError'
    this.status = status
    this.code = code
    this.feature = feature
  }
}

interface Answer<T> {
  data?: T
  error?: unknown
  response: Response
}

function refusal(answer: Answer<unknown>, fallback: string): AiDefinitionError {
  const { status } = answer.response
  const payload = (answer.error && typeof answer.error === 'object' ? answer.error : {}) as Record<string, unknown>
  if (status === 409 && payload.error === 'premium_feature_unavailable') {
    const message = typeof payload.message === 'string' && payload.message.trim() ? payload.message.trim() : fallback
    return new AiDefinitionError(message, status, null, typeof payload.feature === 'string' ? payload.feature : null)
  }

  return new AiDefinitionError(getApiErrorMessage(answer.error, fallback), status, typeof payload.code === 'string' ? payload.code : null)
}

function result<T>(answer: Answer<T>, fallback: string): T {
  if (!answer.response.ok || !answer.data) throw refusal(answer, fallback)
  return answer.data
}

// The operations of a tenant and of a client have the same bodies and answers below different addresses.
const tenantPath = (owner: AiDefinitionOwner) => ({ tenantId: owner.id })
const clientPath = (owner: AiDefinitionOwner) => ({ clientId: owner.id })

/** Lists the definitions of the owner. The list of a client also holds those of its tenant and the skills of ProPR. */
export async function listAiDefinitions(owner: AiDefinitionOwner): Promise<AiDefinitionSummary[]> {
  const api = createAdminClient()
  const answer = owner.kind === 'tenant'
    ? await api.GET('/tenants/{tenantId}/ai-definitions', { params: { path: tenantPath(owner) } })
    : await api.GET('/clients/{clientId}/ai-definitions', { params: { path: clientPath(owner) } })
  return result(answer, 'The definitions could not be loaded.').definitions ?? []
}

/** Reads a definition with the content of its newest version. */
export async function getAiDefinition(owner: AiDefinitionOwner, definitionId: string): Promise<AiDefinition> {
  const api = createAdminClient()
  const answer = owner.kind === 'tenant'
    ? await api.GET('/tenants/{tenantId}/ai-definitions/{definitionId}', { params: { path: { ...tenantPath(owner), definitionId } } })
    : await api.GET('/clients/{clientId}/ai-definitions/{definitionId}', { params: { path: { ...clientPath(owner), definitionId } } })
  return result(answer, 'The definition could not be loaded.')
}

export async function createAiDefinition(
  owner: AiDefinitionOwner,
  kind: AiDefinitionKind,
  content: AiDefinitionContentRequest,
  enabled: boolean,
): Promise<AiDefinition> {
  const api = createAdminClient()
  const body = { kind, content, enabled }
  const answer = owner.kind === 'tenant'
    ? await api.POST('/tenants/{tenantId}/ai-definitions', { params: { path: tenantPath(owner) }, body })
    : await api.POST('/clients/{clientId}/ai-definitions', { params: { path: clientPath(owner) }, body })
  return result(answer, 'The definition could not be saved.')
}

/**
 * Replaces a definition. `version` is the version that the editor read, and ProPR refuses the save with
 * `definition_changed` when a newer one exists. Without `enabled`, the stored value stays.
 */
export async function replaceAiDefinition(
  owner: AiDefinitionOwner,
  definitionId: string,
  version: number,
  content: AiDefinitionContentRequest,
  enabled?: boolean,
): Promise<AiDefinition> {
  const api = createAdminClient()
  const body = { version, content, enabled }
  const answer = owner.kind === 'tenant'
    ? await api.PUT('/tenants/{tenantId}/ai-definitions/{definitionId}', { params: { path: { ...tenantPath(owner), definitionId } }, body })
    : await api.PUT('/clients/{clientId}/ai-definitions/{definitionId}', { params: { path: { ...clientPath(owner), definitionId } }, body })
  return result(answer, 'The definition could not be saved.')
}

export async function deleteAiDefinition(owner: AiDefinitionOwner, definitionId: string): Promise<void> {
  const api = createAdminClient()
  const answer = owner.kind === 'tenant'
    ? await api.DELETE('/tenants/{tenantId}/ai-definitions/{definitionId}', { params: { path: { ...tenantPath(owner), definitionId } } })
    : await api.DELETE('/clients/{clientId}/ai-definitions/{definitionId}', { params: { path: { ...clientPath(owner), definitionId } } })
  if (!answer.response.ok) throw refusal(answer, 'The definition could not be deleted.')
}

/** Sets the order of all definitions of one kind that the owner has, and returns the list. */
export async function orderAiDefinitions(owner: AiDefinitionOwner, kind: AiDefinitionKind, definitionIds: string[]): Promise<AiDefinitionSummary[]> {
  const api = createAdminClient()
  const body = { kind, definitionIds }
  const answer = owner.kind === 'tenant'
    ? await api.PUT('/tenants/{tenantId}/ai-definitions/order', { params: { path: tenantPath(owner) }, body })
    : await api.PUT('/clients/{clientId}/ai-definitions/order', { params: { path: clientPath(owner) }, body })
  return result(answer, 'The order could not be saved.').definitions ?? []
}

/** Switches a skill or an agent of the tenant, or a skill of ProPR, on or off for a client. */
export async function setAiDefinitionAvailability(clientId: string, definitionId: string, available: boolean): Promise<AiDefinition> {
  const answer = await createAdminClient().PUT('/clients/{clientId}/ai-definitions/{definitionId}/availability', {
    params: { path: { clientId, definitionId } },
    body: { available },
  })
  return result(answer, 'The change could not be saved.')
}

/** Lists the saved versions of a definition, the newest first. */
export async function listAiDefinitionVersions(owner: AiDefinitionOwner, definitionId: string): Promise<AiDefinitionVersionSummary[]> {
  const api = createAdminClient()
  const answer = owner.kind === 'tenant'
    ? await api.GET('/tenants/{tenantId}/ai-definitions/{definitionId}/versions', { params: { path: { ...tenantPath(owner), definitionId } } })
    : await api.GET('/clients/{clientId}/ai-definitions/{definitionId}/versions', { params: { path: { ...clientPath(owner), definitionId } } })
  return result(answer, 'The versions could not be loaded.').versions ?? []
}

/** Reads the content of a saved version. */
export async function getAiDefinitionVersion(owner: AiDefinitionOwner, definitionId: string, version: number): Promise<AiDefinitionContent> {
  const api = createAdminClient()
  const answer = owner.kind === 'tenant'
    ? await api.GET('/tenants/{tenantId}/ai-definitions/{definitionId}/versions/{version}', {
      params: { path: { ...tenantPath(owner), definitionId, version } },
    })
    : await api.GET('/clients/{clientId}/ai-definitions/{definitionId}/versions/{version}', {
      params: { path: { ...clientPath(owner), definitionId, version } },
    })
  return result(answer, 'The version could not be loaded.')
}
