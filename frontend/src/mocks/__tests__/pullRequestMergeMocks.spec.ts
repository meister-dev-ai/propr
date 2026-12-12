// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse, type RequestHandler } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { buildMockPullRequests } from '@/mocks/pullRequestHubMocks'
import { mockMergeOptions } from '@/mocks/pullRequestStateMocks'
import { pullRequestViewHandlers } from '@/mocks/pullRequestViewMocks'

const BASE = 'http://mock.test/api'
const handlers: RequestHandler[] = pullRequestViewHandlers(BASE)

const ADO_1201 = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=repo-propr&number=1201'
const ADO_1187 = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=repo-propr&number=1187'
const HANDBOOK_9 = 'provider=github&host=https%3A%2F%2Fgithub.com&repository=acme%2Fhandbook&number=9'
const SHOP_39 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=39'
const GITLAB_5 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.com&repository=402&number=5'

interface Access {
  readiness: {
    state: string
    revision: { headSha: string }
    completionQueued: boolean
    mergeability: string
    mergeOptions: { strategies: { name: string }[]; defaultStrategy: string; squash: { mode: string } | null }
  }
  actions: { name: string; available: boolean; code: string | null; message: string | null }[]
  bypass: { available: boolean; code: string | null } | null
}

async function call(path: string, method = 'GET', body?: unknown): Promise<Response> {
  const init: RequestInit = { method }
  if (body !== undefined) {
    init.body = JSON.stringify(body)
    init.headers = { 'Content-Type': 'application/json' }
  }
  return (await getResponse(handlers, new Request(`${BASE}${path}`, init)))!
}

async function accessOf(identity: string): Promise<Access> {
  return (await (await call(`/clients/1/pull-requests/view/action-access?${identity}`)).json()) as Access
}

async function stateOf(identity: string): Promise<string> {
  return ((await (await call(`/clients/1/pull-requests/view?${identity}`)).json()) as { state: string }).state
}

async function merge(identity: string, body: Record<string, unknown>) {
  const response = await call(`/clients/1/pull-requests/view/merge?${identity}`, 'POST', body)
  return { status: response.status, body: (await response.json()) as Record<string, unknown> }
}

async function headOf(identity: string): Promise<string> {
  return (await accessOf(identity)).readiness.revision.headSha
}

const mergeEntry = (access: Access) => access.actions.find((action) => action.name === 'merge')!

async function actAsAdministrator(): Promise<void> {
  expect((await call('/__mock/pull-requests/view/action-role?role=clientAdministrator', 'POST')).status).toBe(200)
}

