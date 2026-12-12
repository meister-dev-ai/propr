// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { repositoryKey, sameRepository } from '@/features/chat/clientChatSettingsDraft'
import type {
  AiDefinitionContent,
  AiDefinitionContentRequest,
  AiDefinitionKind,
  AiDefinitionSummary,
  ChatToolGroup,
} from '@/services/aiDefinitionsService'
import type { ChatRepository, ChatSettings, TenantAiConnection } from '@/services/chatSettingsService'

/** The licensed capability that agents need in addition to the AI chat. */
export const AI_TASKS_CAPABILITY = 'ai-tasks'

/** A model that an agent can prefer. */
export interface AiModelChoice {
  id: string
  name: string
  connectionName: string
  reasoningLevels: string[] | null
  defaultReasoningLevel: string | null
  /** The tokens that the model accepts as input, or null when they are not known. */
  contextTokens: number | null
}

/** What an editor offers for the definitions of one tenant or one client. */
export interface AiDefinitionChoices {
  /** The repositories that an instruction can be bound to. A tenant has none. */
  repositories: ChatRepository[]
  models: AiModelChoice[]
  /** Whether the models are still being read, so a stored model that is not in the list can still be available. */
  modelsLoading?: boolean
  proCursorAvailable: boolean
}

/** The repositories that the pull request list covers and the stored chat models of a client. */
export function clientChoices(settings: ChatSettings | null): AiDefinitionChoices {
  return {
    repositories: (settings?.scopeCandidates ?? []).flatMap((scope) => scope.repositories ?? []),
    models: (settings?.models ?? [])
      .filter((model) => model.selected && model.selectable)
      .map((model) => ({
        id: model.configuredModelId ?? '',
        name: model.name ?? '',
        connectionName: model.connectionName ?? '',
        reasoningLevels: model.reasoningLevels ?? null,
        defaultReasoningLevel: model.defaultReasoningLevel ?? null,
        contextTokens: model.contextTokens ?? null,
      })),
    proCursorAvailable: settings?.proCursorAvailable === true,
  }
}

/** The models of the tenant that can chat and call tools, from the connections on which the tenant allows chat. */
export function tenantChoices(connections: TenantAiConnection[], proCursorAvailable: boolean): AiDefinitionChoices {
  return {
    repositories: [],
    models: connections
      .filter((connection) => connection.chatUseAllowed)
      .flatMap((connection) => (connection.configuredModels ?? [])
        .filter((model) => model.supportsChat && model.supportsToolUse)
        .map((model) => ({
          id: model.id ?? '',
          name: model.displayName ?? '',
          connectionName: connection.displayName ?? '',
          reasoningLevels: model.reasoningLevels ?? null,
          defaultReasoningLevel: model.defaultReasoningLevel ?? null,
          contextTokens: model.maxInputTokens || model.maxContextTokens || null,
        }))),
    proCursorAvailable,
  }
}

export interface AiDefinitionFileDraft {
  path: string
  text: string
}

/** The content that the editor holds. The parts that the kind does not have stay empty. */
export interface AiDefinitionDraft {
  name: string
  description: string
  text: string
  repositories: ChatRepository[]
  files: AiDefinitionFileDraft[]
  toolGroups: ChatToolGroup[]
  skillMode: 'all' | 'selected'
  skillIds: string[]
  configuredModelId: string | null
  reasoningLevel: string | null
}

export const KINDS: readonly { kind: AiDefinitionKind; one: string; title: string; purpose: string }[] = [
  {
    kind: 'instruction',
    one: 'instruction',
    title: 'Instructions',
    purpose: 'An instruction holds rules for every answer of the chat, for example "Name the owning team of every service."',
  },
  {
    kind: 'skill',
    one: 'skill',
    title: 'Skills',
    purpose: 'A skill describes the procedure for one kind of request. The model loads its text when the request fits the description, and a user can select it for a message.',
  },
  {
    kind: 'agent',
    one: 'agent',
    title: 'Agents',
    purpose: 'An agent is a role with its own text, tool groups and skills. A user selects it for a message.',
  },
]

export const TOOL_GROUPS: readonly { group: ChatToolGroup; label: string }[] = [
  { group: 'pullRequests', label: 'Pull requests' },
  { group: 'repositories', label: 'Repositories' },
  { group: 'proCursor', label: 'ProCursor sources' },
  { group: 'comments', label: 'Comments that the user posts' },
]

