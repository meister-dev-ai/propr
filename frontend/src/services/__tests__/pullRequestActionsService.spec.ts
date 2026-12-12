// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import { castPullRequestVote, changePullRequestState, getPullRequestActionAccess, mergePullRequest } from '@/services/pullRequestActionsService'

const identity = { provider: 'github' as const, host: 'https://github.com', repository: 'acme/storefront', number: 7 }
const HEAD = '7a1c4e9b2d3f40516273849a0b1c2d3e4f506172'

function answer(body: unknown, status: number, headers: Record<string, string> = {}) {
  const fetch = vi.fn<(request: Request) => Promise<Response>>().mockResolvedValue(Response.json(body, { status, headers }))
  vi.stubGlobal('fetch', fetch)
  return fetch
}

const generatedAccess = {
  provider: 'github',
  token: { credentialId: 'c2', displayName: 'GitHub personal', accountLogin: 'alice' },
  code: null,
  message: null,
  isAuthor: false,
  currentVote: 'approve',
  votes: [
    { name: 'approve', label: 'Approve', available: true, code: null, message: null, requiresText: false },
    { name: 'requestChanges', label: 'Request changes', available: true, code: null, message: null, requiresText: true },
  ],
  readiness: {
    state: 'open',
    revision: { key: HEAD, headSha: HEAD, baseSha: null, iteration: null },
    authorLogin: 'carol',
    reviewers: [{ login: 'alice', displayName: 'Alice Example', vote: 'approve', isRequired: false }],
    mergeability: 'blocked',
    blockers: [{ kind: 'approvals', name: 'Required approvals are missing', status: null }],
    sourceIsFork: false,
    completionQueued: false,
    autoCompleteSetBy: null,
    mergeFailureMessage: null,
    authorApprovalCounts: null,
    checksState: 'success',
    mergeOptions: null,
  },
  readinessReadAt: '2026-12-06T10:00:00Z',
  readinessFailure: null,
  actions: [],
  bypass: null,
}

