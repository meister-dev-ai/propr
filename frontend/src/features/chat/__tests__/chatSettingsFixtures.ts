// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { ChatModelCandidate, ChatScopeCandidate, ChatSettings } from '@/services/chatSettingsService'

/** A chat model candidate that a client administrator can select, with the stored values of an unselected model. */
export function modelCandidate(overrides: Partial<ChatModelCandidate> = {}): ChatModelCandidate {
  return {
    configuredModelId: 'model-gpt',
    name: 'GPT-4o',
    remoteModelId: 'gpt-4o',
    connectionId: 'connection-azure',
    connectionName: 'Azure OpenAI',
    providerFamily: 'meisterdev/azureOpenAi',
    tenantConnection: false,
    selectable: true,
    reason: null,
    selected: false,
    isDefault: false,
    reasoningLevel: null,
    defaultReasoningLevel: null,
    reasoningLevels: ['low', 'medium', 'high'],
    contextTokens: 128_000,
    ...overrides,
  }
}

/** An organization scope with two repositories of the pull request index. */
export function organizationScope(overrides: Partial<ChatScopeCandidate> = {}): ChatScopeCandidate {
  return {
    scopeId: 'scope-acme',
    connectionId: 'scm-forgejo',
    connectionDisplayName: 'Forgejo',
    provider: 'forgejo',
    scopeType: 'organization',
    scopePath: 'acme',
    displayName: 'Acme',
    repositories: [
      { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' },
      { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '8', displayPath: 'acme/billing' },
    ],
    ...overrides,
  }
}

/**
 * The chat settings of a client whose tenant allows chat: three model candidates, of which GPT-4o mini lacks tool calls,
 * two SCM scopes and two ProCursor sources, without a stored selection.
 */
export function chatSettings(overrides: Partial<ChatSettings> = {}): ChatSettings {
  return {
    chatAllowed: true,
    tenantPolicy: 'allowed',
    installationDefaultAllowsChat: false,
    retentionDays: 30,
    models: [
      modelCandidate(),
      modelCandidate({
        configuredModelId: 'model-mini',
        name: 'GPT-4o mini',
        remoteModelId: 'gpt-4o-mini',
        selectable: false,
        reason: 'The model does not support tool calls.',
      }),
      modelCandidate({
        configuredModelId: 'model-claude',
        name: 'Claude Opus',
        remoteModelId: 'claude-opus',
        connectionId: 'connection-anthropic',
        connectionName: 'Anthropic',
        reasoningLevels: ['none', 'low', 'high'],
        defaultReasoningLevel: 'low',
      }),
    ],
    scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'all', proCursorSourceIds: [] },
    scopeCandidates: [
      organizationScope(),
      organizationScope({
        scopeId: 'scope-tools',
        scopeType: 'repository',
        scopePath: 'acme/tools',
        displayName: 'acme/tools',
        repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '9', displayPath: 'acme/tools' }],
      }),
    ],
    proCursorAvailable: true,
    proCursorSources: [
      { sourceId: 'source-docs', displayName: 'Docs', sourceKind: 'repository' },
      { sourceId: 'source-wiki', displayName: 'Wiki', sourceKind: 'adoWiki' },
    ],
    updatedAt: null,
    updatedByUserId: null,
    ...overrides,
  }
}
