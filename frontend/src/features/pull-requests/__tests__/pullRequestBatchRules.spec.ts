// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import {
  BATCH_LIMIT,
  batchClientOf,
  batchRowsOf,
  batchSummaryOf,
  batchToolbarOf,
  batchWaitNoteOf,
  isSelectable,
  waitText,
  type BatchRowResult,
  type BatchRowStatus,
} from '@/features/pull-requests/pullRequestBatchRules'
import type { ClientRole, PullRequestClient, PullRequestHubItem } from '@/services/pullRequestHubService'

function client(clientId: string, role: ClientRole | null, repositoryId = '7'): PullRequestClient {
  return {
    clientId, clientName: `Client ${clientId}`, role, providerScopePath: 'https://git.example.com', providerProjectKey: 'acme',
    repositoryId, latestReview: null, automaticReviewsSuppressed: false, hasActiveReview: false, hasRunningReview: false,
  }
}

function item(number: number, overrides: Partial<PullRequestHubItem> = {}): PullRequestHubItem {
  return {
    key: `forgejo|https://git.example.com|7|${number}`, provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme',
    repositoryPath: 'acme/shop', repositoryName: 'shop', number, title: `Pull request ${number}`, state: 'open', author: null,
    createdAt: '', updatedAt: '', closedAt: null, sourceBranch: 'feature/x', targetBranch: 'main', headSha: 'a'.repeat(40),
    webUrl: null, buildStatus: 'none', reviewers: [], votes: 'none', clients: [client('acme', 'clientUser')], latestReview: null,
    areaPaths: [], teams: [],
    ...overrides,
  }
}