export function emptyDraft(): AiDefinitionDraft {
  return {
    name: '',
    description: '',
    text: '',
    repositories: [],
    files: [],
    toolGroups: TOOL_GROUPS.map((entry) => entry.group),
    skillMode: 'all',
    skillIds: [],
    configuredModelId: null,
    reasoningLevel: null,
  }
}

export function draftOf(content: AiDefinitionContent | undefined): AiDefinitionDraft {
  const agent = content?.agent
  return {
    ...emptyDraft(),
    name: content?.name ?? '',
    description: content?.description ?? '',
    text: content?.text ?? '',
    repositories: [...(content?.repositories ?? [])],
    files: (content?.files ?? []).map((file) => ({ path: file.path ?? '', text: file.text ?? '' })),
    ...(agent
      ? {
        toolGroups: [...(agent.toolGroups ?? [])],
        skillMode: agent.skillMode ?? 'all',
        skillIds: [...(agent.skillIds ?? [])],
        configuredModelId: agent.configuredModelId ?? null,
        reasoningLevel: agent.reasoningLevel ?? null,
      }
      : {}),
  }
}

/** The body of a save. ProPR refuses the parts that the kind does not have, so the request leaves them out. */
export function requestOf(kind: AiDefinitionKind, draft: AiDefinitionDraft): AiDefinitionContentRequest {
  const { name, description, text } = draft
  if (kind === 'instruction') return { name, description, text, repositories: draft.repositories }
  if (kind === 'skill') return { name, description, text, files: draft.files }
  return {
    name,
    description,
    text,
    agent: {
      toolGroups: TOOL_GROUPS.map((entry) => entry.group).filter((group) => draft.toolGroups.includes(group)),
      skillMode: draft.skillMode,
      skillIds: draft.skillMode === 'selected' ? draft.skillIds : [],
      configuredModelId: draft.configuredModelId,
      reasoningLevel: draft.configuredModelId ? draft.reasoningLevel : null,
    },
  }
}

export function sameDraft(kind: AiDefinitionKind, left: AiDefinitionDraft, right: AiDefinitionDraft): boolean {
  return JSON.stringify(requestOf(kind, left)) === JSON.stringify(requestOf(kind, right))
}

/** The first thing that a save needs and the draft does not have, or null. ProPR checks every other rule at the save. */
export function missingIn(kind: AiDefinitionKind, draft: AiDefinitionDraft): string | null {
  if (!draft.name.trim()) return 'Enter a name.'
  if (kind === 'skill' && !draft.description.trim()) return 'Enter a description. The model selects a skill by its description.'
  if (kind !== 'agent' && !draft.text.trim()) return 'Enter a text.'
  return draft.files.some((file) => !file.path.trim()) ? 'Enter a path for every file.' : null
}

export function isBound(bound: ChatRepository[], repository: ChatRepository): boolean {
  return bound.some((entry) => sameRepository(repositoryKey(entry), repositoryKey(repository)))
}

/** The repositories that the editor lists: the bound ones that the client no longer lists, then those of the client. */
export function listedRepositories(bound: ChatRepository[], offered: ChatRepository[]): { repository: ChatRepository; known: boolean }[] {
  return [
    ...bound.filter((entry) => !isBound(offered, entry)).map((repository) => ({ repository, known: false })),
    ...offered.map((repository) => ({ repository, known: true })),
  ]
}

/** ProPR estimates one token for 4 characters, because the text does not belong to one model. */
export function estimatedTokens(text: string): number {
  return text ? Math.max(1, Math.floor(text.length / 4)) : 0
}

/** The tokens of a text and their share of the smallest context among the chat models, as the pages show them. */
export function tokenText(tokens: number, choices: AiDefinitionChoices): string {
  const count = `about ${tokens.toLocaleString('en-US')} ${tokens === 1 ? 'token' : 'tokens'}`
  const smallest = choices.models
    .filter((model) => (model.contextTokens ?? 0) > 0)
    .sort((left, right) => left.contextTokens! - right.contextTokens!)[0]
  if (!smallest) return count
  const share = (tokens / smallest.contextTokens!) * 100
  const percent = share > 0 && share < 0.1 ? 'less than 0.1' : share.toLocaleString('en-US', { maximumFractionDigits: 1 })
  return `${count}, ${percent} % of the context of ${smallest.name}`
}

export function ownerLabel(definition: AiDefinitionSummary): string {
  if (definition.owner === 'builtIn') return 'ProPR'
  return definition.owner === 'tenant' ? 'Tenant' : 'Client'
}
