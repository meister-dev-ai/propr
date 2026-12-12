// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  createPersonalScmCredential,
  deletePersonalScmCredential,
  updatePersonalScmCredential,
} from '@/services/personalScmCredentialsService'

describe('personal source-control token API', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('sends a new token with its scope and returns the stored credential', async () => {
    const stored = { id: 'c1', provider: 'forgejo', hostBaseUrl: 'https://git.example.com', scopePath: 'https://git.example.com/acme', displayName: 'Forgejo acme', accountLogin: 'alice', repositorySelection: 'all', repositories: [], createdAt: '2026-12-03T00:00:00Z', updatedAt: '2026-12-03T00:00:00Z', lastVerifiedAt: null, lastVerificationError: null }
    const fetch = vi.fn<(request: Request) => Promise<Response>>().mockResolvedValue(Response.json(stored, { status: 201 }))
    vi.stubGlobal('fetch', fetch)
    const request = {
      provider: 'forgejo' as const,
      hostBaseUrl: 'https://git.example.com',
      scopePath: 'https://git.example.com/acme',
      displayName: 'Forgejo acme',
      token: 'secret',
      repositorySelection: 'all' as const,
      repositoryIds: [],
    }

    await expect(createPersonalScmCredential(request)).resolves.toEqual(stored)

    const sent = fetch.mock.calls[0]![0]
    expect(new URL(sent.url).pathname).toBe('/api/users/me/scm-credentials')
    expect(sent.method).toBe('POST')
    await expect(sent.json()).resolves.toEqual(request)
  })

  it('surfaces the reason the host refused a token', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(
      Response.json({ detail: 'The token could not be used for acme on https://git.example.com: unauthorized.' }, { status: 400 }),
    ))

    await expect(updatePersonalScmCredential('c1', {
      displayName: 'Forgejo acme',
      repositorySelection: 'all',
      repositoryIds: [],
      token: 'revoked',
    })).rejects.toThrow('The token could not be used for acme on https://git.example.com: unauthorized.')
  })

  it('reports a failed delete', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 404 })))

    await expect(deletePersonalScmCredential('missing')).rejects.toThrow('The token could not be deleted.')
  })
})
