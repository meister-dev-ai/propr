// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { setupServer } from 'msw/node'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'

import { handlers } from '@/mocks/handlers'
import { API_BASE_URL } from '@/services/apiBase'

const server = setupServer(...handlers)

function send(method: string, path: string, body?: unknown): Promise<Response> {
  return fetch(`${API_BASE_URL}${path}`, {
    method,
    headers: { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
}

function createBody(repositorySelection: unknown, repositoryIds: string[]) {
  return {
    provider: 'forgejo',
    hostBaseUrl: 'https://git.example.com',
    scopePath: 'https://git.example.com/platform',
    displayName: 'Platform',
    token: 'alice-token',
    repositorySelection,
    repositoryIds,
  }
}

async function credentialCount(): Promise<number> {
  return (await (await send('GET', '/users/me/scm-credentials')).json() as unknown[]).length
}

// The mock runtime answers the personal token endpoints as the API does, so the settings page behaves the same in
// both runtimes.
describe('personal source control token mock handlers', () => {
  beforeAll(() => server.listen({ onUnhandledRequest: 'error' }))
  afterAll(() => server.close())

  it('offers no host and refuses a token check while the tenant turned personal tokens off', async () => {
    expect((await send('PATCH', '/admin/tenants/tenant-1', { personalScmTokensEnabled: false })).status).toBe(200)
    try {
      const options = await (await send('GET', '/users/me/scm-credentials/options')).json() as {
        personalTokensPermitted: boolean
        targets: unknown[]
      }
      const check = await send('POST', '/users/me/scm-credentials/check', {
        provider: 'forgejo',
        hostBaseUrl: 'https://git.example.com',
        scopePath: 'https://git.example.com/acme',
        token: 'alice-token',
      })

      expect(options).toEqual({ personalTokensPermitted: false, targets: [] })
      expect(check.status).toBe(403)
    } finally {
      await send('PATCH', '/admin/tenants/tenant-1', { personalScmTokensEnabled: true })
    }

    expect((await (await send('GET', '/users/me/scm-credentials/options')).json() as { targets: unknown[] }).targets).not.toHaveLength(0)
  })

  it('refuses a selection with a repository the token does not reach and stores nothing', async () => {
    const before = await credentialCount()

    const response = await send('POST', '/users/me/scm-credentials', createBody('selected', ['201', '101']))

    expect(response.status).toBe(400)
    expect((await response.json() as { error: string }).error).toContain('does not reach every selected repository')
    expect(await credentialCount()).toBe(before)
  })

  it('refuses an empty selection and a request without a selection', async () => {
    const before = await credentialCount()

    const empty = await send('POST', '/users/me/scm-credentials', createBody('selected', []))
    const missing = await send('POST', '/users/me/scm-credentials', createBody(undefined, ['201']))

    expect(empty.status).toBe(400)
    expect(missing.status).toBe(400)
    expect(await credentialCount()).toBe(before)
  })

  it('stores a selection of reachable repositories', async () => {
    const response = await send('POST', '/users/me/scm-credentials', createBody('selected', ['201']))
    const stored = await response.json() as { repositories: Array<{ externalRepositoryId: string }> }

    expect(response.status).toBe(201)
    expect(stored.repositories.map((repository) => repository.externalRepositoryId)).toEqual(['201'])
  })
})
