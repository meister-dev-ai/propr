// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type {
  ChatModelSelection,
  ChatProCursorSourceMode,
  ChatRepository,
  ChatScmScopeMode,
  ChatScopeCandidate,
  ChatScopeRequest,
  ChatSettings,
} from '@/services/chatSettingsService'

/** A chat model that the Chat models section holds as selected. */
export interface ChatModelDraft {
  configuredModelId: string
  isDefault: boolean
  reasoningLevel: string | null
}

/** The coordinates with which the pull request index names a repository of an organization scope. */
export interface ChatRepositoryKey {
  providerScopePath: string
  providerProjectKey: string
  repositoryId: string
}

/** An SCM scope that the Chat tab holds as selected, with the repositories that limit the chat in it. */
export interface ChatScopeEntryDraft {
  scopeId: string
  repositories: ChatRepositoryKey[]
}

/**
 * The chat scope that the Chat tab edits. The lists stay in the draft when the administrator switches a mode to `all`
 * or `none`, so that switching back restores them; the request leaves them out, because ProPR accepts the lists only in
 * the mode `selected`.
 */
export interface ChatScopeDraft {
  scmScopeMode: ChatScmScopeMode
  scmScopes: ChatScopeEntryDraft[]
  proCursorSourceMode: ChatProCursorSourceMode
  proCursorSourceIds: string[]
}

/** The scope of a client without stored chat settings: every enabled SCM scope and every ProCursor source. */
export function defaultScopeDraft(): ChatScopeDraft {
  return { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'all', proCursorSourceIds: [] }
}

export function repositoryKey(repository: ChatRepository): ChatRepositoryKey {
  return {
    providerScopePath: repository.providerScopePath ?? '',
    providerProjectKey: repository.providerProjectKey ?? '',
    repositoryId: repository.repositoryId ?? '',
  }
}

export function sameRepository(left: ChatRepositoryKey, right: ChatRepositoryKey): boolean {
  return left.providerScopePath === right.providerScopePath
    && left.providerProjectKey === right.providerProjectKey
    && left.repositoryId === right.repositoryId
}

export function isOrganizationScope(candidate: ChatScopeCandidate): boolean {
  return (candidate.scopeType ?? '').toLowerCase() === 'organization'
}

/** The stored chat models of the settings, in the order of the candidates. */
export function storedModelDraft(settings: ChatSettings | null): ChatModelDraft[] {
  return (settings?.models ?? [])
    .filter((model) => model.selected && model.configuredModelId)
    .map((model) => ({
      configuredModelId: model.configuredModelId!,
      isDefault: model.isDefault === true,
      reasoningLevel: model.reasoningLevel ?? null,
    }))
}

/** What a save removes from a chat scope, because ProPR no longer accepts it. */
export interface ChatScopeRemovals {
  /**
   * The organization scopes that were limited to repositories of which the pull request index lists none any more. A
   * save leaves them out, because an empty list of repositories means every repository of the scope.
   */
  scopesWithoutRepositories: ChatScopeCandidate[]
  /** The repositories that the index no longer lists, in scopes that keep other listed repositories. */
  repositories: Array<{ scope: ChatScopeCandidate; repository: ChatRepository }>
  /** The number of scopes that are no longer an enabled scope of an active SCM connection. */
  unavailableScopes: number
  /** The number of ProCursor sources that a save removes. */
  sources: number
  /** Whether the sources leave because the installation runs without ProCursor. */
  withoutProCursor: boolean
}

/** A chat scope reduced to what ProPR accepts in a replacement, and what the reduction removed. */
export interface ChatScopeReduction {
  draft: ChatScopeDraft
  removals: ChatScopeRemovals
}

interface ScopeLike {
  scmScopeMode?: ChatScmScopeMode | null
  scmScopes?: Array<{ scopeId?: string | null; repositories?: ChatRepository[] | null }> | null
  proCursorSourceMode?: ChatProCursorSourceMode | null
  proCursorSourceIds?: string[] | null
}

export function hasRemovals(removals: ChatScopeRemovals): boolean {
  return removals.scopesWithoutRepositories.length > 0 || removals.repositories.length > 0
    || removals.unavailableScopes > 0 || removals.sources > 0
}

/**
 * Reduces a chat scope to what ProPR accepts in a replacement. ProPR refuses a scope that is no longer an enabled scope
 * of an active connection, a repository that the pull request index no longer lists under its scope, and a ProCursor
 * source that is no longer an enabled source of the client. The settings do not list them, so the administrator cannot
 * clear them, and a replacement that kept them would fail.
 *
 * A scope that was limited to repositories of which the index lists none any more leaves the reduced chat scope. Sent
 * with an empty list, it would cover every repository of the scope, which the limit did not allow. A scope without a
 * list keeps its empty list and covers every repository. Without ProCursor the settings list no source, so no stored
 * source can be checked, and every source leaves the reduced chat scope. A draft keeps its lists in the modes all and none, so that switching back
 * restores them; they count as removals only in the mode selected, because ProPR reads them only there.
 */
