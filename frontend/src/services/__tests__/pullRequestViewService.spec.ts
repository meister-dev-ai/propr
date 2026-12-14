// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import { getPullRequestViewOverview } from '@/services/pullRequestViewService'

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }

function answer(body: unknown, status: number) {
  const fetch = vi.fn<(request: Request) => Promise<Response>>().mockResolvedValue(Response.json(body, { status }))
  vi.stubGlobal('fetch', fetch)
  return fetch
}

describe('pull request view overview', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('maps every part of a complete overview', async () => {
    const fetch = answer({
      provider: 'forgejo',
      hostBaseUrl: 'https://git.example.com',
      repositoryId: '7',
      number: 42,
      clientId: 'client-a',
      clientName: 'Client A',
      providerScopePath: 'org',
      providerProjectKey: 'project',
      clientRepositoryId: 'repo-1',
      source: 'reviewJob',
      owner: 'org',
      repositoryPath: 'org/repo',
      repositoryName: 'repo',
      title: 'Add the parser',
      state: 'open',
      author: { login: 'alice', displayName: 'Alice' },
      createdAt: '2026-12-01T10:00:00Z',
      updatedAt: '2026-12-02T10:00:00Z',
      closedAt: null,
      sourceBranch: 'feature/parser',
      targetBranch: 'main',
      headSha: 'abc123',
      webUrl: 'https://git.example.com/org/repo/pulls/42',
      buildStatus: 'succeeded',
      reviewers: [{ person: { login: 'bob', displayName: 'Bob' }, vote: 'approved', isRequired: true }],
      votes: 'approved',
      latestReview: { jobId: 'job-1', clientId: 'client-a', status: 'completed', submittedAt: '2026-12-02T11:00:00Z', headSha: 'abc123' },
      blocked: true,
      blockedCoordinates: [{ providerScopePath: 'org', providerProjectKey: 'project', repositoryId: 'repo-1' }],
      automaticReviewsSuppressed: true,
      pendingReview: { revisionKey: 'rev-2', reviewedRevisionKey: 'rev-1', detectedAt: '2026-12-02T12:00:00Z' },
      reviewProviderScopePath: 'org',
      reviewProviderProjectKey: 'project',
      reviewRepositoryId: 'repo-1',
      description: 'Adds the parser.',
      linkedItems: [{ key: '#5', type: 'issue', title: 'Parser', state: 'open', url: 'https://git.example.com/org/repo/issues/5' }],
      contentSource: 'live',
      contentReadAt: '2026-12-02T12:30:00Z',
      liveFailure: null,
      hasActiveReview: true,
      hasRunningReview: true,
    }, 200)

    const overview = await getPullRequestViewOverview('client-a', identity)

    expect(overview).toEqual({
      identity,
      clientId: 'client-a',
      clientName: 'Client A',
      providerScopePath: 'org',
      providerProjectKey: 'project',
      clientRepositoryId: 'repo-1',
      source: 'reviewJob',
      owner: 'org',
      repositoryPath: 'org/repo',
      repositoryName: 'repo',
      title: 'Add the parser',
      state: 'open',
      author: { login: 'alice', displayName: 'Alice' },
      createdAt: '2026-12-01T10:00:00Z',
      updatedAt: '2026-12-02T10:00:00Z',
      closedAt: null,
      sourceBranch: 'feature/parser',
      targetBranch: 'main',
      headSha: 'abc123',
      webUrl: 'https://git.example.com/org/repo/pulls/42',
      buildStatus: 'succeeded',
      reviewers: [{ person: { login: 'bob', displayName: 'Bob' }, vote: 'approved', isRequired: true }],
      votes: 'approved',
      latestReview: { jobId: 'job-1', clientId: 'client-a', status: 'completed', submittedAt: '2026-12-02T11:00:00Z', headSha: 'abc123' },
      blocked: true,
      blockedCoordinates: [{ providerScopePath: 'org', providerProjectKey: 'project', repositoryId: 'repo-1' }],
      automaticReviewsSuppressed: true,
      pendingReview: { revisionKey: 'rev-2', reviewedRevisionKey: 'rev-1', detectedAt: '2026-12-02T12:00:00Z' },
      reviewProviderScopePath: 'org',
      reviewProviderProjectKey: 'project',
      reviewRepositoryId: 'repo-1',
      description: 'Adds the parser.',
      linkedItems: [{ key: '#5', type: 'issue', title: 'Parser', state: 'open', url: 'https://git.example.com/org/repo/issues/5' }],
      contentSource: 'live',
      contentReadAt: '2026-12-02T12:30:00Z',
      liveFailure: null,
      hasActiveReview: true,
      hasRunningReview: true,
    })
    const url = new URL(fetch.mock.calls[0]![0].url)
    expect(url.pathname).toBe('/api/clients/client-a/pull-requests/view')
    expect(Object.fromEntries(url.searchParams)).toEqual({ provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' })
  })

  it('fills the defaults for an overview without optional values', async () => {
    answer({
      reviewers: [{ person: { login: 'bob' } }, {}],
      blockedCoordinates: [{}],
      linkedItems: [{}],
      latestReview: {},
      pendingReview: {},
      author: { login: 'alice' },
    }, 200)

    const overview = await getPullRequestViewOverview('client-a', identity)

    expect(overview).toMatchObject({
      identity: { provider: 'github', host: '', repository: '', number: 0 },
      clientId: '',
      source: 'index',
      owner: null,
      repositoryPath: '',
      title: null,
      author: { login: 'alice', displayName: 'alice' },
      buildStatus: 'none',
      reviewers: [
        { person: { login: 'bob', displayName: 'bob' }, vote: 'none', isRequired: false },
        { person: { login: '', displayName: '' }, vote: 'none', isRequired: false },
      ],
      votes: 'none',
      latestReview: { jobId: '', clientId: '', status: 'pending', submittedAt: '', headSha: null },
      blocked: false,
      blockedCoordinates: [{ providerScopePath: '', providerProjectKey: '', repositoryId: '' }],
      automaticReviewsSuppressed: false,
      pendingReview: { revisionKey: '', reviewedRevisionKey: null, detectedAt: null },
      linkedItems: [{ key: '', type: '', title: '', state: null, url: null }],
      contentSource: 'retained',
      hasActiveReview: false,
      hasRunningReview: false,
    })
  })

  it('reads an overview without an author, a latest review or a pending review as null values', async () => {
    answer({}, 200)

    await expect(getPullRequestViewOverview('client-a', identity)).resolves.toMatchObject({
      author: null,
      latestReview: null,
      pendingReview: null,
      reviewers: [],
      blockedCoordinates: [],
      linkedItems: [],
    })
  })

  it('returns null when the client does not reach the pull request', async () => {
    answer({ message: 'Not found.' }, 404)

    await expect(getPullRequestViewOverview('client-a', identity)).resolves.toBeNull()
  })

  it('reports the message of the API when the overview cannot be read', async () => {
    answer({ message: 'The provider refused the read.' }, 500)

    await expect(getPullRequestViewOverview('client-a', identity)).rejects.toThrow('The provider refused the read.')
  })
})
