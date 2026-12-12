// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// The chat settings of the mock installation: the chat policy and the retention period of a tenant, the chat permission
// of a tenant AI connection, the chat models and the chat scope of a client, and the chat availability. The handlers
// check a request as ProPR does and answer with its messages, so the pages show the refusals that the API sends.
//
// The installation runs with CHAT_ALLOWED_BY_DEFAULT off and CHAT_RETENTION_DAYS 30, as an installation does without
// these variables, so a tenant that follows the installation default forbids chat until a tenant administrator allows
// it. The stored settings stay in the session storage of the browser, so a reload of the page finds them again.
//
// The capability `ai-chat` covers the chat. The mock offers it while the mock installation has a license and no
// override turns it off. POST {base}/__mock/chat/license?enabled=false stands for a license that does not include the
// chat, and enabled=true takes that back. Without the capability, the availability answers `chat_unlicensed` with the
// message of the capability, and every write answers 409 with the payload of an unavailable capability before it reads
// the body, as ProPR answers it. Reading the chat settings of a client stays available.
//
// POST {base}/__mock/chat/index-removal?scopeId=…&repositoryId=… removes a repository from the pull request index of the
// mock, as when a repository leaves the pull request list of the client. A stored chat scope keeps it until the next save.

import { http, HttpResponse } from 'msw'

/** The key of the capability. */
export const AI_CHAT_KEY = 'ai-chat'

/** The message of a license that does not include the chat, as ProPR words it. */
export const CHAT_NOT_IN_LICENSE_MESSAGE = "This installation's license does not cover the AI chat. A license that includes it is required."

/** The message of an installation without a license, as ProPR words it. */
export const CHAT_COMMERCIAL_REQUIRED_MESSAGE =
  'A commercial license is required to use the AI chat in ProPR, including in self-hosted deployments.'

/** The value of CHAT_ALLOWED_BY_DEFAULT in the mock installation. */
export const MOCK_CHAT_ALLOWED_BY_DEFAULT = false

/** The value of CHAT_RETENTION_DAYS in the mock installation. */
export const MOCK_CHAT_RETENTION_DAYS = 30

const MAX_MESSAGE_CHARACTERS = 16_000

const CHAT_DISABLED_MESSAGE =
  'The tenant of this client does not allow chat. A tenant administrator allows it in the settings of the tenant.'
const MEMBERSHIP_REQUIRED_MESSAGE =
  'Chat needs a membership in this client. A platform administrator or tenant administrator chats only through an own membership.'
const CHAT_ROLE_MESSAGE = 'Chat needs the role Client user or Client administrator in this client.'
const NO_CHAT_MODEL_MESSAGE =
  'This client has no chat model. A client administrator selects chat models in the chat settings of the client.'
const SCOPE_EMPTY_MESSAGE =
  'The chat scope of this client contains no SCM scope and no ProCursor source. A client administrator sets the scope in the chat settings of the client.'

type ChatPolicy = 'installationDefault' | 'allowed' | 'forbidden'
type ScmMode = 'all' | 'selected'
type SourceMode = 'all' | 'selected' | 'none'

interface Repository {
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
  displayPath: string
}

interface StoredModel {
  configuredModelId: string
  connectionId: string
  isDefault: boolean
  reasoningLevel: string | null
}

interface StoredScope {
  scmScopeMode: ScmMode
  scmScopes: { scopeId: string; repositories: Repository[] }[]
  proCursorSourceMode: SourceMode
  proCursorSourceIds: string[]
}

interface StoredClient {
  models: StoredModel[]
  scope: StoredScope
  updatedAt: string | null
}

interface ChatMockState {
  clients: Record<string, StoredClient>
  connectionChatUse: Record<string, boolean>
  tenants: Record<string, { chatPolicy: ChatPolicy; chatRetentionDays: number | null }>
  licenseExcluded: boolean
  /** The repositories that left the pull request index, as `scopeId|repositoryId`. */
  removedRepositories: string[]
}

/** The availability and message of the capability, as the licensing mocks of the installation resolve it. */
export interface MockChatCapability {
  isAvailable: boolean
  message: string | null
  reason?: string | null
}

/**
 * The data of the mock installation that the chat reads. The handlers of the installation register them, so this module
 * reads the connections, scopes and sources that the other pages show.
 */
