// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse, type RequestHandler } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { listMockPullRequests } from '@/mocks/pullRequestHubMocks'
import { pullRequestViewHandlers } from '@/mocks/pullRequestViewMocks'
import { pullRequestVoteHandlers, type VoteTarget } from '@/mocks/pullRequestVoteMocks'

const BASE = 'http://mock.test/api'
const viewHandlers = pullRequestViewHandlers(BASE)

const GITLAB_5 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.com&repository=402&number=5'
const SHOP_39 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=39'

interface Readiness {
  mergeability: string
  blockers: { kind: string; name: string; status: string | null }[]
  revision: { headSha: string | null }
}

async function call(handlers: RequestHandler[], path: string, method = 'GET', body?: unknown): Promise<Response> {
  const init: RequestInit = { method }
  if (body !== undefined) {
    init.body = JSON.stringify(body)
    init.headers = { 'Content-Type': 'application/json' }
  }
  return (await getResponse(handlers, new Request(`${BASE}${path}`, init)))!
}

async function readinessOf(handlers: RequestHandler[], identity: string): Promise<Readiness> {
  return ((await (await call(handlers, `/clients/1/pull-requests/view/action-access?${identity}`)).json()) as { readiness: Readiness }).readiness
}

async function vote(handlers: RequestHandler[], identity: string, name: string, headSha: string | null, text: string | null = null): Promise<Readiness> {
  const response = await call(handlers, `/clients/1/pull-requests/view/vote?${identity}`, 'PUT', { vote: name, headSha, text })
  expect(response.status).toBe(200)
  return ((await response.json()) as { access: { readiness: Readiness } }).access.readiness
}

// A GitLab merge request on gitlab.com, for which alice holds a token, that GitLab could merge.
function mergeableMergeRequest(): VoteTarget {
  const revision = { key: 'r1', headSha: 'e'.repeat(40), baseSha: null, iteration: null }
  return {
    provider: 'gitLab', hostBaseUrl: 'https://gitlab.com', repositoryId: '403', number: 9, clientName: 'Acme Corp', owner: 'acme',
    live: true, state: 'open', authorLogin: 'carol', reviewers: [], revision: () => revision, push: () => revision,
  }
}

interface ActionEntry {
  name: string
  label: string
  available: boolean
  code: string | null
  message: string | null
}

interface ActionAccess {
  actions: ActionEntry[]
  bypass: { available: boolean; code: string | null; message: string | null } | null
}

// A pull request in a client that reads it live, for which alice holds a token.
function targetOf(provider: VoteTarget['provider'], hostBaseUrl: string, repositoryId: string, number: number, state: string): VoteTarget {
  const revision = { key: 'r1', headSha: 'e'.repeat(40), baseSha: null, iteration: null }
  return {
    provider, hostBaseUrl, repositoryId, number, clientName: 'Acme Corp', owner: 'acme',
    live: true, state, authorLogin: 'carol', reviewers: [], revision: () => revision, push: () => revision,
  }
}

async function actionAccessOf(target: VoteTarget): Promise<ActionAccess> {
  const handlers = pullRequestVoteHandlers(BASE, () => target)
  const response = await call(handlers, `/clients/1/pull-requests/view/action-access?provider=${target.provider}&number=${target.number}`)
  return (await response.json()) as ActionAccess
}

const actionOf = (access: ActionAccess, name: string) => access.actions.find((action) => action.name === name)!