describe('pull request action API', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('reads the votes, the token and the readiness, and asks for a fresh readiness on request', async () => {
    const fetch = answer(generatedAccess, 200)

    const access = await getPullRequestActionAccess('client-a', identity, true)

    expect(access).toEqual({
      provider: 'github',
      token: { credentialId: 'c2', displayName: 'GitHub personal', accountLogin: 'alice' },
      code: null,
      message: null,
      isAuthor: false,
      currentVote: 'approve',
      votes: generatedAccess.votes,
      readiness: {
        state: 'open',
        revision: { key: HEAD, headSha: HEAD, baseSha: null, iteration: null },
        authorLogin: 'carol',
        reviewers: [{ login: 'alice', displayName: 'Alice Example', vote: 'approve', isRequired: false }],
        mergeability: 'blocked',
        blockers: [{ kind: 'approvals', name: 'Required approvals are missing', status: null }],
        sourceIsFork: false,
        completionQueued: false,
        autoCompleteSetBy: null,
        mergeFailureMessage: null,
        authorApprovalCounts: null,
        checksState: 'success',
        mergeOptions: null,
      },
      readinessReadAt: '2026-12-06T10:00:00Z',
      readinessFailure: null,
      actions: [],
      bypass: null,
    })
    const url = new URL(fetch.mock.calls[0]![0].url)
    expect(url.pathname).toBe('/api/clients/client-a/pull-requests/view/action-access')
    expect(Object.fromEntries(url.searchParams)).toEqual({
      provider: 'github', host: 'https://github.com', repository: 'acme/storefront', number: '7', fresh: 'true',
    })
  })

  it('reads an access without a readiness and without the fresh parameter', async () => {
    const fetch = answer({ provider: 'gitLab', token: null, code: 'no_covering_token', message: 'Add a token.', votes: [], readiness: null }, 200)

    const access = await getPullRequestActionAccess('client-a', identity)

    expect(access).toMatchObject({ code: 'no_covering_token', token: null, readiness: null, currentVote: null, isAuthor: false })
    expect(new URL(fetch.mock.calls[0]![0].url).searchParams.has('fresh')).toBe(false)
  })

  it('reads the actions, the bypass and the merge options of the readiness', async () => {
    const mergeOptions = {
      strategies: [{ name: 'noFastForward', label: 'Merge (no fast forward)' }, { name: 'squash', label: 'Squash commit' }],
      defaultStrategy: 'squash',
      squash: null,
      deleteSourceBranch: { available: true, default: false, fixed: false },
      takesMessage: true,
      transitionWorkItems: true,
      note: null,
    }
    answer({
      ...generatedAccess,
      provider: 'azureDevOps',
      readiness: { ...generatedAccess.readiness, mergeOptions },
      actions: [{ name: 'merge', label: 'Complete', available: false, code: 'merge_blocked', message: 'Azure DevOps does not merge the pull request now.' }],
      bypass: { available: true, code: null, message: null },
    }, 200)

    const access = await getPullRequestActionAccess('client-a', identity)

    expect(access?.readiness?.mergeOptions).toEqual(mergeOptions)
    expect(access?.actions).toEqual([{ name: 'merge', label: 'Complete', available: false, code: 'merge_blocked', message: 'Azure DevOps does not merge the pull request now.' }])
    expect(access?.bypass).toEqual({ available: true, code: null, message: null })
  })

  it('returns no access when the client does not reach the pull request', async () => {
    answer({ error: 'ProPR does not know this pull request in this client.' }, 404)

    await expect(getPullRequestActionAccess('client-a', identity)).resolves.toBeNull()
  })

  it('casts a vote with the head commit and the text, and returns the access of the answer', async () => {
    const fetch = answer({ outcome: 'voted', state: null, access: generatedAccess }, 200)

    const result = await castPullRequestVote('client-a', identity, 'requestChanges', HEAD, 'Please split the change.')

    expect(result).toMatchObject({ applied: true, outcome: 'voted', access: { currentVote: 'approve' } })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('PUT')
    expect(new URL(sent.url).pathname).toBe('/api/clients/client-a/pull-requests/view/vote')
    await expect(sent.json()).resolves.toEqual({ vote: 'requestChanges', headSha: HEAD, text: 'Please split the change.' })
  })

  it('sends a reset without a head commit and without a text', async () => {
    const fetch = answer({ outcome: 'voted', state: null, access: null }, 200)

    const result = await castPullRequestVote('client-a', identity, 'reset', null)

    expect(result).toEqual({ applied: true, outcome: 'voted', access: null, note: null })
    await expect(fetch.mock.calls[0]![0].json()).resolves.toEqual({ vote: 'reset' })
  })

  it('returns the current revision of a vote on an earlier head commit', async () => {
    answer({
      error: 'New commits arrived after you loaded the pull request. Review the new changes before you vote.',
      code: 'revision_changed',
      revision: { key: 'rev-2', headSha: 'b'.repeat(40), baseSha: null, iteration: null },
    }, 409)

    const result = await castPullRequestVote('client-a', identity, 'approve', HEAD)

    expect(result).toEqual({
      applied: false,
      code: 'revision_changed',
      message: 'New commits arrived after you loaded the pull request. Review the new changes before you vote.',
      retryAfterSeconds: null,
      providerStatus: null,
      revision: { key: 'rev-2', headSha: 'b'.repeat(40), baseSha: null, iteration: null },
      state: null,
      blockers: null,
    })
  })

  it('returns the state of a closed pull request and the wait of a limited account', async () => {
    answer({ error: 'The pull request is closed, so it takes no votes.', code: 'state_changed', state: 'closed' }, 409)
    await expect(castPullRequestVote('client-a', identity, 'approve', HEAD)).resolves.toMatchObject({ code: 'state_changed', state: 'closed' })

    answer({ error: 'GitHub limits the requests of your account.', code: 'throttled' }, 429, { 'Retry-After': '30' })
    await expect(castPullRequestVote('client-a', identity, 'approve', HEAD)).resolves.toMatchObject({ code: 'throttled', retryAfterSeconds: 30 })
  })

  it('returns the refusal of a write that the license does not cover with the code unlicensed and the message of the capability', async () => {
    const message = 'A commercial license is required to comment on pull requests and to take pull request actions in ProPR, including in self-hosted deployments.'
    const premium = { error: 'premium_feature_unavailable', feature: 'pull-request-actions', message, reason: 'noLicense' }

    answer(premium, 409)
    await expect(castPullRequestVote('client-a', identity, 'approve', HEAD)).resolves.toEqual({
      applied: false, code: 'unlicensed', message, retryAfterSeconds: null, providerStatus: null, revision: null, state: null, blockers: null,
    })
    answer(premium, 409)
    await expect(mergePullRequest('client-a', identity, { headSha: HEAD })).resolves.toMatchObject({ applied: false, code: 'unlicensed', message })
    answer(premium, 409)
    await expect(changePullRequestState('client-a', identity, 'close')).resolves.toMatchObject({ applied: false, code: 'unlicensed', message })
  })

  it('names the elevation when the refusal of a platform administrator has no message', async () => {
    answer({ code: 'elevation_required' }, 403)

    await expect(castPullRequestVote('client-a', identity, 'approve', HEAD)).resolves.toMatchObject({
      code: 'elevation_required',
      message: 'This pull request belongs to a tenant. Start an elevation for the client to vote on it.',
    })
  })

  it('reports a vote without an answer as unconfirmed', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))

    await expect(castPullRequestVote('client-a', identity, 'approve', HEAD)).resolves.toMatchObject({
      applied: false,
      code: 'write_unconfirmed',
      message: 'ProPR received no answer to the vote. Check your vote in the header before you vote again.',
    })
  })

  it('reports a server error without a refusal code as unconfirmed', async () => {
    answer({ error: 'The elevation ended.' }, 503)

    await expect(castPullRequestVote('client-a', identity, 'approve', HEAD)).resolves.toMatchObject({
      applied: false,
      code: 'write_unconfirmed',
      message: 'ProPR could not confirm the vote. Check your vote in the header before you vote again.',
    })
  })

  it('fails on a request that ProPR does not accept', async () => {
    answer({ error: 'GitHub requires a text with this vote.' }, 400)

    await expect(castPullRequestVote('client-a', identity, 'requestChanges', HEAD)).rejects.toThrow('GitHub requires a text with this vote.')
  })

  it('merges with the options of the dialog and returns the access and the note of the answer', async () => {
    const note = 'GitHub merged the pull request but did not delete the branch feature/delivery-date (HTTP 403).'
    const fetch = answer({ outcome: 'merged', state: null, access: generatedAccess, note }, 200)

    const result = await mergePullRequest('client-a', identity, { headSha: HEAD, strategy: 'squash', deleteSourceBranch: true })

    expect(result).toMatchObject({ applied: true, outcome: 'merged', access: { currentVote: 'approve' }, note })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('POST')
    expect(new URL(sent.url).pathname).toBe('/api/clients/client-a/pull-requests/view/merge')
    await expect(sent.json()).resolves.toEqual({ headSha: HEAD, strategy: 'squash', deleteSourceBranch: true })
  })

  it('returns a queued completion without an access when ProPR could not read the pull request again', async () => {
    answer({ outcome: 'queued', state: null, access: null, note: null }, 202)

    await expect(mergePullRequest('client-a', identity, { headSha: HEAD })).resolves.toEqual({ applied: true, outcome: 'queued', access: null, note: null })
  })

  it('returns the blockers of a blocked merge and the refusal of an audit history that ProPR could not write', async () => {
    answer({
      error: 'Azure DevOps refused the completion because of the branch policies: Build propr-ci.',
      code: 'merge_blocked',
      blockers: [{ kind: 'checks', name: 'Build propr-ci', status: 'running' }],
    }, 409)
    await expect(mergePullRequest('client-a', identity, { headSha: HEAD })).resolves.toMatchObject({
      applied: false,
      code: 'merge_blocked',
      blockers: [{ kind: 'checks', name: 'Build propr-ci', status: 'running' }],
    })

    answer({ error: 'ProPR could not record the bypass in the audit history.', code: 'audit_unavailable' }, 503)
    await expect(mergePullRequest('client-a', identity, { headSha: HEAD, bypassPolicies: true, bypassReason: 'Hotfix' })).resolves.toMatchObject({
      applied: false,
      code: 'audit_unavailable',
      message: 'ProPR could not record the bypass in the audit history.',
    })
  })

  it('reports a merge without an answer as unconfirmed and fails on a request that ProPR does not accept', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))
    await expect(mergePullRequest('client-a', identity, { headSha: HEAD })).resolves.toMatchObject({ applied: false, code: 'write_unconfirmed' })

    answer({ error: 'Send the full head commit of the revision that you merge in headSha.' }, 400)
    await expect(mergePullRequest('client-a', identity, { headSha: 'abc' })).rejects.toThrow('Send the full head commit')
  })

  it('sends a state action without a body to the endpoint of the action and returns the access of the answer', async () => {
    const fetch = answer({ outcome: 'drafted', state: null, access: generatedAccess, note: null }, 200)

    const result = await changePullRequestState('client-a', identity, 'draft')

    expect(result).toMatchObject({ applied: true, outcome: 'drafted', access: { currentVote: 'approve' }, note: null })
    const sent = fetch.mock.calls[0]![0]
    expect(sent.method).toBe('POST')
    expect(new URL(sent.url).pathname).toBe('/api/clients/client-a/pull-requests/view/draft')
    expect(new URL(sent.url).searchParams.get('repository')).toBe('acme/storefront')
    await expect(sent.text()).resolves.toBe('')
  })

  it('returns the refusal of a state action and reports a state action without an answer as unconfirmed', async () => {
    answer({ error: 'This pull request is merged, so it cannot be closed.', code: 'state_changed', state: 'merged' }, 409)
    await expect(changePullRequestState('client-a', identity, 'close')).resolves.toMatchObject({
      applied: false, code: 'state_changed', message: 'This pull request is merged, so it cannot be closed.', state: 'merged',
    })

    answer({ code: 'elevation_required' }, 403)
    await expect(changePullRequestState('client-a', identity, 'reopen')).resolves.toMatchObject({
      message: 'This pull request belongs to a tenant. Start an elevation for the client to change it.',
    })

    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))
    await expect(changePullRequestState('client-a', identity, 'ready')).resolves.toMatchObject({ applied: false, code: 'write_unconfirmed' })
  })
})