export interface ChatMockSources {
  clientConnections: (clientId: string) => any[]
  tenantConnections: (tenantId: string) => any[]
  tenantIdOfClient: (clientId: string) => string | null
  scmConnections: (clientId: string) => any[]
  /** The SCM scopes of a connection, as the provider scopes endpoint of the client lists them. */
  scmScopes: (clientId: string, connectionId: string) => any[]
  proCursorSources: (clientId: string) => any[]
  /** The stored role of the caller of the request in the client: -1 viewer, 0 user, 1 administrator, or null. */
  memberRole: (request: Request, clientId: string) => number | null
  proCursorConfigured: () => boolean
}

let sources: ChatMockSources = {
  clientConnections: () => [],
  tenantConnections: () => [],
  tenantIdOfClient: () => null,
  scmConnections: () => [],
  scmScopes: () => [],
  proCursorSources: () => [],
  memberRole: () => null,
  proCursorConfigured: () => true,
}

/** Registers the data of the mock installation. */
export function registerChatMockSources(next: ChatMockSources): void {
  sources = next
}

/**
 * The repositories that the pull request index of the mock lists under each SCM scope of the mock clients. The chat
 * offers them for an organization scope. A repository that the mock pull request list shows carries the coordinates of
 * that list, so a restriction to it matches the repository as the list identifies it.
 */
const INDEXED_REPOSITORIES: Record<string, Repository[]> = {
  'provider-scope-ado-1': [
    { providerScopePath: 'https://dev.azure.com/meister-dev', providerProjectKey: 'project-platform', repositoryId: 'repo-propr', displayPath: 'Platform/propr' },
    { providerScopePath: 'https://dev.azure.com/meister-dev', providerProjectKey: 'project-platform', repositoryId: 'repo-mock-ai', displayPath: 'Platform/propr-mock-ai' },
    { providerScopePath: 'https://dev.azure.com/meister-dev', providerProjectKey: 'project-platform', repositoryId: 'repo-website', displayPath: 'Platform/website' },
  ],
  'provider-scope-ado-acme': [
    { providerScopePath: 'https://dev.azure.com/acme', providerProjectKey: 'Shop', repositoryId: 'backend-service', displayPath: 'Shop/backend-service' },
    { providerScopePath: 'https://dev.azure.com/acme', providerProjectKey: 'Shop', repositoryId: 'frontend', displayPath: 'Shop/frontend' },
  ],
  'provider-scope-github-1': [
    { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '101', displayPath: 'acme/shop' },
    { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '102', displayPath: 'acme/billing' },
    { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '103', displayPath: 'acme/web' },
  ],
}

const STATE_KEY = 'propr.mock.chatSettings'
let memory: ChatMockState | null = null

function emptyState(): ChatMockState {
  return { clients: {}, connectionChatUse: {}, tenants: {}, licenseExcluded: false, removedRepositories: [] }
}

function readState(): ChatMockState {
  try {
    const raw = globalThis.sessionStorage?.getItem(STATE_KEY)
    if (raw) return { ...emptyState(), ...(JSON.parse(raw) as Partial<ChatMockState>) }
    if (globalThis.sessionStorage) return emptyState()
  } catch {
    // The memory holds the state when the session storage refuses access.
  }

  return memory ?? emptyState()
}

function writeState(state: ChatMockState): void {
  memory = state
  try {
    globalThis.sessionStorage?.setItem(STATE_KEY, JSON.stringify(state))
  } catch {
    // The memory holds the state when the session storage refuses access.
  }
}

function change(update: (state: ChatMockState) => void): void {
  const state = readState()
  update(state)
  writeState(state)
}

/** Forgets every stored chat setting and the license switch. */
export function resetChatMockState(): void {
  memory = null
  try {
    globalThis.sessionStorage?.removeItem(STATE_KEY)
  } catch {
    // Nothing is stored when the session storage refuses access.
  }
}

/** Whether the license of the mock installation includes the chat, which the switch decides. */
export function mockChatIncluded(): boolean {
  return !readState().licenseExcluded
}

// The resolver of the capability. The licensing mocks of the installation register theirs, which applies the license
// and the overrides; without one, the switch alone decides.
let resolveCapability: () => MockChatCapability = () => ({
  isAvailable: mockChatIncluded(),
  message: mockChatIncluded() ? null : CHAT_NOT_IN_LICENSE_MESSAGE,
  reason: mockChatIncluded() ? null : 'notInLicense',
})

