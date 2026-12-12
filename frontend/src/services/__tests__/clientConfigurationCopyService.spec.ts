// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  copyClientConfiguration,
  listConfigurationSourceConnections,
  listConfigurationSources,
} from '@/services/clientConfigurationCopyService'

describe('client configuration copy API', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('requests source options and sends the selected configuration to the destination', async () => {
    const sources = [{ id: 'template', displayName: 'Template' }]
    const connections = { scmConnections: [{ id: 'scm', displayName: 'SCM' }], aiConnections: [] }
    const fetch = vi.fn<(request: Request) => Promise<Response>>()
      .mockResolvedValueOnce(Response.json(sources))
      .mockResolvedValueOnce(Response.json(connections))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
    vi.stubGlobal('fetch', fetch)

    await expect(listConfigurationSources('destination')).resolves.toEqual(sources)
    await expect(listConfigurationSourceConnections('destination', 'template')).resolves.toEqual(connections)
    const selection = { sourceClientId: 'template', scmConnections: true, scmConnectionIds: ['scm'] }
    await expect(copyClientConfiguration('destination', selection)).resolves.toBeUndefined()

    expect(fetch.mock.calls.map(([request]) => new URL(request.url).pathname)).toEqual([
      '/api/clients/destination/configuration-copy/sources',
      '/api/clients/destination/configuration-copy/sources/template',
      '/api/clients/destination/configuration-copy',
    ])
    const request = fetch.mock.calls[2]![0]
    expect(request.method).toBe('POST')
    await expect(request.json()).resolves.toEqual(selection)
  })

  it('surfaces the destination conflict returned by the API', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(
      Response.json({ detail: 'The destination already has this connection.' }, { status: 409 }),
    ))

    await expect(copyClientConfiguration('destination', { sourceClientId: 'template', aiConnections: true, aiConnectionIds: ['ai'] }))
      .rejects.toThrow('The destination already has this connection.')
  })
})