export function reduceScope(scope: ScopeLike | null | undefined, settings: ChatSettings | null): ChatScopeReduction {
  const removals: ChatScopeRemovals = {
    scopesWithoutRepositories: [],
    repositories: [],
    unavailableScopes: 0,
    sources: 0,
    withoutProCursor: settings?.proCursorAvailable !== true,
  }
  if (!scope) return { draft: defaultScopeDraft(), removals }

  const scmMode = scope.scmScopeMode ?? 'all'
  const sourceMode = scope.proCursorSourceMode ?? 'all'
  const candidates = new Map((settings?.scopeCandidates ?? []).map((candidate) => [candidate.scopeId ?? '', candidate]))
  const scmScopes: ChatScopeEntryDraft[] = []
  const countsScopes = scmMode === 'selected'
  for (const entry of scope.scmScopes ?? []) {
    const candidate = candidates.get(entry.scopeId ?? '')
    if (!candidate || !entry.scopeId) {
      if (countsScopes) removals.unavailableScopes++
      continue
    }

    const indexed = (candidate.repositories ?? []).map(repositoryKey)
    const listed = entry.repositories ?? []
    const kept = listed.filter((repository) => indexed.some((known) => sameRepository(known, repositoryKey(repository))))
    if (listed.length > 0 && kept.length === 0) {
      if (countsScopes) removals.scopesWithoutRepositories.push(candidate)
      continue
    }

    for (const repository of listed) {
      if (countsScopes && !kept.includes(repository)) removals.repositories.push({ scope: candidate, repository })
    }

    scmScopes.push({ scopeId: entry.scopeId, repositories: kept.map(repositoryKey) })
  }

  const offered = new Set((settings?.proCursorSources ?? []).map((source) => source.sourceId ?? ''))
  const listedSources = scope.proCursorSourceIds ?? []
  const proCursorSourceIds = settings?.proCursorAvailable ? listedSources.filter((sourceId) => offered.has(sourceId)) : []
  if (sourceMode === 'selected') removals.sources = listedSources.length - proCursorSourceIds.length

  return {
    draft: { scmScopeMode: scmMode, scmScopes, proCursorSourceMode: sourceMode, proCursorSourceIds },
    removals,
  }
}

/** The stored chat scope of the settings, reduced to what ProPR accepts in a replacement, and what a save removes. */
export function reduceStoredScope(settings: ChatSettings | null): ChatScopeReduction {
  return reduceScope(settings?.scope, settings)
}

/**
 * The stored chat scope as ProPR holds it, without the reduction. The Chat tab compares its draft with this value, so a
 * reduction of the stored scope counts as a change that the administrator can save.
 */
export function unreducedStoredScope(settings: ChatSettings | null): ChatScopeDraft {
  const stored = settings?.scope
  if (!stored) return defaultScopeDraft()
  return {
    scmScopeMode: stored.scmScopeMode ?? 'all',
    scmScopes: (stored.scmScopes ?? []).map((entry) => ({
      scopeId: entry.scopeId ?? '',
      repositories: (entry.repositories ?? []).map(repositoryKey),
    })),
    proCursorSourceMode: stored.proCursorSourceMode ?? 'all',
    proCursorSourceIds: [...(stored.proCursorSourceIds ?? [])],
  }
}

/** Names scopes in a sentence: "the scope 'A'" or "the scopes 'A', 'B' and 'C'". */
export function scopeListText(scopes: ChatScopeCandidate[]): string {
  const names = scopes.map((scope) => `'${scope.displayName ?? scope.scopePath ?? scope.scopeId}'`)
  if (names.length <= 1) return `the scope ${names[0] ?? ''}`.trim()
  return `the scopes ${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`
}

/** The stored chat scope of the settings, reduced to what ProPR accepts in a replacement. */
export function storedScopeDraft(settings: ChatSettings | null): ChatScopeDraft {
  return reduceStoredScope(settings).draft
}

export function modelsRequest(draft: ChatModelDraft[]): ChatModelSelection[] {
  return draft.map((model) => ({
    configuredModelId: model.configuredModelId,
    isDefault: model.isDefault,
    reasoningLevel: model.reasoningLevel,
  }))
}

export function scopeRequest(draft: ChatScopeDraft): ChatScopeRequest {
  return {
    scmScopeMode: draft.scmScopeMode,
    scmScopes: draft.scmScopeMode === 'selected'
      ? draft.scmScopes.map((entry) => ({ scopeId: entry.scopeId, repositories: entry.repositories.map((repository) => ({ ...repository })) }))
      : [],
    proCursorSourceMode: draft.proCursorSourceMode,
    proCursorSourceIds: draft.proCursorSourceMode === 'selected' ? [...draft.proCursorSourceIds] : [],
  }
}

function sortedJson(values: string[]): string {
  return JSON.stringify([...values].sort())
}

export function modelDraftsEqual(left: ChatModelDraft[], right: ChatModelDraft[]): boolean {
  const key = (draft: ChatModelDraft[]) =>
    sortedJson(draft.map((model) => `${model.configuredModelId}|${model.isDefault}|${model.reasoningLevel ?? ''}`))
  return key(left) === key(right)
}

/** Whether two drafts send the same request, regardless of the order of their entries. */
export function scopeDraftsEqual(left: ChatScopeDraft, right: ChatScopeDraft): boolean {
  const key = (draft: ChatScopeDraft) => {
    const request = scopeRequest(draft)
    return JSON.stringify([
      request.scmScopeMode,
      sortedJson((request.scmScopes ?? []).map((entry) =>
        `${entry.scopeId}|${sortedJson((entry.repositories ?? []).map((repository) =>
          `${repository.providerScopePath}|${repository.providerProjectKey}|${repository.repositoryId}`))}`)),
      request.proCursorSourceMode,
      sortedJson(request.proCursorSourceIds ?? []),
    ])
  }
  return key(left) === key(right)
}