/** Registers how the licensing mocks of the installation resolve the capability. */
export function registerMockChatCapability(resolver: () => MockChatCapability): void {
  resolveCapability = resolver
}

/** The answer of a write without the capability, or null while the capability is available. */
function unlicensedWrite() {
  const capability = resolveCapability()
  if (capability.isAvailable) return null
  return HttpResponse.json(
    {
      error: 'premium_feature_unavailable',
      feature: AI_CHAT_KEY,
      message: capability.message ?? CHAT_COMMERCIAL_REQUIRED_MESSAGE,
      reason: capability.reason ?? 'noLicense',
    },
    { status: 409 },
  )
}

/** The chat fields of a tenant, as the tenant answer carries them. */
export function mockTenantChatFields(tenantId: string) {
  const stored = readState().tenants[tenantId]
  return {
    chatPolicy: stored?.chatPolicy ?? 'installationDefault',
    chatRetentionDays: stored?.chatRetentionDays ?? null,
    installationDefaultAllowsChat: MOCK_CHAT_ALLOWED_BY_DEFAULT,
    installationChatRetentionDays: MOCK_CHAT_RETENTION_DAYS,
  }
}

/**
 * Applies the chat fields of a tenant patch. Returns the answer of a refused patch, or null when the patch holds no chat
 * field or ProPR would store it. ProPR checks the license before the values, and a refused patch changes no field.
 */
export function refuseMockTenantChatPatch(body: { chatPolicy?: unknown; chatRetentionDays?: unknown }) {
  const policy = body.chatPolicy
  const days = body.chatRetentionDays
  if ((policy === undefined || policy === null) && (days === undefined || days === null)) return null

  const unlicensed = unlicensedWrite()
  if (unlicensed) return unlicensed

  const errors: Record<string, string[]> = {}
  if (policy !== undefined && policy !== null && !['installationDefault', 'allowed', 'forbidden'].includes(String(policy))) {
    errors.ChatPolicy = ['ChatPolicy must be one of installationDefault, allowed or forbidden.']
  }

  if (days !== undefined && days !== null && !(days === 0 || (Number.isInteger(days) && Number(days) >= 1 && Number(days) <= 365))) {
    errors.ChatRetentionDays = ['ChatRetentionDays must be between 1 and 365, or 0 for the installation value.']
  }

  return Object.keys(errors).length > 0
    ? HttpResponse.json({ title: 'One or more validation errors occurred.', status: 400, errors }, { status: 400 })
    : null
}

/** Stores the chat fields of a tenant patch that {@link refuseMockTenantChatPatch} accepted. */
export function applyMockTenantChatPatch(tenantId: string, body: { chatPolicy?: ChatPolicy | null; chatRetentionDays?: number | null }): void {
  change((state) => {
    const current = state.tenants[tenantId] ?? { chatPolicy: 'installationDefault', chatRetentionDays: null }
    state.tenants[tenantId] = {
      chatPolicy: body.chatPolicy ?? current.chatPolicy,
      chatRetentionDays: body.chatRetentionDays === undefined || body.chatRetentionDays === null
        ? current.chatRetentionDays
        : body.chatRetentionDays === 0 ? null : body.chatRetentionDays,
    }
  })
}

/** The chat permission of a tenant connection, as the connection answer carries it. */
export function mockConnectionChatUse(connectionId: string): boolean {
  return readState().connectionChatUse[connectionId] === true
}

function allowsChat(policy: ChatPolicy): boolean {
  return policy === 'allowed' || (policy === 'installationDefault' && MOCK_CHAT_ALLOWED_BY_DEFAULT)
}

function retentionOf(tenantId: string | null): number {
  return (tenantId ? mockTenantChatFields(tenantId).chatRetentionDays : null) ?? MOCK_CHAT_RETENTION_DAYS
}

function policyOf(tenantId: string | null): ChatPolicy {
  return tenantId ? mockTenantChatFields(tenantId).chatPolicy : 'installationDefault'
}

function storedClient(clientId: string): StoredClient {
  return readState().clients[clientId] ?? {
    models: [],
    scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'all', proCursorSourceIds: [] },
    updatedAt: null,
  }
}

