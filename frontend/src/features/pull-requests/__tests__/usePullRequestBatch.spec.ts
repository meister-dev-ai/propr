// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { effectScope, nextTick, ref, type EffectScope } from 'vue'
import { usePullRequestBatch } from '@/features/pull-requests/usePullRequestBatch'
import type { PullRequestActionResult } from '@/services/pullRequestActionsService'
import type { ClientRole, PullRequestClient, PullRequestHubItem } from '@/services/pullRequestHubService'

const mergePullRequest = vi.fn()
const changePullRequestState = vi.fn()

vi.mock('@/services/pullRequestActionsService', () => ({
  mergePullRequest: (...args: unknown[]) => mergePullRequest(...args),
  changePullRequestState: (...args: unknown[]) => changePullRequestState(...args),
}))

const head = (number: number) => number.toString(16).padStart(40, 'a')

function client(clientId: string, role: ClientRole | null, repositoryId = '7'): PullRequestClient {
  return {
    clientId, clientName: clientId === 'acme' ? 'Acme Corp' : 'Umbrella Corp', role, providerScopePath: 'https://git.example.com',
    providerProjectKey: 'acme', repositoryId, latestReview: null, automaticReviewsSuppressed: false, hasActiveReview: false, hasRunningReview: false,
  }
}

function item(number: number, overrides: Partial<PullRequestHubItem> = {}): PullRequestHubItem {
  return {
    key: `forgejo|https://git.example.com|7|${number}`, provider: 'forgejo', hostBaseUrl: 'https://git.example.com', owner: 'acme',
    repositoryPath: 'acme/shop', repositoryName: 'shop', number, title: `Pull request ${number}`, state: 'open', author: null,
    createdAt: '', updatedAt: '', closedAt: null, sourceBranch: 'feature/x', targetBranch: 'main', headSha: head(number),
    webUrl: null, buildStatus: 'none', reviewers: [], votes: 'none', clients: [client('acme', 'clientUser')], latestReview: null,
    areaPaths: [], teams: [],
    ...overrides,
  }
}

const merged = (): PullRequestActionResult => ({ applied: true, outcome: 'merged', access: null, note: null })
const refused = (code: string, message: string, retryAfterSeconds: number | null = null): PullRequestActionResult => ({
  applied: false, code, message, retryAfterSeconds, providerStatus: null, revision: null, state: null, blockers: null,
})

// A promise that the test settles, so a call of the batch stays open until the test lets it end.
function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((settle) => { resolve = settle })
  return { promise, resolve }
}

let scope: EffectScope | null = null

function setup(items: PullRequestHubItem[], hasUserRole: (clientId: string) => boolean = () => true, licensed = true) {
  const list = ref(items)
  const onFinished = vi.fn()
  scope = effectScope()
  const batch = scope.run(() => usePullRequestBatch({ items: list, hasUserRole, licensed: () => licensed, onFinished }))!
  return { batch, list, onFinished }
}