const azureDevOps = (number: number, role: ClientRole | null = 'clientAdministrator', state: PullRequestHubItem['state'] = 'open') =>
  item(number, { provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com', state, clients: [client('acme', role, 'repo-propr')] })

// The session grants the role Client user in the clients acme and umbrella.
const hasUserRole = (clientId: string) => clientId === 'acme' || clientId === 'umbrella'

describe('pullRequestBatchRules', () => {
  it('lets the user select only open pull requests and drafts that a client of the user can change', () => {
    expect(isSelectable(item(1), hasUserRole)).toBe(true)
    expect(isSelectable(item(2, { state: 'draft' }), hasUserRole)).toBe(true)
    expect(isSelectable(item(3, { state: 'merged' }), hasUserRole)).toBe(false)
    expect(isSelectable(item(4, { state: 'closed' }), hasUserRole)).toBe(false)
    expect(isSelectable(item(5, { clients: [client('initech', 'clientViewer')] }), hasUserRole)).toBe(false)
  })

  it('runs each row through the first client of the row in which the user holds the role Client user', () => {
    const shared = item(6, { clients: [client('initech', 'clientViewer', '9'), client('umbrella', 'clientUser', '11'), client('acme', 'clientUser', '7')] })
    expect(batchClientOf(shared, 'merge', hasUserRole)?.clientId).toBe('umbrella')
    expect(batchClientOf(shared, 'close', hasUserRole)?.clientId).toBe('umbrella')

    const [row] = batchRowsOf([shared], 'merge', hasUserRole)
    expect(row!.identity).toEqual({ provider: 'forgejo', host: 'https://git.example.com', repository: '11', number: 6 })
  })

  it('runs a bypass through the first client with a membership as Client administrator', () => {
    const shared = item(7, { provider: 'azureDevOps', clients: [client('acme', 'clientUser'), client('umbrella', 'clientAdministrator')] })
    expect(batchClientOf(shared, 'bypass', hasUserRole)?.clientId).toBe('umbrella')
    // A platform administrator has no role in the list and passes every role check of the session.
    expect(batchClientOf(item(8, { clients: [client('acme', null)] }), 'bypass', () => true)).toBeNull()
  })

  it('disables the merge while a draft is selected and keeps the close', () => {
    const toolbar = batchToolbarOf([item(1), item(2, { state: 'draft' })])
    expect(toolbar.count).toBe(2)
    expect(toolbar.mergeBlocked).toBe('Merge is not possible while a draft is selected. Clear the drafts from the selection.')
    expect(toolbar.closeBlocked).toBeNull()
    expect(toolbar.mergeLabel).toBe('Merge')
    expect(toolbar.closeLabel).toBe('Close')
  })

  it('offers the completion with a bypass only when every row is on Azure DevOps with a membership as Client administrator', () => {
    const offered = batchToolbarOf([azureDevOps(1201), azureDevOps(1202)])
    expect(offered.bypassOffered).toBe(true)
    expect(offered.mergeLabel).toBe('Complete')
    expect(offered.closeLabel).toBe('Abandon')

    expect(batchToolbarOf([azureDevOps(1201), item(3)]).bypassOffered).toBe(false)
    expect(batchToolbarOf([azureDevOps(1201), azureDevOps(1202, 'clientUser')]).bypassOffered).toBe(false)
    expect(batchToolbarOf([azureDevOps(1201, null)]).bypassOffered).toBe(false)
    // A draft blocks the completion with a bypass as it blocks the merge.
    expect(batchToolbarOf([azureDevOps(1201), azureDevOps(1203, 'clientAdministrator', 'draft')]).mergeBlocked)
      .toBe('Complete is not possible while a draft is selected. Clear the drafts from the selection.')
  })

  it('refuses a selection of more than 50 rows with a message', () => {
    const rows = Array.from({ length: BATCH_LIMIT + 2 }, (_, index) => item(index + 1))
    const toolbar = batchToolbarOf(rows)
    const message = 'A batch holds at most 50 pull requests. Clear 2 of the 52 selected pull requests.'
    expect(toolbar.mergeBlocked).toBe(message)
    expect(toolbar.closeBlocked).toBe(message)
    expect(batchToolbarOf(rows.slice(0, BATCH_LIMIT)).closeBlocked).toBeNull()
  })

  it('counts merged, queued and unchanged rows in the summary', () => {
    const items = [1, 2, 3, 4, 5, 6, 7, 8].map((number) => item(number))
    const rows = batchRowsOf(items, 'merge', hasUserRole)
    const statuses: BatchRowStatus[] = ['merged', 'merged', 'queued', 'merged', 'refused', 'merged', 'refused', 'merged']
    const results = Object.fromEntries(rows.map((row, index) => [row.key, { status: statuses[index]!, code: null, message: null } satisfies BatchRowResult]))
    expect(batchSummaryOf(rows, results)).toBe('5 merged · 1 completion requested · 2 not changed')
  })

  it('names completed and abandoned rows in a batch of Azure DevOps pull requests, and the rows that a stop left', () => {
    const rows = batchRowsOf([azureDevOps(1), azureDevOps(2), azureDevOps(3)], 'close', hasUserRole)
    const result = (status: BatchRowStatus): BatchRowResult => ({ status, code: null, message: null })
    expect(batchSummaryOf(rows, { [rows[0]!.key]: result('closed'), [rows[1]!.key]: result('unconfirmed'), [rows[2]!.key]: result('notStarted') }))
      .toBe('1 abandoned · 1 not confirmed · 1 not started')
    expect(batchSummaryOf(rows, { [rows[0]!.key]: result('merged'), [rows[1]!.key]: result('queued'), [rows[2]!.key]: result('queued') }))
      .toBe('1 completed · 2 completions requested')
  })

  it('names the wait after a throttled refusal and the time after which the batch can start again', () => {
    expect(waitText(1)).toBe('1 second')
    expect(waitText(45)).toBe('45 seconds')
    expect(waitText(60)).toBe('1 minute')
    expect(waitText(61)).toBe('1 minute and 1 second')
    expect(waitText(150)).toBe('2 minutes and 30 seconds')
    expect(waitText(3600)).toBe('60 minutes')
    expect(batchWaitNoteOf(44, 30, '10:15:30')).toBe(
      'The provider limits the changes through your token and refused #44, so ProPR stopped the batch. ' +
      'Wait 30 seconds, until 10:15:30, and then start the batch again for the pull requests that stay selected.',
    )
  })
})