function byName<T>(items: T[], name: (item: T) => string): T[] {
  return [...items].sort((left, right) => name(left).localeCompare(name(right), undefined, { sensitivity: 'base' }))
}

// The rules of ProPR for a chat model, in the order in which ProPR checks them.
function refusalOf(connection: any, model: any, clientId: string, tenantId: string | null): string | null {
  if (!model.supportsChat) return 'The model does not support chat.'
  if (model.supportsToolUse === false) return 'The model does not support tool calls.'
  if (connection.tenantId) {
    if (connection.tenantId !== tenantId) return 'The connection belongs to another tenant.'
    if (!mockConnectionChatUse(connection.id)) return 'The tenant does not allow chat on this connection.'
  } else if (String(connection.clientId) !== clientId) {
    return 'The connection belongs to another client.'
  } else if (!connection.isActive) {
    return 'The connection is not active.'
  }

  if (connection.verification?.status !== 'verified') return 'The connection is not verified.'
  return null
}

function modelCandidates(clientId: string) {
  const tenantId = sources.tenantIdOfClient(clientId)
  const rows = new Map(storedClient(clientId).models.map((row) => [row.configuredModelId, row]))
  const connections = [
    ...byName(sources.clientConnections(clientId), (connection) => connection.displayName ?? ''),
    ...byName(tenantId ? sources.tenantConnections(tenantId) : [], (connection) => connection.displayName ?? ''),
  ]
  const candidates = []
  for (const connection of connections) {
    for (const model of byName(connection.configuredModels ?? [], (entry: any) => entry.displayName ?? '')) {
      const row = rows.get(model.id)
      if (!model.supportsChat && !row) continue
      const reason = refusalOf(connection, model, clientId, tenantId)
      candidates.push({
        configuredModelId: model.id,
        name: model.displayName || model.remoteModelId,
        remoteModelId: model.remoteModelId,
        connectionId: connection.id,
        connectionName: connection.displayName,
        providerFamily: connection.providerKind,
        tenantConnection: Boolean(connection.tenantId),
        selectable: reason === null,
        reason,
        selected: Boolean(row),
        isDefault: row?.isDefault ?? false,
        reasoningLevel: row?.reasoningLevel ?? null,
        defaultReasoningLevel: model.defaultReasoningLevel ?? null,
        reasoningLevels: model.reasoningLevels ?? null,
        contextTokens: model.maxInputTokens || model.maxContextTokens || 128000,
      })
    }
  }

  return candidates
}

function scopeCandidates(clientId: string) {
  const removed = new Set(readState().removedRepositories)
  return sources.scmConnections(clientId)
    .filter((connection) => connection.isActive)
    .flatMap((connection) => sources.scmScopes(clientId, connection.id)
      .filter((scope) => scope.isEnabled)
      .map((scope) => ({
        scopeId: scope.id,
        connectionId: connection.id,
        connectionDisplayName: connection.displayName,
        provider: connection.providerFamily,
        scopeType: scope.scopeType,
        scopePath: scope.scopePath,
        displayName: scope.displayName,
        repositories: (INDEXED_REPOSITORIES[scope.id] ?? [])
          .filter((repository) => !removed.has(`${scope.id}|${repository.repositoryId}`))
          .map((repository) => ({ ...repository })),
      })))
}

// The enabled ProCursor sources of the client. ProPR offers, accepts and counts only these.
function sourceCandidates(clientId: string) {
  return sources.proCursorSources(clientId).filter((source) => source.isEnabled !== false).map((source) => ({
    sourceId: source.sourceId,
    displayName: source.displayName,
    sourceKind: source.sourceKind,
  }))
}

function settingsOf(clientId: string) {
  const tenantId = sources.tenantIdOfClient(clientId)
  const policy = policyOf(tenantId)
  const allowed = allowsChat(policy)
  const proCursorAvailable = sources.proCursorConfigured()
  const stored = storedClient(clientId)
  return {
    chatAllowed: allowed,
    tenantPolicy: policy,
    installationDefaultAllowsChat: MOCK_CHAT_ALLOWED_BY_DEFAULT,
    retentionDays: retentionOf(tenantId),
    models: allowed ? modelCandidates(clientId) : [],
    scope: allowed ? stored.scope : null,
    scopeCandidates: allowed ? scopeCandidates(clientId) : [],
    proCursorAvailable,
    proCursorSources: allowed && proCursorAvailable ? sourceCandidates(clientId) : [],
    updatedAt: stored.updatedAt,
    updatedByUserId: null,
  }
}