describe('usePullRequestBatch', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  afterEach(() => {
    scope?.stop()
    scope = null
  })

  it('selects every selectable row of the list and drops rows that the list no longer shows', async () => {
    const { batch, list } = setup([item(1), item(2, { state: 'merged' }), item(3, { state: 'draft' })])
    batch.toggleAll()
    expect(batch.selected.value.map((row) => row.number)).toEqual([1, 3])
    expect(batch.allSelected.value).toBe(true)

    batch.toggle(item(1).key)
    expect(batch.someSelected.value).toBe(true)
    list.value = [item(1)]
    await nextTick()
    expect(batch.selected.value).toEqual([])
    batch.toggleAll()
    expect(batch.selected.value.map((row) => row.number)).toEqual([1])
    batch.clear()
    expect(batch.selected.value).toEqual([])
  })

  it('does not open a merge while a draft is selected, and opens a close', () => {
    const { batch } = setup([item(1), item(2, { state: 'draft' })])
    batch.toggleAll()
    batch.open('merge')
    expect(batch.phase.value).toBe('closed')
    batch.open('close')
    expect(batch.phase.value).toBe('confirm')
    expect(batch.rows.value.map((row) => row.item.number)).toEqual([1, 2])
  })

  it('merges the rows one after another with the head commit of the list, each through its client', async () => {
    const shared = item(2, { clients: [client('umbrella', 'clientUser', '11'), client('acme', 'clientUser')] })
    const { batch, onFinished } = setup([item(1), shared], (clientId) => clientId === 'umbrella' || clientId === 'acme')
    const first = deferred<PullRequestActionResult>()
    mergePullRequest.mockReturnValueOnce(first.promise).mockResolvedValueOnce(merged())
    batch.toggleAll()
    batch.open('merge')
    expect(batch.multipleClients.value).toBe(true)

    const running = batch.run()
    await flushPromises()
    expect(mergePullRequest).toHaveBeenCalledTimes(1)
    expect(mergePullRequest).toHaveBeenCalledWith('acme', { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: 1 }, { headSha: head(1) })
    expect(batch.progress.value).toBe('Merging #1 · 1 of 2')

    first.resolve(merged())
    await running
    expect(mergePullRequest).toHaveBeenCalledTimes(2)
    expect(mergePullRequest).toHaveBeenLastCalledWith('umbrella', { provider: 'forgejo', host: 'https://git.example.com', repository: '11', number: 2 }, { headSha: head(2) })
    expect(batch.phase.value).toBe('done')
    expect(batch.summary.value).toBe('2 merged')
    expect(onFinished).toHaveBeenCalledTimes(1)
    expect(batch.selected.value).toEqual([])
  })

  it('counts merged, queued and unchanged rows with the code and message of each unchanged row', async () => {
    const items = [1, 2, 3, 4].map((number) => item(number))
    const { batch } = setup(items)
    mergePullRequest
      .mockResolvedValueOnce(merged())
      .mockResolvedValueOnce(refused('revision_changed', 'New commits arrived after you loaded the pull request.'))
      .mockResolvedValueOnce({ applied: true, outcome: 'queued', access: null, note: null })
      .mockResolvedValueOnce(refused('write_unconfirmed', 'ProPR could not confirm the merge.'))
    batch.toggleAll()
    batch.open('merge')
    await batch.run()

    expect(batch.summary.value).toBe('1 merged · 1 completion requested · 1 not changed · 1 not confirmed')
    expect(batch.results.value[items[1]!.key]).toEqual({ status: 'refused', code: 'revision_changed', message: 'New commits arrived after you loaded the pull request.' })
    // The rows that were not changed stay selected for another attempt.
    expect(batch.selected.value.map((row) => row.number)).toEqual([2, 4])
  })

  it('ends the batch after the current row when the user stops it', async () => {
    const { batch } = setup([item(1), item(2), item(3)])
    const first = deferred<PullRequestActionResult>()
    changePullRequestState.mockReturnValueOnce(first.promise)
    batch.toggleAll()
    batch.open('close')
    const running = batch.run()
    await flushPromises()
    batch.close()
    expect(batch.phase.value).toBe('running')

    batch.stop()
    first.resolve({ applied: true, outcome: 'closed', access: null, note: null })
    await running
    expect(changePullRequestState).toHaveBeenCalledTimes(1)
    expect(changePullRequestState).toHaveBeenCalledWith('acme', expect.objectContaining({ number: 1 }), 'close')
    expect(batch.summary.value).toBe('1 closed · 2 not started')
  })

  it('completes Azure DevOps pull requests with a bypass and one reason for every row', async () => {
    const ado = (number: number) => item(number, {
      provider: 'azureDevOps', hostBaseUrl: 'https://dev.azure.com', clients: [client('acme', 'clientAdministrator', 'repo-propr')],
    })
    const { batch } = setup([ado(1187), ado(1196)])
    mergePullRequest.mockResolvedValue(merged())
    batch.toggleAll()
    expect(batch.toolbar.value.bypassOffered).toBe(true)
    batch.open('bypass')
    expect(batch.canRun.value).toBe(false)
    batch.reason.value = '  Release freeze ends today.  '
    expect(batch.canRun.value).toBe(true)
    await batch.run()

    expect(mergePullRequest.mock.calls).toEqual([
      ['acme', expect.objectContaining({ number: 1187, repository: 'repo-propr' }), {
        headSha: head(1187), bypassPolicies: true, bypassReason: 'Release freeze ends today.',
      }],
      ['acme', expect.objectContaining({ number: 1196, repository: 'repo-propr' }), {
        headSha: head(1196), bypassPolicies: true, bypassReason: 'Release freeze ends today.',
      }],
    ])
    expect(batch.summary.value).toBe('2 completed')
  })

  it('ends the batch at a throttled refusal and names the wait before the remaining rows can start', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date(2026, 11, 8, 10, 15, 0))
    try {
      const { batch, onFinished } = setup([item(1), item(2), item(3), item(4)])
      mergePullRequest
        .mockResolvedValueOnce(merged())
        .mockResolvedValueOnce(refused('throttled', 'Forgejo limits the requests of your token.', 30))
      batch.toggleAll()
      batch.open('merge')
      await batch.run()

      expect(mergePullRequest).toHaveBeenCalledTimes(2)
      expect(batch.summary.value).toBe('1 merged · 1 not changed · 2 not started')
      expect(batch.results.value[item(2).key]).toEqual({ status: 'refused', code: 'throttled', message: 'Forgejo limits the requests of your token.' })
      const until = new Date(2026, 11, 8, 10, 15, 30).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })
      expect(batch.waitNote.value).toBe(
        'The provider limits the changes through your token and refused #2, so ProPR stopped the batch. ' +
        `Wait 30 seconds, until ${until}, and then start the batch again for the pull requests that stay selected.`,
      )
      expect(batch.selected.value.map((row) => row.number)).toEqual([2, 3, 4])
      expect(onFinished).toHaveBeenCalledTimes(1)

      // A new batch starts without the wait of the earlier one.
      batch.close()
      batch.open('merge')
      expect(batch.waitNote.value).toBeNull()
    } finally {
      vi.useRealTimers()
    }
  })

  it('waits one minute after a throttled refusal without a wait in the answer', async () => {
    const { batch } = setup([item(1), item(2)])
    mergePullRequest.mockResolvedValueOnce(refused('throttled', 'GitHub limits the requests of your token.'))
    batch.toggleAll()
    batch.open('merge')
    await batch.run()

    expect(mergePullRequest).toHaveBeenCalledTimes(1)
    expect(batch.summary.value).toBe('1 not changed · 1 not started')
    expect(batch.waitNote.value).toContain('Wait 1 minute, until ')
  })

  it('keeps the checkboxes of the rows but offers no row for selection and opens no batch without a license for pull request actions', () => {
    const { batch } = setup([item(1), item(2, { state: 'draft' }), item(3, { state: 'merged' })], () => true, false)

    expect(batch.checkable.value.map((row) => row.number)).toEqual([1, 2])
    expect(batch.hasCheckbox(item(1))).toBe(true)
    expect(batch.hasCheckbox(item(3, { state: 'merged' }))).toBe(false)
    expect(batch.selectable.value).toEqual([])
    batch.toggleAll()
    batch.toggle(item(1).key)
    expect(batch.selected.value).toEqual([])
    batch.open('close')
    expect(batch.phase.value).toBe('closed')
  })

  it('ends the batch at a refusal for the license, because ProPR refuses every further row for the same reason', async () => {
    const { batch, onFinished } = setup([item(1), item(2), item(3)])
    const message = "This installation's license does not cover pull request actions. A license that includes them is required."
    mergePullRequest.mockResolvedValueOnce(refused('unlicensed', message))
    batch.toggleAll()
    batch.open('merge')
    await batch.run()

    expect(mergePullRequest).toHaveBeenCalledTimes(1)
    expect(batch.results.value[item(1).key]).toEqual({ status: 'refused', code: 'unlicensed', message })
    expect(batch.summary.value).toBe('1 not changed · 2 not started')
    expect(batch.waitNote.value).toBeNull()
    expect(onFinished).toHaveBeenCalledTimes(1)
  })

  it('reports a failed request and a row without a head commit as not changed, and goes on with the next row', async () => {
    const { batch } = setup([item(1, { headSha: null }), item(2), item(3)])
    mergePullRequest.mockRejectedValueOnce(new Error('The client does not reach this pull request.')).mockResolvedValueOnce(merged())
    batch.toggleAll()
    batch.open('merge')
    await batch.run()

    expect(mergePullRequest).toHaveBeenCalledTimes(2)
    expect(batch.results.value[item(1).key]!.message).toBe('The list holds no head commit of this pull request. Refresh the list and try again.')
    expect(batch.results.value[item(2).key]).toEqual({ status: 'refused', code: null, message: 'The client does not reach this pull request.' })
    expect(batch.summary.value).toBe('1 merged · 2 not changed')
  })
})
