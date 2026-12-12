// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { handlers } from '@/mocks/handlers'
import { CHAT_NOT_IN_LICENSE_MESSAGE, resetChatMockState } from '@/mocks/chatSettingsMocks'
import { buildMockPullRequests } from '@/mocks/pullRequestHubMocks'
import { API_BASE_URL } from '@/services/apiBase'

const BASE = API_BASE_URL
// The mock administrator, as the login of the mock answers it: a platform administrator with the role Client
// administrator in clients 1 and 2.
const ADMIN_TOKEN = `x.${btoa(JSON.stringify({ global_role: 'Admin', unique_name: 'admin' })).replace(/=+$/, '')}.y`

async function call(path: string, method = 'GET', body?: unknown): Promise<Response> {
  const headers: Record<string, string> = { Authorization: `Bearer ${ADMIN_TOKEN}` }
  const init: RequestInit = { method, headers }
  if (body !== undefined) {
    init.body = JSON.stringify(body)
    headers['Content-Type'] = 'application/json'
  }
  const url = new URL(`${BASE}${path}`, 'http://localhost').toString()
  return (await getResponse(handlers, new Request(url, init)))!
}

async function json<T = any>(path: string, method = 'GET', body?: unknown): Promise<{ status: number; body: T }> {
  const response = await call(path, method, body)
  return { status: response.status, body: (await response.json()) as T }
}

const EVERY_SCOPE = { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'all', proCursorSourceIds: [] }

async function allowChat() {
  expect((await call('/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed' })).status).toBe(200)
}