function sameRepository(left: Partial<Repository>, right: Partial<Repository>): boolean {
  return left.providerScopePath === right.providerScopePath
    && left.providerProjectKey === right.providerProjectKey
    && left.repositoryId === right.repositoryId
}

function invalid(error: string) {
  return HttpResponse.json({ error, code: null }, { status: 400 })
}

// Checks a replacement as ProPR does and returns the refusal, or the models and scope to store.
function checkReplacement(clientId: string, body: any): { error: string } | { models: StoredModel[]; scope: StoredScope } {
  if (!body || body.models === undefined || body.models === null || !body.scope || typeof body.scope !== 'object') {
    return { error: 'models and scope are required.' }
  }

  // ProPR cannot bind a collection that is no array, so it answers with the fields it could not read.
  const scope = body.scope
  const notArray = (value: unknown) => value !== undefined && value !== null && !Array.isArray(value)
  const unreadableCollections = [
    ...(notArray(body.models) ? ['models'] : []),
    ...(notArray(scope.scmScopes) ? ['scope.scmScopes'] : []),
    ...(Array.isArray(scope.scmScopes)
      ? scope.scmScopes.flatMap((entry: any, index: number) =>
        entry && typeof entry === 'object' && notArray(entry.repositories) ? [`scope.scmScopes[${index}].repositories`] : [])
      : []),
    ...(notArray(scope.proCursorSourceIds) ? ['scope.proCursorSourceIds'] : []),
  ]
  if (unreadableCollections.length > 0) {
    return { error: `The request body cannot be read. Check the fields: ${unreadableCollections.join(', ')}.` }
  }

  if (body.models.some((entry: unknown) => entry === null || typeof entry !== 'object')) return { error: 'An entry of models is empty.' }
  const unreadable = [
    ...(scope.scmScopeMode !== undefined && scope.scmScopeMode !== null && !['all', 'selected'].includes(scope.scmScopeMode) ? ['scope.scmScopeMode'] : []),
    ...(scope.proCursorSourceMode !== undefined && scope.proCursorSourceMode !== null && !['all', 'selected', 'none'].includes(scope.proCursorSourceMode) ? ['scope.proCursorSourceMode'] : []),
  ]
  if (unreadable.length > 0) return { error: `The request body cannot be read. Check the fields: ${unreadable.join(', ')}.` }
  if (!scope.scmScopeMode) return { error: 'scope.scmScopeMode is required: all or selected.' }
  if (!scope.proCursorSourceMode) return { error: 'scope.proCursorSourceMode is required: all, selected or none.' }

  const selections = body.models as Array<{ configuredModelId?: string; isDefault?: boolean; reasoningLevel?: string | null }>
  if (selections.length > 0 && selections.filter((selection) => selection.isDefault === true).length !== 1) {
    return { error: 'Exactly one chat model must be the default.' }
  }

  const candidates = new Map(modelCandidates(clientId).map((candidate) => [candidate.configuredModelId, candidate]))
  const models: StoredModel[] = []
  for (const selection of selections) {
    const id = String(selection.configuredModelId ?? '')
    if (models.some((model) => model.configuredModelId === id)) return { error: `The model ${id} is listed twice.` }
    const candidate = candidates.get(id)
    if (!candidate) return { error: `The model ${id} is no model of an AI connection of this client or its tenant.` }
    if (!candidate.selectable) return { error: `The model '${candidate.name}' cannot be a chat model. ${candidate.reason}` }
    const level = typeof selection.reasoningLevel === 'string' && selection.reasoningLevel.trim()
      ? selection.reasoningLevel.trim().toLowerCase()
      : null
    const levels = candidate.reasoningLevels as string[] | null
    if (level && levels && !levels.includes(level)) {
      return {
        error: levels.length === 0
          ? `The model '${candidate.name}' accepts no reasoning level, so '${level}' cannot be chosen for it.`
          : `The model '${candidate.name}' does not accept the reasoning level '${level}'. It accepts ${levels.join(', ')}.`,
      }
    }

    models.push({ configuredModelId: id, connectionId: candidate.connectionId, isDefault: selection.isDefault === true, reasoningLevel: level })
  }

  const entries = (scope.scmScopes ?? []) as Array<{ scopeId?: string; repositories?: Partial<Repository>[] | null } | null>
  const sourceIds = (scope.proCursorSourceIds ?? []) as string[]
  if (scope.scmScopeMode !== 'selected' && entries.length > 0) return { error: 'List SCM scopes only when scmScopeMode is selected.' }
  if (scope.proCursorSourceMode !== 'selected' && sourceIds.length > 0) {
    return { error: 'List ProCursor sources only when proCursorSourceMode is selected.' }
  }

  const scopes = new Map(scopeCandidates(clientId).map((candidate) => [candidate.scopeId, candidate]))
  const scmScopes: StoredScope['scmScopes'] = []
  for (const entry of entries) {
    if (!entry) return { error: 'An SCM scope entry is empty.' }
    const scopeId = String(entry.scopeId ?? '')
    if (scmScopes.some((listed) => listed.scopeId === scopeId)) return { error: `The SCM scope ${scopeId} is listed twice.` }
    const candidate = scopes.get(scopeId)
    if (!candidate) return { error: `The SCM scope ${scopeId} is no enabled scope of an active SCM connection of this client.` }
    const listed = entry.repositories ?? []
    if (listed.length > 0 && String(candidate.scopeType).toLowerCase() !== 'organization') {
      return { error: `The scope '${candidate.displayName}' is a repository scope, so it takes no list of repositories.` }
    }

    const repositories: Repository[] = []
    for (const repository of listed) {
      if (!repository) return { error: 'A repository entry is empty.' }
      if (repositories.some((known) => sameRepository(known, repository))) {
        return { error: `The repository ${repository.repositoryId} is listed twice in the scope '${candidate.displayName}'.` }
      }

      const indexed = candidate.repositories.find((known) => sameRepository(known, repository))
      if (!indexed) {
        return { error: `The pull request index lists no repository ${repository.repositoryId} under the scope '${candidate.displayName}'.` }
      }

      repositories.push(indexed)
    }

    scmScopes.push({ scopeId, repositories })
  }

  const known = new Set(sourceCandidates(clientId).map((source) => source.sourceId))
  const listedSources: string[] = []
  for (const sourceId of sourceIds) {
    if (listedSources.includes(sourceId)) return { error: `The ProCursor source ${sourceId} is listed twice.` }
    if (!known.has(sourceId)) return { error: `The ProCursor source ${sourceId} is no enabled ProCursor source of this client.` }
    listedSources.push(sourceId)
  }

  return {
    models,
    scope: { scmScopeMode: scope.scmScopeMode, scmScopes, proCursorSourceMode: scope.proCursorSourceMode, proCursorSourceIds: listedSources },
  }
}