describe('pull request vote mocks', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('counts the approval of alice toward the required approvals and restores the blocker after the reset', async () => {
    const before = await readinessOf(viewHandlers, GITLAB_5)
    expect(before).toMatchObject({ mergeability: 'blocked', blockers: [{ kind: 'approvals', name: '0 of 1 required approvals' }] })

    const approved = await vote(viewHandlers, GITLAB_5, 'approve', before.revision.headSha)
    expect(approved).toMatchObject({ mergeability: 'mergeable', blockers: [] })
    expect(await readinessOf(viewHandlers, GITLAB_5)).toMatchObject({ mergeability: 'mergeable', blockers: [] })

    const reset = await vote(viewHandlers, GITLAB_5, 'reset', null)
    expect(reset).toEqual(expect.objectContaining({ mergeability: before.mergeability, blockers: before.blockers }))
  })

  it('blocks a GitLab merge request that GitLab could merge with the change request of alice, until she removes it', async () => {
    const target = mergeableMergeRequest()
    const handlers = pullRequestVoteHandlers(BASE, () => target)
    const identity = 'provider=gitLab&host=https%3A%2F%2Fgitlab.com&repository=403&number=9'
    expect(await readinessOf(handlers, identity)).toMatchObject({ mergeability: 'mergeable', blockers: [] })

    const requested = await vote(handlers, identity, 'requestChanges', target.revision().headSha)
    expect(requested).toMatchObject({ mergeability: 'blocked', blockers: [{ kind: 'changesRequested', name: 'A reviewer requested changes' }] })

    expect(await vote(handlers, identity, 'reset', null)).toMatchObject({ mergeability: 'mergeable', blockers: [] })
  })

  it('keeps the reason of a GitLab merge request that is blocked already when alice requests changes', async () => {
    const before = await readinessOf(viewHandlers, GITLAB_5)

    const requested = await vote(viewHandlers, GITLAB_5, 'requestChanges', before.revision.headSha)

    expect(requested).toMatchObject({ mergeability: 'blocked', blockers: [{ kind: 'approvals', name: '0 of 1 required approvals' }] })
  })

  it('leaves a Forgejo pull request mergeable after a change request, as the readiness of ProPR does', async () => {
    const before = await readinessOf(viewHandlers, SHOP_39)
    expect(before.mergeability).toBe('mergeable')

    const requested = await vote(viewHandlers, SHOP_39, 'requestChanges', before.revision.headSha, 'Please split the change.')

    expect(requested).toMatchObject({ mergeability: 'mergeable', blockers: [] })
  })

  it('lists the actions of an open GitHub pull request under the labels of GitHub, without a bypass', async () => {
    const access = await actionAccessOf(targetOf('github', 'https://github.com', 'acme/shop', 3, 'open'))

    expect(access.actions.map((action) => action.label)).toEqual(['Merge', 'Close', 'Reopen', 'Ready for review', 'Convert to draft'])
    expect(actionOf(access, 'merge').available).toBe(true)
    expect(actionOf(access, 'close').available).toBe(true)
    expect(actionOf(access, 'reopen')).toMatchObject({ available: false, code: 'state_changed', message: 'This pull request is open.' })
    expect(actionOf(access, 'ready')).toMatchObject({ available: false, code: 'state_changed', message: 'This pull request is not a draft.' })
    expect(actionOf(access, 'draft')).toMatchObject({ available: true, code: null, message: null })
    expect(access.bypass).toBeNull()
  })

  it('notes that Azure DevOps removes the votes of a new draft', async () => {
    const access = await actionAccessOf(targetOf('azureDevOps', 'https://dev.azure.com', 'repo-other', 4, 'open'))

    expect(actionOf(access, 'draft')).toMatchObject({
      label: 'Mark as draft',
      available: true,
      message: 'Azure DevOps removes all votes of the pull request when it becomes a draft.',
    })
  })

  it('offers the publishing of a Forgejo draft with the note that ProPR changes the title', async () => {
    const access = await actionAccessOf(targetOf('forgejo', 'https://git.example.com', '7', 41, 'draft'))

    expect(actionOf(access, 'ready')).toMatchObject({
      label: 'Mark as ready',
      available: true,
      message: 'Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.',
    })
    expect(actionOf(access, 'draft')).toMatchObject({ available: false, code: 'state_changed', message: 'This pull request is already a draft.' })
  })

  it('offers only the reactivation of an abandoned Azure DevOps pull request', async () => {
    const access = await actionAccessOf(targetOf('azureDevOps', 'https://dev.azure.com', 'repo-other', 4, 'closed'))

    expect(access.actions.filter((action) => action.available).map((action) => action.label)).toEqual(['Reactivate'])
    expect(actionOf(access, 'merge')).toMatchObject({ code: 'state_changed', message: 'This pull request is closed. Reopen it before you merge it.' })
    expect(access.bypass).toMatchObject({ available: false, code: 'state_changed' })
  })

  it('refuses alice the bypass of the blocking branch policies of an Azure DevOps pull request, so the completion stays blocked', async () => {
    const access = await actionAccessOf(targetOf('azureDevOps', 'https://dev.azure.com', 'repo-propr', 1187, 'open'))

    expect(access.bypass).toMatchObject({ available: false, code: 'bypass_role' })
    expect(actionOf(access, 'merge')).toMatchObject({
      label: 'Complete',
      available: false,
      code: 'merge_blocked',
      message: 'Azure DevOps does not merge the pull request now: Minimum number of reviewers; Build propr-ci.',
    })
  })

  it('reports the conflicts of a GitHub pull request as the reason against the merge', async () => {
    const access = await actionAccessOf(targetOf('github', 'https://github.com', 'acme/storefront', 7, 'open'))

    expect(actionOf(access, 'merge')).toMatchObject({ available: false, code: 'merge_conflict' })
  })

  it('refuses every action of victor with action_role', async () => {
    expect((await call(viewHandlers, '/__mock/pull-requests/view/comment-user?name=victor', 'POST')).status).toBe(200)

    const access = await actionAccessOf(targetOf('forgejo', 'https://git.example.com', '7', 39, 'open'))

    expect(access.actions.every((action) => !action.available && action.code === 'action_role')).toBe(true)
    expect(access.bypass).toBeNull()
  })

  it('lists the role Client viewer for victor in every client, and the roles of alice after the switch back', async () => {
    const roles = () => new Set(listMockPullRequests(new URL(`${BASE}/pull-requests`)).items.flatMap((item) => item.clients.map((client) => client.role)))
    expect((await call(viewHandlers, '/__mock/pull-requests/view/comment-user?name=victor', 'POST')).status).toBe(200)
    expect(roles()).toEqual(new Set(['clientViewer']))

    expect((await call(viewHandlers, '/__mock/pull-requests/view/comment-user?name=alice', 'POST')).status).toBe(200)
    expect(roles()).toEqual(new Set(['clientUser']))
  })
})
