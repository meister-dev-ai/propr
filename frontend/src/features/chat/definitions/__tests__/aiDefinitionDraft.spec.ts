// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it } from 'vitest'
import { chatSettings, modelCandidate, organizationScope } from '@/features/chat/__tests__/chatSettingsFixtures'
import {
  clientChoices,
  draftOf,
  emptyDraft,
  listedRepositories,
  requestOf,
  tenantChoices,
  tokenText,
} from '@/features/chat/definitions/aiDefinitionDraft'

describe('the choices of the editor', () => {
  it('holds the usable chat models and the repositories of a client', () => {
    const choices = clientChoices(chatSettings({
      models: [
        modelCandidate({ configuredModelId: 'used', selected: true, contextTokens: 5_000 }),
        modelCandidate({ configuredModelId: 'unused' }),
        modelCandidate({ configuredModelId: 'refused', selected: true, selectable: false }),
      ],
      scopeCandidates: [organizationScope()],
    }))
    expect(choices.models.map((model) => [model.id, model.contextTokens])).toEqual([['used', 5_000]])
    expect(choices.repositories.map((repository) => repository.displayPath)).toEqual(['acme/shop', 'acme/billing'])
    expect(clientChoices(null)).toEqual({ repositories: [], models: [], proCursorAvailable: false })
  })

  it('holds the chat models of the tenant connections that allow chat', () => {
    const model = { displayName: 'GPT', supportsChat: true, supportsToolUse: true }
    const choices = tenantChoices([
      {
        id: 'allowed',
        displayName: 'Allowed',
        chatUseAllowed: true,
        configuredModels: [
          { ...model, id: 'input', maxInputTokens: 100, maxContextTokens: 200 },
          { ...model, id: 'context', maxContextTokens: 300 },
          { ...model, id: 'unknown' },
          { ...model, id: 'no-tools', supportsToolUse: false },
        ],
      },
      { id: 'forbidden', displayName: 'Forbidden', chatUseAllowed: false, configuredModels: [{ ...model, id: 'other' }] },
    ], true)
    expect(choices.models.map((entry) => [entry.id, entry.contextTokens])).toEqual([['input', 100], ['context', 300], ['unknown', null]])
  })
})

describe('the size of a text', () => {
  const choices = (contextTokens: number | null) => ({
    repositories: [],
    models: [{ id: 'model', name: 'GPT', connectionName: '', reasoningLevels: null, defaultReasoningLevel: null, contextTokens }],
    proCursorAvailable: false,
  })

  it('states the share of the context when a model states its context', () => {
    expect(tokenText(1, choices(null))).toBe('about 1 token')
    expect(tokenText(0, choices(1_000))).toBe('about 0 tokens, 0 % of the context of GPT')
    expect(tokenText(1, choices(128_000))).toBe('about 1 token, less than 0.1 % of the context of GPT')
    expect(tokenText(25_000, choices(128_000))).toBe('about 25,000 tokens, 19.5 % of the context of GPT')
  })
})

describe('the content of a save', () => {
  it('carries only the parts that the kind has', () => {
    const draft = { ...emptyDraft(), name: 'Name', text: 'Text', skillIds: ['left-over'], reasoningLevel: 'high' }
    expect(Object.keys(requestOf('instruction', draft))).toEqual(['name', 'description', 'text', 'repositories'])
    expect(Object.keys(requestOf('skill', draft))).toEqual(['name', 'description', 'text', 'files'])
    // Skills count only in the mode "selected" and a level only with a model, and ProPR refuses them otherwise.
    expect(requestOf('agent', draft).agent).toEqual({
      toolGroups: ['pullRequests', 'repositories', 'proCursor', 'comments'],
      skillMode: 'all',
      skillIds: [],
      configuredModelId: null,
      reasoningLevel: null,
    })
  })

  it('keeps a repository that left the pull request list, so that an administrator can remove it', () => {
    const gone = { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '99', displayPath: 'acme/old' }
    const offered = organizationScope().repositories!
    const draft = draftOf({ name: 'Rule', text: 'Text', repositories: [gone, offered[0]!] })
    expect(listedRepositories(draft.repositories, offered).map((entry) => [entry.repository.displayPath, entry.known])).toEqual([
      ['acme/old', false],
      ['acme/shop', true],
      ['acme/billing', true],
    ])
  })
})
