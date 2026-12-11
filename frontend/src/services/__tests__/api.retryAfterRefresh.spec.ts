import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

let accessToken: string | null = 'expired-token'

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    getAccessToken: () => accessToken,
    setAccessToken: (token: string) => {
      accessToken = token
    },
    clearTokens: () => {
      accessToken = null
    },
    accessTokenExpiresIn: () => 3600,
    loadClientRoles: async () => true,
  }),
}))

import { createAdminClient } from '@/services/api'

interface SentRequest {
  url: string
  method: string
  authorization: string | null
  body: string
}

// Chrome refuses a fetch whose receiver is neither the window nor undefined ("Illegal invocation"). The stub
// refuses such a call in the same way, so the tests fail when the client calls fetch as a method of an object.
function browserFetch(sent: SentRequest[], answers: Response[]) {
  return async function (this: unknown, input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
    if (this !== undefined && this !== globalThis) {
      throw new TypeError("Failed to execute 'fetch' on 'Window': Illegal invocation")
    }
    const request = input instanceof Request ? input : new Request(input, init)
    sent.push({
      url: request.url,
      method: request.method,
      authorization: request.headers.get('Authorization'),
      body: await request.text(),
    })
    const answer = answers.shift()
    if (!answer) throw new Error(`No answer for ${request.method} ${request.url}`)
    return answer
  }
}

function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

describe('admin client retry after a refreshed token', () => {
  beforeEach(() => {
    accessToken = 'expired-token'
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('repeats a request with a body after a 401 with the refreshed token and the same body', async () => {
    const sent: SentRequest[] = []
    vi.stubGlobal('fetch', browserFetch(sent, [
      json(401, {}),
      json(200, { accessToken: 'fresh-token' }),
      json(200, { clientId: 'client-a', forced: true, retryAt: null }),
    ]))
    const client = createAdminClient({ baseUrl: 'http://api.test' })

    const { data, error } = await client.POST('/pull-requests/refresh', { body: { clientId: 'client-a' } })

    expect(error).toBeUndefined()
    expect(data).toEqual({ clientId: 'client-a', forced: true, retryAt: null })
    expect(sent.map((request) => `${request.method} ${request.url}`)).toEqual([
      'POST http://api.test/pull-requests/refresh',
      'POST http://api.test/auth/refresh',
      'POST http://api.test/pull-requests/refresh',
    ])
    expect(sent[0].authorization).toBe('Bearer expired-token')
    expect(sent[2].authorization).toBe('Bearer fresh-token')
    expect(JSON.parse(sent[2].body)).toEqual({ clientId: 'client-a' })
  })

  it('repeats a request without a body after a 401 with the refreshed token', async () => {
    const sent: SentRequest[] = []
    vi.stubGlobal('fetch', browserFetch(sent, [
      json(401, {}),
      json(200, { accessToken: 'fresh-token' }),
      json(200, { items: [], total: 0, clients: [], facets: { owners: [], repositories: [], authors: [] } }),
    ]))
    const client = createAdminClient({ baseUrl: 'http://api.test' })

    const { data, error } = await client.GET('/pull-requests')

    expect(error).toBeUndefined()
    expect(data?.total).toBe(0)
    expect(sent.map((request) => `${request.method} ${request.url}`)).toEqual([
      'GET http://api.test/pull-requests',
      'POST http://api.test/auth/refresh',
      'GET http://api.test/pull-requests',
    ])
    expect(sent[2].authorization).toBe('Bearer fresh-token')
  })
})