describe('pull request merge mocks', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('stores the merged state, which the overview, the pull request list and action-access show', async () => {
    const answer = await merge(SHOP_39, { headSha: await headOf(SHOP_39), strategy: 'squash', deleteSourceBranch: true })

    expect(answer.status).toBe(200)
    expect(answer.body).toMatchObject({ outcome: 'merged', note: null })
    expect(await stateOf(SHOP_39)).toBe('merged')
    expect(buildMockPullRequests().find((item) => item.provider === 'forgejo' && item.number === 39)?.state).toBe('merged')
    const access = await accessOf(SHOP_39)
    expect(access.readiness.state).toBe('merged')
    expect(mergeEntry(access)).toMatchObject({ available: false, code: 'state_changed' })
  })

  it('lists the time of the merge as the last update of the merged pull request', async () => {
    const before = Date.now()
    await merge(SHOP_39, { headSha: await headOf(SHOP_39) })

    const item = buildMockPullRequests().find((entry) => entry.provider === 'forgejo' && entry.number === 39)!
    expect(Date.parse(item.updatedAt)).toBeGreaterThanOrEqual(before)
    expect(item.updatedAt).toBe(item.closedAt)
  })

  it('keeps the source branch by default for a GitLab project without its own merge options', () => {
    expect(mockMergeOptions('gitLab', 'https://gitlab.example.com', '999').deleteSourceBranch).toEqual({ available: true, default: false, fixed: false })
    expect(mockMergeOptions('gitLab', 'https://gitlab.com', '402').deleteSourceBranch.default).toBe(true)
  })

  it('carries the merge options of the repository in the readiness', async () => {
    const options = (await accessOf(ADO_1201)).readiness.mergeOptions

    expect(options.strategies.map((strategy) => strategy.name)).toEqual(['noFastForward', 'squash', 'rebaseMerge'])
    expect(options.defaultStrategy).toBe('noFastForward')
    expect((await accessOf(GITLAB_5)).readiness.mergeOptions.squash).toEqual({ mode: 'optional', default: false })
  })

  it('queues the Azure DevOps completion of #1201, which turns merged after two reads of action-access', async () => {
    const answer = await merge(ADO_1201, { headSha: await headOf(ADO_1201), strategy: 'squash', transitionWorkItems: true })

    expect(answer.status).toBe(202)
    expect(answer.body).toMatchObject({ outcome: 'queued' })
    const first = await accessOf(ADO_1201)
    expect(first.readiness).toMatchObject({ state: 'open', completionQueued: true })
    expect(mergeEntry(first)).toMatchObject({ available: false, code: 'completion_queued' })
    expect(await stateOf(ADO_1201)).toBe('open')

    const second = await accessOf(ADO_1201)
    expect(second.readiness).toMatchObject({ state: 'merged', completionQueued: false })
    expect(await stateOf(ADO_1201)).toBe('merged')
  })

  it('merges GitHub acme/handbook #9 with the note that GitHub did not delete the source branch', async () => {
    const answer = await merge(HANDBOOK_9, { headSha: await headOf(HANDBOOK_9), strategy: 'squash', deleteSourceBranch: true })

    expect(answer.status).toBe(200)
    expect(answer.body.note).toBe('GitHub merged the pull request but did not delete the branch feature/delivery-date (HTTP 403).')
  })

  it('carries no note when the merge keeps the branch', async () => {
    const answer = await merge(HANDBOOK_9, { headSha: await headOf(HANDBOOK_9), deleteSourceBranch: false })

    expect(answer.body).toMatchObject({ outcome: 'merged', note: null })
  })

  it('answers revision_changed with the new revision after a push', async () => {
    const seen = await headOf(SHOP_39)
    const pushed = await call(`/__mock/pull-requests/view/push?${SHOP_39}`, 'POST')
    const revision = ((await pushed.json()) as { revision: { headSha: string } }).revision

    const answer = await merge(SHOP_39, { headSha: seen })

    expect(answer.status).toBe(409)
    expect(answer.body).toMatchObject({ code: 'revision_changed', revision: { headSha: revision.headSha } })
    expect(await stateOf(SHOP_39)).toBe('open')
  })

  it('refuses the blocked Azure DevOps #1187 with merge_blocked and its blockers for a Client user', async () => {
    const access = await accessOf(ADO_1187)
    expect(access.bypass).toMatchObject({ available: false, code: 'bypass_role' })
    expect(mergeEntry(access)).toMatchObject({ available: false, code: 'merge_blocked' })

    const answer = await merge(ADO_1187, { headSha: access.readiness.revision.headSha })

    expect(answer.status).toBe(409)
    expect(answer.body.code).toBe('merge_blocked')
    expect(answer.body.blockers).toEqual([
      { kind: 'approvals', name: 'Minimum number of reviewers', status: 'rejected' },
      { kind: 'checks', name: 'Build propr-ci', status: 'running' },
    ])
  })

  it('offers a Client administrator the bypass, refuses the completion without it and completes it with a reason', async () => {
    await actAsAdministrator()
    const access = await accessOf(ADO_1187)
    expect(access.bypass).toMatchObject({ available: true, code: null })
    expect(mergeEntry(access).available).toBe(true)
    const headSha = access.readiness.revision.headSha

    const refused = await merge(ADO_1187, { headSha })
    expect(refused.status).toBe(409)
    expect(refused.body.code).toBe('merge_blocked')
    expect(refused.body.error).toContain('Azure DevOps refused the completion because of the branch policies')

    const completed = await merge(ADO_1187, { headSha, bypassPolicies: true, bypassReason: 'Hotfix for the outage' })
    expect(completed.status).toBe(200)
    expect(await stateOf(ADO_1187)).toBe('merged')
  })

  it('refuses a bypass to a Client user with bypass_role and on GitHub with action_unsupported', async () => {
    const bypass = { bypassPolicies: true, bypassReason: 'Hotfix' }

    expect((await merge(ADO_1201, { headSha: await headOf(ADO_1201), ...bypass })).body.code).toBe('bypass_role')
    expect((await merge(HANDBOOK_9, { headSha: await headOf(HANDBOOK_9), ...bypass })).body.code).toBe('action_unsupported')
  })

  it('refuses a strategy that the repository does not allow', async () => {
    const answer = await merge(HANDBOOK_9, { headSha: await headOf(HANDBOOK_9), strategy: 'rebase' })

    expect(answer.status).toBe(409)
    expect(answer.body.code).toBe('strategy_not_allowed')
  })

  it('answers 400 to a request that ProPR does not accept', async () => {
    const headSha = await headOf(HANDBOOK_9)

    expect((await merge(HANDBOOK_9, {})).status).toBe(400)
    expect((await merge(HANDBOOK_9, { headSha, strategy: 'octopus' })).status).toBe(400)
    expect((await merge(HANDBOOK_9, { headSha, squash: true })).status).toBe(400)
    expect((await merge(HANDBOOK_9, { headSha, transitionWorkItems: true })).status).toBe(400)
    expect((await merge(ADO_1201, { headSha: await headOf(ADO_1201), bypassPolicies: true, bypassReason: ' ' })).status).toBe(400)
  })
})
