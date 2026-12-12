// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it } from 'vitest'

import { chatSettings, organizationScope } from './chatSettingsFixtures'
import {
  hasRemovals,
  reduceScope,
  reduceStoredScope,
  scopeDraftsEqual,
  scopeRequest,
  storedScopeDraft,
  unreducedStoredScope,
} from '../clientChatSettingsDraft'

describe('clientChatSettingsDraft', () => {
  it('keeps the stored scope entries and repositories that the settings still offer', () => {
    const draft = storedScopeDraft(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [
          { scopeId: 'scope-acme', repositories: [
            { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' },
            { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '404', displayPath: 'acme/removed' },
          ] },
          { scopeId: 'scope-removed', repositories: [] },
        ],
        proCursorSourceMode: 'selected',
        proCursorSourceIds: ['source-docs', 'source-removed'],
      },
    }))

    expect(draft.scmScopes).toEqual([
      { scopeId: 'scope-acme', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7' }] },
    ])
    expect(draft.proCursorSourceIds).toEqual(['source-docs'])
  })

  it('leaves out a scope whose listed repositories all left the index, so the request cannot widen it to every repository', () => {
    const reduction = reduceStoredScope(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [
          // Limited to two repositories, of which the index lists neither.
          { scopeId: 'scope-acme', repositories: [
            { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '404', displayPath: 'acme/removed' },
            { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '405', displayPath: 'acme/archived' },
          ] },
          { scopeId: 'scope-tools', repositories: [] },
        ],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    }))

    expect(reduction.draft.scmScopes).toEqual([{ scopeId: 'scope-tools', repositories: [] }])
    expect(reduction.removals.scopesWithoutRepositories.map((scope) => scope.scopeId)).toEqual(['scope-acme'])
    expect(scopeRequest(reduction.draft).scmScopes).toEqual([{ scopeId: 'scope-tools', repositories: [] }])
  })

  it('keeps a scope that the administrator stored without repositories, which covers every repository of the scope', () => {
    const reduction = reduceStoredScope(chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [{ scopeId: 'scope-acme', repositories: [] }],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    }))

    expect(reduction.draft.scmScopes).toEqual([{ scopeId: 'scope-acme', repositories: [] }])
    expect(hasRemovals(reduction.removals)).toBe(false)
  })

  it('reports every part of the stored scope that a save removes, and the draft differs from the stored scope', () => {
    const settings = chatSettings({
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [
          { scopeId: 'scope-acme', repositories: [
            { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' },
            { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '404', displayPath: 'acme/removed' },
          ] },
          { scopeId: 'scope-removed', repositories: [] },
        ],
        proCursorSourceMode: 'selected',
        proCursorSourceIds: ['source-docs', 'source-removed'],
      },
    })
    const { draft, removals } = reduceStoredScope(settings)

    expect(removals.repositories.map(({ scope, repository }) => [scope.scopeId, repository.repositoryId])).toEqual([['scope-acme', '404']])
    expect(removals.unavailableScopes).toBe(1)
    expect(removals.sources).toBe(1)
    expect(removals.withoutProCursor).toBe(false)
    expect(scopeDraftsEqual(draft, unreducedStoredScope(settings))).toBe(false)
  })

  it('removes the stored sources without ProCursor, because the settings offer no source to check them against', () => {
    const settings = chatSettings({
      proCursorAvailable: false,
      proCursorSources: [],
      scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'selected', proCursorSourceIds: ['source-docs', 'source-wiki'] },
    })
    const { draft, removals } = reduceStoredScope(settings)

    expect(draft).toMatchObject({ proCursorSourceMode: 'selected', proCursorSourceIds: [] })
    expect(removals).toMatchObject({ sources: 2, withoutProCursor: true })
  })

  it('reduces a draft with the rule of the stored scope, so a restricted scope never loses its last repository', () => {
    const repository = (id: string) => ({ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: id })
    const settings = chatSettings({
      scopeCandidates: [organizationScope({ repositories: [{ ...repository('8'), displayPath: 'acme/billing' }] })],
    })

    expect(reduceScope({
      scmScopeMode: 'selected',
      scmScopes: [{ scopeId: 'scope-acme', repositories: [repository('7')] }],
      proCursorSourceMode: 'all',
      proCursorSourceIds: [],
    }, settings).draft.scmScopes).toEqual([])
    expect(reduceScope({
      scmScopeMode: 'selected',
      scmScopes: [{ scopeId: 'scope-acme', repositories: [repository('7'), repository('8')] }],
      proCursorSourceMode: 'all',
      proCursorSourceIds: [],
    }, settings).draft.scmScopes).toEqual([{ scopeId: 'scope-acme', repositories: [repository('8')] }])
  })

  it('leaves the lists out of a request for every scope and every source', () => {
    expect(scopeRequest({
      scmScopeMode: 'all',
      scmScopes: [{ scopeId: 'scope-acme', repositories: [] }],
      proCursorSourceMode: 'none',
      proCursorSourceIds: ['source-docs'],
    })).toEqual({ scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'none', proCursorSourceIds: [] })
  })

  it('compares two scopes without regard to the order of their lists', () => {
    const repository = (id: string) => ({ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: id })
    expect(scopeDraftsEqual(
      { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'a', repositories: [repository('1'), repository('2')] }, { scopeId: 'b', repositories: [] }], proCursorSourceMode: 'selected', proCursorSourceIds: ['x', 'y'] },
      { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'b', repositories: [] }, { scopeId: 'a', repositories: [repository('2'), repository('1')] }], proCursorSourceMode: 'selected', proCursorSourceIds: ['y', 'x'] },
    )).toBe(true)
    expect(scopeDraftsEqual(
      { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'a', repositories: [repository('1')] }], proCursorSourceMode: 'all', proCursorSourceIds: [] },
      { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'a', repositories: [] }], proCursorSourceMode: 'all', proCursorSourceIds: [] },
    )).toBe(false)
  })
})
