// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  getPullRequestListSelection,
  listPullRequestListOptions,
  listPullRequestListProjects,
  removePullRequestListRepository,
  savePullRequestListRepositories,
} from '@/services/pullRequestListService'

const base = '/clients/client-1/provider-connections/connection-1/pull-request-list'

function answer(body: unknown, status: number) {
  const fetch = vi.fn<(request: Request) => Promise<Response>>().mockResolvedValue(
    status === 204 ? new Response(null, { status }) : Response.json(body, { status }))
  vi.stubGlobal('fetch', fetch)
  return fetch
}

function request(fetch: ReturnType<typeof answer>): Request {
  return fetch.mock.calls[0]![0]
}

describe('pull request list service', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('reads the selection of a connection', async () => {
    const selection = { projectLabel: 'Project', repositories: [{ id: 'sel-1', scopeId: 'scope-1', projectKey: 'p1', repositoryId: 'r1', displayPath: 'Shop/web' }] }
    const fetch = answer(selection, 200)

    expect(await getPullRequestListSelection('client-1', 'connection-1')).toEqual(selection)
    expect(request(fetch).method).toBe('GET')
    expect(new URL(request(fetch).url).pathname).toMatch(new RegExp(`${base}$`))
  })

  it('reports a refused read of the selection with the message of the answer', async () => {
    answer({ error: 'The connection, scope or project was not found.' }, 404)

    await expect(getPullRequestListSelection('client-1', 'connection-1')).rejects.toThrow()
  })

  it('lists the projects of a scope, and an empty list for an answer without a body', async () => {
    const fetch = answer([{ scopeId: 'scope-1', projectId: 'p1', projectName: 'Shop' }], 200)

    expect(await listPullRequestListProjects('client-1', 'connection-1', 'scope-1')).toEqual([{ scopeId: 'scope-1', projectId: 'p1', projectName: 'Shop' }])
    expect(request(fetch).method).toBe('GET')
    expect(new URL(request(fetch).url).pathname).toMatch(new RegExp(`${base}/scopes/scope-1/projects$`))

    answer(null, 200)
    expect(await listPullRequestListProjects('client-1', 'connection-1', 'scope-1')).toEqual([])
  })

  it('reports a refused listing of the projects', async () => {
    answer({ error: 'The repositories could not be listed.' }, 400)

    await expect(listPullRequestListProjects('client-1', 'connection-1', 'scope-1')).rejects.toThrow()
  })

  it('lists the repositories of a project with the project in the query', async () => {
    const options = [{ repositoryId: 'r1', displayPath: 'Shop/web', name: 'web', isSelected: true }]
    const fetch = answer(options, 200)

    expect(await listPullRequestListOptions('client-1', 'connection-1', 'scope-1', 'p1')).toEqual(options)
    const url = new URL(request(fetch).url)
    expect(request(fetch).method).toBe('GET')
    expect(url.pathname).toMatch(new RegExp(`${base}/scopes/scope-1/repositories$`))
    expect(url.searchParams.get('projectId')).toBe('p1')

    answer(null, 200)
    expect(await listPullRequestListOptions('client-1', 'connection-1', 'scope-1')).toEqual([])
  })

  it('reports a refused listing of the repositories', async () => {
    answer({ error: 'The repositories could not be listed.' }, 400)

    await expect(listPullRequestListOptions('client-1', 'connection-1', 'scope-1')).rejects.toThrow()
  })

  it('saves the checked repositories of a project and returns the new selection', async () => {
    const saved = [{ id: 'sel-1', scopeId: 'scope-1', projectKey: 'p1', repositoryId: 'r1', displayPath: 'Shop/web' }]
    const fetch = answer(saved, 200)

    expect(await savePullRequestListRepositories('client-1', 'connection-1', 'scope-1', 'p1', ['r1'])).toEqual(saved)
    expect(request(fetch).method).toBe('PUT')
    expect(new URL(request(fetch).url).pathname).toMatch(new RegExp(`${base}/scopes/scope-1/repositories$`))
    expect(await request(fetch).json()).toEqual({ projectId: 'p1', repositoryIds: ['r1'] })
  })

  it('sends no project for a scope without projects, and reads an empty answer as an empty selection', async () => {
    const fetch = answer(null, 200)

    expect(await savePullRequestListRepositories('client-1', 'connection-1', 'scope-1', undefined, [])).toEqual([])
    expect(await request(fetch).json()).toEqual({ projectId: null, repositoryIds: [] })
  })

  it('reports a refused selection', async () => {
    answer({ error: 'A selected repository is not among the repositories of the scope.' }, 400)

    await expect(savePullRequestListRepositories('client-1', 'connection-1', 'scope-1', 'p1', ['x'])).rejects.toThrow()
  })

  it('removes one selected repository', async () => {
    const fetch = answer(null, 204)

    await removePullRequestListRepository('client-1', 'connection-1', 'sel-1')

    expect(request(fetch).method).toBe('DELETE')
    expect(new URL(request(fetch).url).pathname).toMatch(new RegExp(`${base}/repositories/sel-1$`))
  })

  it('reports a refused removal', async () => {
    answer({ error: 'Not found.' }, 404)

    await expect(removePullRequestListRepository('client-1', 'connection-1', 'sel-1')).rejects.toThrow()
  })
})