/** The availability of the chat for the caller of a request, as the API answers it. */
export function mockChatAvailability(request: Request, clientId: string) {
  const tenantId = sources.tenantIdOfClient(clientId)
  const retentionDays = retentionOf(tenantId)
  const refused = (code: string, message: string) => ({
    available: false, code, message, models: [], scope: null, maxMessageCharacters: MAX_MESSAGE_CHARACTERS, retentionDays,
  })

  const capability = resolveCapability()
  if (!capability.isAvailable) return refused('chat_unlicensed', capability.message ?? CHAT_COMMERCIAL_REQUIRED_MESSAGE)
  if (!allowsChat(policyOf(tenantId))) return refused('chat_disabled', CHAT_DISABLED_MESSAGE)
  const role = sources.memberRole(request, clientId)
  if (role === null) return refused('membership_required', MEMBERSHIP_REQUIRED_MESSAGE)
  if (role < 0) return refused('chat_role', CHAT_ROLE_MESSAGE)

  const models = modelCandidates(clientId)
    .filter((candidate) => candidate.selected && candidate.selectable)
    .sort((left, right) => Number(right.isDefault) - Number(left.isDefault))
    .map((candidate) => ({
      id: candidate.configuredModelId,
      name: candidate.name,
      providerFamily: candidate.providerFamily,
      isDefault: candidate.isDefault,
      connectionId: candidate.connectionId,
      connectionName: candidate.connectionName,
    }))

  const stored = storedClient(clientId).scope
  const candidates = scopeCandidates(clientId)
  const resolved = stored.scmScopeMode === 'all'
    ? candidates.map((candidate) => ({ candidate, repositories: candidate.repositories }))
    : stored.scmScopes.flatMap((entry) => {
      const candidate = candidates.find((known) => known.scopeId === entry.scopeId)
      if (!candidate) return []
      const repositories = entry.repositories.length === 0
        ? candidate.repositories
        : candidate.repositories.filter((repository) => entry.repositories.some((listed) => sameRepository(listed, repository)))
      return [{ candidate, repositories }]
    })
  const repositoryKeys = new Set(resolved.flatMap(({ candidate, repositories }) =>
    repositories.map((repository) => `${candidate.connectionId}|${repository.providerScopePath}|${repository.providerProjectKey}|${repository.repositoryId}`)))
  const enabledSources = sources.proCursorConfigured() ? sourceCandidates(clientId) : []
  const proCursorSources = stored.proCursorSourceMode === 'all'
    ? enabledSources.length
    : stored.proCursorSourceMode === 'selected'
      ? enabledSources.filter((source) => stored.proCursorSourceIds.includes(source.sourceId)).length
      : 0
  const scope = { scmScopes: resolved.length, repositories: repositoryKeys.size, proCursorSources }
  const base = { models, scope, maxMessageCharacters: MAX_MESSAGE_CHARACTERS, retentionDays }

  if (models.length === 0) return { ...base, available: false, code: 'no_chat_model', message: NO_CHAT_MODEL_MESSAGE, models: [] }
  if (scope.scmScopes === 0 && scope.proCursorSources === 0) {
    return { ...base, available: false, code: 'scope_empty', message: SCOPE_EMPTY_MESSAGE }
  }

  return { ...base, available: true, code: null, message: null }
}