describe('chat settings mocks', () => {
  beforeEach(() => {
    resetChatMockState()
    localStorage.clear()
  })

  it('forbids chat while tenant-1 follows the installation default, which is off', async () => {
    const tenant = await json('/admin/tenants/tenant-1')
    expect(tenant.body).toMatchObject({ chatPolicy: 'installationDefault', chatRetentionDays: null, installationDefaultAllowsChat: false, installationChatRetentionDays: 30 })

    const settings = await json('/clients/1/chat/settings')
    expect(settings.body).toMatchObject({ chatAllowed: false, scope: null, models: [] })
    expect((await json('/clients/1/chat/availability')).body.code).toBe('chat_disabled')
    const refused = await json('/clients/1/chat/settings', 'PUT', { models: [], scope: EVERY_SCOPE })
    expect(refused).toMatchObject({ status: 403, body: { code: 'chat_disabled' } })
  })

  it('stores the chat policy and the retention of a tenant, and returns the retention to the installation value with 0', async () => {
    expect((await json('/admin/tenants/tenant-1', 'PATCH', { chatPolicy: 'allowed', chatRetentionDays: 14 })).body)
      .toMatchObject({ chatPolicy: 'allowed', chatRetentionDays: 14 })
    expect((await json('/clients/1/chat/settings')).body).toMatchObject({ chatAllowed: true, retentionDays: 14 })

    expect((await json('/clients/1/chat/availability')).body.retentionDays).toBe(14)

    expect((await json('/admin/tenants/tenant-1', 'PATCH', { chatRetentionDays: 0 })).body)
      .toMatchObject({ chatPolicy: 'allowed', chatRetentionDays: null })
    // The clients of the tenant keep their conversations for the installation value again.
    expect((await json('/clients/1/chat/settings')).body.retentionDays).toBe(30)
    expect((await json('/clients/1/chat/availability')).body.retentionDays).toBe(30)
    expect((await json('/admin/tenants/tenant-1', 'PATCH', { chatRetentionDays: 366 })).status).toBe(400)
  })

  it('marks the models that cannot be chat models with the reason of ProPR', async () => {
    await allowChat()
    const models = (await json('/clients/1/chat/settings')).body.models as Array<{ name: string; connectionName: string; selectable: boolean; reason: string | null }>
    const reasonOf = (connection: string, name: string) => models.find((model) => model.connectionName === connection && model.name === name)?.reason

    expect(reasonOf('Azure OpenAI Prod', 'GPT-4o')).toBeNull()
    expect(reasonOf('Azure OpenAI Prod', 'GPT-4o mini')).toBe('The model does not support tool calls.')
    expect(reasonOf('Tenant Azure OpenAI', 'GPT-4o')).toBe('The tenant does not allow chat on this connection.')
    // An embedding model is no chat model, so the settings leave it out.
    expect(models.some((model) => model.name === 'text-embedding-3-large')).toBe(false)

    expect((await json('/tenants/tenant-1/ai-connections/tc-azure/chat-use', 'PUT', { allowed: true })).body).toEqual({ connectionId: 'tc-azure', allowed: true })
    const after = (await json('/clients/1/chat/settings')).body.models as typeof models
    expect(after.find((model) => model.connectionName === 'Tenant Azure OpenAI' && model.name === 'GPT-4o')?.selectable).toBe(true)
    const connections = (await json('/tenants/tenant-1/ai-connections')).body as Array<{ id: string; chatUseAllowed: boolean }>
    expect(connections.find((entry) => entry.id === 'tc-azure')?.chatUseAllowed).toBe(true)
  })

  it('replaces the models and the scope together and answers available for a chat model in a scope', async () => {
    await allowChat()
    expect((await json('/clients/1/chat/availability')).body.code).toBe('no_chat_model')

    const saved = await json('/clients/1/chat/settings', 'PUT', {
      models: [{ configuredModelId: 'm-gpt4o', isDefault: true, reasoningLevel: null }],
      scope: {
        scmScopeMode: 'selected',
        scmScopes: [{ scopeId: 'provider-scope-github-1', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '101' }] }],
        proCursorSourceMode: 'none',
        proCursorSourceIds: [],
      },
    })
    expect(saved.status).toBe(200)
    expect(saved.body.scope.scmScopes[0].repositories[0].displayPath).toBe('acme/shop')

    const availability = (await json('/clients/1/chat/availability')).body
    expect(availability).toMatchObject({ available: true, code: null, scope: { scmScopes: 1, repositories: 1, proCursorSources: 0 } })
    expect(availability.models).toEqual([expect.objectContaining({ id: 'm-gpt4o', isDefault: true })])

    // A second replacement replaces both parts of the first one.
    const replaced = await json('/clients/1/chat/settings', 'PUT', {
      models: [{ configuredModelId: 'm-opus', isDefault: true, reasoningLevel: null }],
      scope: { scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'selected', proCursorSourceIds: ['src-2'] },
    })
    expect(replaced.status).toBe(200)
    expect((replaced.body.models as Array<{ configuredModelId: string; selected: boolean }>)
      .filter((model) => model.selected).map((model) => model.configuredModelId)).toEqual(['m-opus'])
    expect(replaced.body.scope).toEqual({ scmScopeMode: 'all', scmScopes: [], proCursorSourceMode: 'selected', proCursorSourceIds: ['src-2'] })
    const after = (await json('/clients/1/chat/availability')).body
    expect(after.models).toEqual([expect.objectContaining({ id: 'm-opus', isDefault: true })])
    expect(after.scope).toMatchObject({ proCursorSources: 1 })
    expect(after.scope.scmScopes).toBeGreaterThan(1)
  })

  it('lists only the connections of the requested tenant and offers only enabled ProCursor sources', async () => {
    await allowChat()
    expect((await json('/tenants/tenant-2/ai-connections')).body).toEqual([])
    expect((await json('/tenants/tenant-1/ai-connections')).body.length).toBeGreaterThan(0)

    const settings = (await json('/clients/1/chat/settings')).body
    expect((settings.proCursorSources as Array<{ sourceId: string }>).map((source) => source.sourceId)).toEqual(['src-1', 'src-2'])
    const refused = await json('/clients/1/chat/settings', 'PUT', {
      models: [],
      scope: { scmScopeMode: 'all', proCursorSourceMode: 'selected', proCursorSourceIds: ['src-3'] },
    })
    expect(refused).toEqual({ status: 400, body: { error: 'The ProCursor source src-3 is no enabled ProCursor source of this client.', code: null } })
  })

  it('removes a repository from the index on request, and the settings no longer offer it', async () => {
    await allowChat()
    expect((await call('/__mock/chat/index-removal?scopeId=provider-scope-github-1&repositoryId=101', 'POST')).status).toBe(200)

    const candidates = (await json('/clients/1/chat/settings')).body.scopeCandidates as Array<{ scopeId: string; repositories: Array<{ repositoryId: string }> }>
    expect(candidates.find((candidate) => candidate.scopeId === 'provider-scope-github-1')!.repositories.map((repository) => repository.repositoryId))
      .toEqual(['102', '103'])
  })

  it('offers the enabled SCM scopes that the provider scopes endpoint lists, with the scopes of the client configuration', async () => {
    await allowChat()
    const listed = (await json<Array<{ id: string; isEnabled: boolean }>>('/clients/1/provider-connections/provider-conn-ado-1/scopes')).body
    const settings = (await json('/clients/1/chat/settings')).body
    const offered = (settings.scopeCandidates as Array<{ scopeId: string; connectionId: string }>)
      .filter((candidate) => candidate.connectionId === 'provider-conn-ado-1')
      .map((candidate) => candidate.scopeId)

    expect(offered).toContain('scope-1')
    expect(offered).toEqual(listed.filter((scope) => scope.isEnabled).map((scope) => scope.id))
    const replaced = await json('/clients/1/chat/settings', 'PUT', {
      models: [],
      scope: { scmScopeMode: 'selected', scmScopes: [{ scopeId: 'scope-1' }], proCursorSourceMode: 'all' },
    })
    expect(replaced.status).toBe(200)
  })

  it('offers the repositories of the mock pull request list with the coordinates of that list', async () => {
    await allowChat()
    const candidates = (await json('/clients/1/chat/settings')).body.scopeCandidates as Array<{
      repositories: Array<{ providerScopePath: string; providerProjectKey: string; repositoryId: string }>
    }>
    const offered = candidates.flatMap((candidate) => candidate.repositories)
    const shared = buildMockPullRequests()
      .flatMap((pullRequest) => pullRequest.clients)
      .filter((client) => client.clientId === '1' && offered.some((repository) => repository.repositoryId === client.repositoryId))

    expect(shared.map((client) => client.repositoryId)).toContain('repo-propr')
    for (const client of shared) {
      expect(offered.find((repository) => repository.repositoryId === client.repositoryId)).toMatchObject({
        providerScopePath: client.providerScopePath,
        providerProjectKey: client.providerProjectKey,
      })
    }
  })

  it.each([
    [{ models: [], scope: { scmScopeMode: 'all', proCursorSourceMode: 'all' } }, null],
    [{ models: [{ configuredModelId: 'm-gpt4o', isDefault: false }], scope: EVERY_SCOPE }, 'Exactly one chat model must be the default.'],
    [{ models: [{ configuredModelId: 'm-gpt4o-mini', isDefault: true }], scope: EVERY_SCOPE }, "The model 'GPT-4o mini' cannot be a chat model. The model does not support tool calls."],
    [{ models: [{ configuredModelId: 'unknown', isDefault: true }], scope: EVERY_SCOPE }, 'The model unknown is no model of an AI connection of this client or its tenant.'],
    [{ models: [], scope: { scmScopeMode: 'all', proCursorSourceMode: 'all', scmScopes: [{ scopeId: 'provider-scope-ado-1' }] } }, 'List SCM scopes only when scmScopeMode is selected.'],
    [{ models: [], scope: { scmScopeMode: 'selected', proCursorSourceMode: 'all', scmScopes: [{ scopeId: 'provider-scope-gitlab-1' }] } }, 'The SCM scope provider-scope-gitlab-1 is no enabled scope of an active SCM connection of this client.'],
    [{ models: [], scope: { scmScopeMode: 'selected', proCursorSourceMode: 'all', scmScopes: [{ scopeId: 'provider-scope-github-1', repositories: [{ providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '999' }] }] } }, "The pull request index lists no repository 999 under the scope 'Acme'."],
    [{ models: [], scope: { scmScopeMode: 'all', proCursorSourceMode: 'selected', proCursorSourceIds: ['src-404'] } }, 'The ProCursor source src-404 is no enabled ProCursor source of this client.'],
    [{ models: [] }, 'models and scope are required.'],
    [{ models: [], scope: { scmScopeMode: 'selected', proCursorSourceMode: 'all', scmScopes: {} } }, 'The request body cannot be read. Check the fields: scope.scmScopes.'],
    [{ models: [], scope: { scmScopeMode: 'selected', proCursorSourceMode: 'all', scmScopes: [{ scopeId: 'provider-scope-github-1', repositories: 'acme/shop' }] } }, 'The request body cannot be read. Check the fields: scope.scmScopes[0].repositories.'],
    [{ models: [], scope: { scmScopeMode: 'all', proCursorSourceMode: 'selected', proCursorSourceIds: 'src-1' } }, 'The request body cannot be read. Check the fields: scope.proCursorSourceIds.'],
    [{ models: {}, scope: EVERY_SCOPE }, 'The request body cannot be read. Check the fields: models.'],
    [{ models: [], scope: { proCursorSourceMode: 'all' } }, 'scope.scmScopeMode is required: all or selected.'],
  ])('answers a replacement %# as ProPR does', async (body, error) => {
    await allowChat()
    const answer = await json('/clients/1/chat/settings', 'PUT', body)
    if (error === null) {
      expect(answer.status).toBe(200)
    } else {
      expect(answer).toEqual({ status: 400, body: { error, code: null } })
    }
  })

  it('answers chat_unlicensed and refuses every write with the payload of an unavailable capability while the switch is off', async () => {
    await allowChat()
    expect((await call('/__mock/chat/license?enabled=false', 'POST')).status).toBe(200)

    const capability = ((await json('/auth/me')).body.capabilities as Array<{ key: string; isAvailable: boolean; message: string }>)
      .find((entry) => entry.key === 'ai-chat')
    expect(capability).toMatchObject({ isAvailable: false, message: CHAT_NOT_IN_LICENSE_MESSAGE })
    expect((await json('/clients/1/chat/availability')).body).toMatchObject({ available: false, code: 'chat_unlicensed', message: CHAT_NOT_IN_LICENSE_MESSAGE })
    // Reading the settings stays available, so the page shows the stored values next to the notice.
    expect((await call('/clients/1/chat/settings')).status).toBe(200)

    const unavailable = { error: 'premium_feature_unavailable', feature: 'ai-chat', message: CHAT_NOT_IN_LICENSE_MESSAGE }
    expect(await json('/clients/1/chat/settings', 'PUT', { models: [], scope: EVERY_SCOPE })).toMatchObject({ status: 409, body: unavailable })
    expect(await json('/tenants/tenant-1/ai-connections/tc-azure/chat-use', 'PUT', { allowed: true })).toMatchObject({ status: 409, body: unavailable })
    expect(await json('/admin/tenants/tenant-1', 'PATCH', { chatRetentionDays: 14 })).toMatchObject({ status: 409, body: unavailable })
    // A tenant patch without a chat field needs no chat license.
    expect((await call('/admin/tenants/tenant-1', 'PATCH', { displayName: 'Acme Corp' })).status).toBe(200)

    expect((await call('/__mock/chat/license?enabled=true', 'POST')).status).toBe(200)
    expect((await json('/clients/1/chat/availability')).body.code).toBe('no_chat_model')
  })
})