/** The handlers of the chat settings and of the license switch. */
export function chatSettingsHandlers(base: string) {
  return [
    http.post(`${base}/__mock/chat/license`, ({ request }) => {
      const enabled = new URL(request.url).searchParams.get('enabled') !== 'false'
      change((state) => {
        state.licenseExcluded = !enabled
      })
      return HttpResponse.json({ enabled })
    }),

    http.post(`${base}/__mock/chat/index-removal`, ({ request }) => {
      const query = new URL(request.url).searchParams
      const entry = `${query.get('scopeId') ?? ''}|${query.get('repositoryId') ?? ''}`
      change((state) => {
        state.removedRepositories = [...state.removedRepositories.filter((known) => known !== entry), entry]
      })
      return HttpResponse.json({ removed: entry })
    }),

    http.get(`${base}/clients/:clientId/chat/settings`, ({ params }) => HttpResponse.json(settingsOf(String(params.clientId)))),

    http.put(`${base}/clients/:clientId/chat/settings`, async ({ params, request }) => {
      const clientId = String(params.clientId)
      const unlicensed = unlicensedWrite()
      if (unlicensed) return unlicensed
      if (!allowsChat(policyOf(sources.tenantIdOfClient(clientId)))) {
        return HttpResponse.json({ error: CHAT_DISABLED_MESSAGE, code: 'chat_disabled' }, { status: 403 })
      }

      let body: unknown
      try {
        body = await request.json()
      } catch {
        return invalid('The request body cannot be read.')
      }

      const checked = checkReplacement(clientId, body)
      if ('error' in checked) return invalid(checked.error)
      change((state) => {
        state.clients[clientId] = { models: checked.models, scope: checked.scope, updatedAt: new Date().toISOString() }
      })
      return HttpResponse.json(settingsOf(clientId))
    }),

    http.put(`${base}/tenants/:tenantId/ai-connections/:connectionId/chat-use`, async ({ params, request }) => {
      const unlicensed = unlicensedWrite()
      if (unlicensed) return unlicensed
      const body = await request.json().catch(() => null) as { allowed?: unknown } | null
      if (typeof body?.allowed !== 'boolean') return invalid('allowed is required.')
      const tenantId = String(params.tenantId)
      const connectionId = String(params.connectionId)
      if (!sources.tenantConnections(tenantId).some((connection) => connection.id === connectionId && connection.tenantId === tenantId)) {
        return HttpResponse.json({ error: 'The tenant owns no AI connection with this identifier.', code: null }, { status: 404 })
      }

      const allowed = body.allowed
      change((state) => {
        state.connectionChatUse[connectionId] = allowed
      })
      return HttpResponse.json({ connectionId, allowed })
    }),
  ]
}
