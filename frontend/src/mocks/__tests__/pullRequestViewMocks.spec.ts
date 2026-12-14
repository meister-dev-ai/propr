// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { pullRequestActionHandlers } from '@/mocks/pullRequestHubActionMocks'
import { pullRequestViewHandlers } from '@/mocks/pullRequestViewMocks'

const BASE = 'http://mock.test/api'
const handlers = pullRequestViewHandlers(BASE)

async function read(path: string, method = 'GET'): Promise<Response | undefined> {
  return getResponse(handlers, new Request(`${BASE}${path}`, { method }))
}

const SHOP_42 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=42'
const SHOP_39 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=39'
const BACKEND_42 = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=backend-service&number=42'

const FULL_HASH = /^[0-9a-f]{40}$/

interface Files {
  source: string
  revision: { key: string; headSha: string | null; baseSha: string | null }
  lastReviewedHeadSha: string | null
  files: { filePath: string; originalPath: string | null; changeType: string; revisionKey: string; additions: number | null; deletions: number | null }[]
}

async function files(clientId: string, identity: string, compareTo?: string): Promise<Files> {
  const comparison = compareTo ? `&compareTo=${compareTo}` : ''
  return await (await read(`/clients/${clientId}/pull-requests/view/files?${identity}${comparison}`))!.json() as Files
}

async function fileDiff(clientId: string, identity: string, revision: string, path: string, compareTo?: string): Promise<Response | undefined> {
  const comparison = compareTo ? `&compareTo=${compareTo}` : ''
  return read(`/clients/${clientId}/pull-requests/view/file-diff?${identity}&revision=${encodeURIComponent(revision)}&path=${encodeURIComponent(path)}${comparison}`)
}

const STOREFRONT_7 = 'provider=github&host=https%3A%2F%2Fgithub.com&repository=acme%2Fstorefront&number=7'
const PLATFORM_SHOP_12 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.example.com&repository=301&number=12'
const WEB_5 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.com&repository=402&number=5'
const SHOP_37 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=37'

interface Commits {
  source: string
  liveFailure: string | null
  revision: { key: string } | null
  commits: { sha: string; parents: string[]; subject: string | null; message: string | null; messageTruncated: boolean; authorName: string | null }[]
  truncated: boolean
  limit: number
}

async function commits(clientId: string, identity: string): Promise<Commits> {
  return await (await read(`/clients/${clientId}/pull-requests/view/commits?${identity}`))!.json() as Commits
}

describe('pull request view mocks', () => {
  // The Reviews tab of backend-service #42 lists job-123 as completed and job-122 as superseded. Their job pages show
  // the same status, tokens and cost.
  it('answers the job pages of the review history jobs with the values of their rows', async () => {
    const reviews = await read('/pull-requests/view/reviews?provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=backend-service&number=42&page=1&pageSize=20')
    const rows = (await reviews!.json() as { jobs: { jobId: string; status: string; totalInputTokens: number; totalEstimatedCostUsd: number | null }[] }).jobs

    for (const row of rows) {
      const detail = await (await read(`/jobs/${row.jobId}`))!.json() as { status: string; totalInputTokens: number; totalEstimatedCostUsd: number | null }
      expect(detail, row.jobId).toMatchObject({ status: row.status, totalInputTokens: row.totalInputTokens, totalEstimatedCostUsd: row.totalEstimatedCostUsd })
    }
    expect(rows.map((row) => [row.jobId, row.status])).toEqual([['job-123', 'completed'], ['job-122', 'superseded']])
    expect((await read('/jobs/job-122/result'))?.status).toBe(404)
    const protocol = await (await read('/jobs/job-123/protocol'))!.json() as { totalInputTokens: number }[]
    expect(protocol.map((pass) => pass.totalInputTokens)).toEqual([12_000])
  })

  // The rows of acme/shop #42 and backend-service #42 hold completed, failed and superseded jobs and a thread pass. Each
  // row has the completion time of its job page, and every finished job has one. A row has a protocol exactly when the
  // job page lists protocol passes.
  it('gives every row of the Reviews tab the completion time and the protocol of its job page', async () => {
    type Row = { jobId: string; status: string; completedAt: string | null; hasProtocol: boolean }
    type Pass = { threadPassId: string; hasProtocol: boolean }
    const finished = new Set(['completed', 'failed', 'stopped', 'superseded', 'cancelled', 'admissionRefused'])
    const statuses = new Set<string>()
    const passesOf: [string, string[]][] = [[SHOP_42, ['thread-pass-cart-1']], [BACKEND_42, []]]
    for (const [identity, passIds] of passesOf) {
      for (const page of [1, 2]) {
        const reviews = await (await read(`/pull-requests/view/reviews?${identity}&page=${page}&pageSize=20`))!.json() as { jobs: Row[]; threadPasses: Pass[] }
        expect(reviews.threadPasses.map((pass) => pass.threadPassId)).toEqual(passIds)
        for (const row of reviews.jobs) {
          const detail = await (await read(`/jobs/${row.jobId}`))!.json() as { completedAt: string | null }
          const protocol = await (await read(`/jobs/${row.jobId}/protocol`))!.json() as unknown[]
          expect(row.completedAt, row.jobId).toBe(detail.completedAt)
          expect(row.completedAt !== null, row.jobId).toBe(finished.has(row.status))
          expect(row.hasProtocol, row.jobId).toBe(protocol.length > 0)
          statuses.add(row.status)
        }
        for (const pass of reviews.threadPasses) {
          const protocol = await (await read(`/jobs/${pass.threadPassId}/protocol`))!.json() as unknown[]
          expect(pass.hasProtocol, pass.threadPassId).toBe(protocol.length > 0)
        }
      }
    }
    expect([...statuses].sort()).toEqual(['completed', 'failed', 'superseded'])
  })

  // Acme Corp starts a review of acme/billing #15 and stops it before its first file. The row of the review has no
  // protocol, and the row and the job page give the time of the stop.
  it('lists a review stopped before its first file without a protocol and with the time of its stop', async () => {
    type Row = { jobId: string; status: string; completedAt: string | null; hasProtocol: boolean }
    const actions = pullRequestActionHandlers(BASE)
    const post = (path: string) => getResponse(actions, new Request(`${BASE}/clients/1/reviewing/jobs/${path}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '8', pullRequestId: 15 }),
    }))
    const billing = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=8&number=15'
    const rows = async () => (await (await read(`/pull-requests/view/reviews?${billing}&page=1&pageSize=20`))!.json() as { jobs: Row[] }).jobs

    const { jobId } = await (await post('by-coordinates'))!.json() as { jobId: string }
    const queued = (await rows()).find((row) => row.jobId === jobId)
    await post('by-coordinates/stop')
    const stopped = (await rows()).find((row) => row.jobId === jobId)
    const detail = await (await getResponse(actions, new Request(`${BASE}/jobs/${jobId}`)))!.json() as { completedAt: string | null }

    expect(queued).toMatchObject({ status: 'pending', completedAt: null, hasProtocol: false })
    expect(stopped).toMatchObject({ status: 'stopped', hasProtocol: false })
    expect(stopped?.completedAt).toEqual(expect.any(String))
    expect(detail.completedAt).toBe(stopped?.completedAt)
  })

  // The aggregate breakdown sums the breakdowns of the jobs by connection category and model, so the usage of job-123
  // stays under its model.
  it('sums the breakdowns of the jobs into the aggregate breakdown by category and model', async () => {
    type Entry = { connectionCategory: string; modelId: string; totalInputTokens: number; totalOutputTokens: number }
    const reviews = await (await read('/pull-requests/view/reviews?provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=backend-service&number=42&page=1&pageSize=20'))!
      .json() as { aggregatedTokenBreakdown: Entry[]; jobs: { tokenBreakdown: Entry[] }[] }

    const expected = new Map<string, number>()
    for (const entry of reviews.jobs.flatMap((job) => job.tokenBreakdown)) {
      const key = `${entry.connectionCategory}|${entry.modelId}`
      expected.set(key, (expected.get(key) ?? 0) + entry.totalInputTokens)
    }
    expect(new Map(reviews.aggregatedTokenBreakdown.map((entry) => [`${entry.connectionCategory}|${entry.modelId}`, entry.totalInputTokens]))).toEqual(expected)
    expect(reviews.aggregatedTokenBreakdown.some((entry) => entry.modelId === 'claude-opus-4-5')).toBe(true)
  })

  // The Reviews tab of the cart pull requests links thread-pass-cart-1 to its job page, which shows the tokens and the
  // cost of its row. A thread pass has no review result.
  it('answers the job page and the protocol of the listed thread pass', async () => {
    const detail = await (await read('/jobs/thread-pass-cart-1'))!.json() as { id: string; status: string; totalInputTokens: number; totalEstimatedCostUsd: number }
    const protocol = await (await read('/jobs/thread-pass-cart-1/protocol'))!.json() as { jobId: string; totalInputTokens: number }[]

    expect(detail).toMatchObject({ id: 'thread-pass-cart-1', status: 'completed', totalInputTokens: 3_400, totalEstimatedCostUsd: 0.0081 })
    expect(protocol.map((pass) => [pass.jobId, pass.totalInputTokens])).toEqual([['thread-pass-cart-1', 3_400]])
    expect((await read('/jobs/thread-pass-cart-1/result'))?.status).toBe(404)
  })

  // Acme Corp lists acme/shop #42, so the view reads it live: the overview carries the description and the linked
  // issue, and the conversation marks the comment of ProPR with its review job. The overview and the conversation have
  // their own copies, so the first read of the conversation after the overview is live, and the second comes from the
  // copy of the conversation.
  it('answers the live overview, the conversation and the state of a listed pull request', async () => {
    const overview = await (await read(`/clients/1/pull-requests/view?${SHOP_42}`))!.json() as {
      contentSource: string; description: string | null; linkedItems: { state: string | null }[]
    }
    const threads = await (await read(`/clients/1/pull-requests/view/threads?${SHOP_42}`))!.json() as {
      source: string; readAt: string | null; threads: { kind: string; comments: { isAiAuthored: boolean; originatingJobId: string | null }[] }[]
    }
    const again = await (await read(`/clients/1/pull-requests/view/threads?${SHOP_42}`))!.json() as typeof threads
    const state = await (await read(`/clients/1/pull-requests/view/state?${SHOP_42}`))!.json() as {
      source: string; threadCount: number; stamp?: string | null; threadsReadAt: string | null
    }

    expect(['live', 'copy']).toContain(overview.contentSource)
    expect(overview.description).toContain('#3')
    expect(overview.linkedItems.map((item) => item.state)).toEqual(['open'])
    expect(threads.source).toBe('live')
    expect(threads.threads.map((thread) => thread.kind)).toEqual(['general', 'general', 'reviewSummary', 'file', 'file', 'file', 'general', 'reviewSummary'])
    expect(threads.threads.filter((thread) => thread.comments[0]!.isAiAuthored).map((thread) => thread.comments[0]!.originatingJobId))
      .toEqual(['job-hub-1', 'job-hub-1', 'job-hub-1'])
    expect(again).toEqual({ ...threads, source: 'copy' })
    expect(state.source).toBe('copy')
    expect(state.threadsReadAt).toBe(threads.readAt)
    expect(state.threadCount).toBe(8)
    expect(typeof state.stamp).toBe('string')
    expect(state.stamp).not.toBe('')
  })

  it('refuses a second refresh within ten seconds', async () => {
    const first = await read(`/clients/3/pull-requests/view/refresh?${SHOP_42}`, 'POST')
    const second = await read(`/clients/3/pull-requests/view/refresh?${SHOP_42}`, 'POST')

    expect(first?.status).toBe(200)
    expect(second?.status).toBe(429)
    expect(await second!.json()).toMatchObject({ code: 'refresh_too_soon' })
    expect(second!.headers.get('Retry-After')).not.toBeNull()
  })

  // backend-service #42 appears only in the review history, so Acme Corp does not cover it: the conversation comes from
  // the retained threads, dated by the newest of them, and the state is unavailable, also after a refresh.
  it('answers the retained conversation and an unavailable state for a pull request of the review history only', async () => {
    const backend = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=backend-service&number=42'
    const threads = await (await read(`/clients/1/pull-requests/view/threads?${backend}`))!.json() as {
      source: string; liveFailure: string | null; readAt: string | null; threads: { kind: string; filePath: string | null; updatedAt: string }[]
    }
    const state = await (await read(`/clients/1/pull-requests/view/state?${backend}`))!.json() as { source: string; liveFailure: string | null; threadsReadAt: string | null }
    const refresh = await (await read(`/clients/1/pull-requests/view/refresh?${backend}`, 'POST'))!.json() as typeof state

    expect(threads).toMatchObject({ source: 'retained', liveFailure: 'notCovered' })
    expect(threads.threads.map((thread) => [thread.kind, thread.filePath])).toEqual([['general', null], ['file', 'src/auth/middleware.ts']])
    expect(threads.readAt).toBe(threads.threads.map((thread) => thread.updatedAt).sort().at(-1))
    expect(state).toMatchObject({ source: 'unavailable', liveFailure: 'notCovered', threadsReadAt: null })
    expect(refresh).toMatchObject({ source: 'unavailable', liveFailure: 'notCovered' })
  })

  it('answers the findings of the comments of ProPR on acme/shop #42 in Acme Corp and nothing for another scope', async () => {
    const findings = await (await read('/code-quality/findings?clientId=1&repositoryId=7&pullRequestId=42&offset=0&limit=200'))!.json() as { providerThreadId: string; jobId: string }[]

    expect(findings.map((finding) => [finding.providerThreadId, finding.jobId]))
      .toEqual([['file:src/cart.ts:40:9003', 'job-hub-1'], ['file:src/discounts.ts:22:9010', 'job-hub-1']])
    expect(await read('/code-quality/findings?clientId=3&repositoryId=7&pullRequestId=42')).toBeUndefined()
  })

  // Stopping the reviews of acme/shop #42 in Umbrella Corp pauses its automatic reviews, which the header shows, so
  // the state stamp changes and a polling view reloads the overview.
  it('changes the state stamp when a review action changes the latest review or the pause', async () => {
    type State = { stamp: string }
    const before = await (await read(`/clients/3/pull-requests/view/state?${SHOP_42}`))!.json() as State
    const stop = await getResponse(pullRequestActionHandlers(BASE), new Request(`${BASE}/clients/3/reviewing/jobs/by-coordinates/stop`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', pullRequestId: 42 }),
    }))
    const after = await (await read(`/clients/3/pull-requests/view/state?${SHOP_42}`))!.json() as State

    expect(stop?.status).toBe(200)
    expect(after.stamp).not.toBe(before.stamp)
  })

  it('leaves the jobs that no Reviews tab lists to the next handler', async () => {
    expect(await read('/jobs/job-124')).toBeUndefined()
  })

  // acme/shop #42 changes one file of each kind. The first read of the revision is live and the next one comes from the
  // copy. The diff of the renamed file names both paths, the image has no diff, and a file outside the list is not found.
  it('answers the changed files and the diffs of a listed pull request', async () => {
    const first = await files('1', SHOP_42)
    const again = await files('1', SHOP_42)
    const renamed = await (await fileDiff('1', SHOP_42, first.revision.key, 'src/pricing.ts'))!.json() as { unifiedDiff: string; originalPath: string }
    const image = await (await fileDiff('1', SHOP_42, first.revision.key, 'assets/discount-badge.png'))!.json() as { availability: string; isBinary: boolean }
    const unchanged = await fileDiff('1', SHOP_42, first.revision.key, 'README.md')

    expect(first.source).toBe('live')
    expect(again.source).toBe('copy')
    expect(first.lastReviewedHeadSha).toBe('a1b2c3de5b61f6ae984412a919e66e3249cca770')
    expect(first.revision.headSha).toMatch(FULL_HASH)
    expect(first.revision.baseSha).toMatch(FULL_HASH)
    expect(first.files.map((file) => [file.filePath, file.changeType])).toEqual([
      ['src/cart.ts', 'Modified'], ['src/discounts.ts', 'Added'], ['src/legacy-coupons.ts', 'Deleted'], ['src/pricing.ts', 'Renamed'],
      ['assets/discount-badge.png', 'Added'],
    ])
    expect(first.files.every((file) => file.revisionKey === first.revision.key)).toBe(true)
    expect(first.files[0]).toMatchObject({ additions: 2, deletions: 1 })
    expect(renamed.originalPath).toBe('src/prices.ts')
    expect(renamed.unifiedDiff.startsWith('--- a/src/prices.ts\n+++ b/src/pricing.ts\n')).toBe(true)
    expect(image).toMatchObject({ availability: 'Binary', isBinary: true })
    expect(unchanged?.status).toBe(404)
  })

  // backend-service #42 is the large pull request of the review workspace: 451 files of Azure DevOps without line counts
  // in the file list. Each file has a diff of 400 lines in one hunk, in which four lines of the base are replaced, and the
  // diff counts its changed lines. The mock builds every diff the same way, so the test reads the diffs of the first file,
  // of the first and the last generated file of each folder and of the last file. Reading all 451 diffs took up to a
  // minute on a loaded machine.
  it('lists the 451 files of the large pull request of the review history, each with a diff of 400 lines', async () => {
    type Diff = { unifiedDiff: string; additions: number; deletions: number }
    const large = await files('1', BACKEND_42)
    const paths = large.files.map((file) => file.filePath)
    const authFiles = paths.filter((path) => path.startsWith('src/auth/file-'))
    const billingFiles = paths.filter((path) => path.startsWith('src/billing/file-'))
    const sampled = [...new Set([paths[0]!, authFiles[0]!, authFiles.at(-1)!, billingFiles[0]!, billingFiles.at(-1)!, paths.at(-1)!])]
    const diffs = await Promise.all(sampled.map(async (path) => await (await fileDiff('1', BACKEND_42, 'rev-2', path))!.json() as Diff))

    expect(large.revision).toMatchObject({ key: 'rev-2', headSha: expect.stringMatching(FULL_HASH), baseSha: expect.stringMatching(FULL_HASH) })
    expect(large.lastReviewedHeadSha).toBe(large.revision.headSha)
    expect(large.files).toHaveLength(451)
    expect(paths[0]).toBe('src/auth/middleware.ts')
    expect(authFiles).toHaveLength(300)
    expect(large.files.every((file) => file.changeType === 'Modified' && file.additions === null)).toBe(true)
    diffs.forEach((diff, index) => {
      const lines = diff.unifiedDiff.split('\n')
      expect(lines.slice(0, 3), sampled[index]).toEqual([`--- a/${sampled[index]}`, `+++ b/${sampled[index]}`, '@@ -1,396 +1,396 @@'])
      expect(lines.slice(3), sampled[index]).toHaveLength(400)
      expect(diff, sampled[index]).toMatchObject({ additions: 4, deletions: 4 })
    })
    expect(sampled.at(-1)).toBe(paths[450])
    expect(diffs.at(-1)!.unifiedDiff).toContain("export const source = 'src/billing/file-449.ts'")
    expect(diffs.at(-1)!.unifiedDiff).toContain('-export const value12 = 12\n+export const value12 = 120')
  })

  // The API accepts only a full commit hash as compareTo, and only the head of a completed review of the client.
  it('refuses a comparison that is malformed or not the head commit of a completed review in the client', async () => {
    const revision = (await files('1', SHOP_42)).revision.key
    const unknown = await read(`/clients/1/pull-requests/view/files?${SHOP_42}&compareTo=${'f'.repeat(40)}`)
    const short = await read(`/clients/1/pull-requests/view/files?${SHOP_42}&compareTo=a1b2c3d`)
    const shortDiff = await fileDiff('1', SHOP_42, revision, 'src/cart.ts', 'a1b2c3d')
    const upperCase = await read(`/clients/1/pull-requests/view/files?${SHOP_42}&compareTo=A1B2C3DE5B61F6AE984412A919E66E3249CCA770`)

    expect(unknown?.status).toBe(400)
    expect(short?.status).toBe(400)
    expect(await short!.json()).toEqual({ error: 'compareTo must be a full commit hash of 40 or 64 hexadecimal characters.' })
    expect(shortDiff?.status).toBe(400)
    expect(upperCase?.status).toBe(200)
  })

  // A simulated push gives acme/shop #39 a new head commit. A diff request of the earlier revision receives 409 with the
  // new revision, the state stamp changes, and the changes since the last review list the pushed file.
  it('answers 409 for a diff of the earlier revision after a simulated push', async () => {
    type State = { stamp: string }
    const before = await files('1', SHOP_39)
    const sinceBefore = await files('1', SHOP_39, before.lastReviewedHeadSha!)
    const stateBefore = await (await read(`/clients/1/pull-requests/view/state?${SHOP_39}`))!.json() as State

    const pushed = await read(`/__mock/pull-requests/view/push?${SHOP_39}`, 'POST')
    const outdated = await fileDiff('1', SHOP_39, before.revision.key, 'src/cart.ts')
    const after = await files('1', SHOP_39)
    const sinceAfter = await files('1', SHOP_39, before.lastReviewedHeadSha!)
    const stateAfter = await (await read(`/clients/1/pull-requests/view/state?${SHOP_39}`))!.json() as State

    expect(pushed?.status).toBe(200)
    expect(outdated?.status).toBe(409)
    expect(await outdated!.json()).toMatchObject({ code: 'revision_changed', revision: { key: after.revision.key } })
    expect(after.revision.key).not.toBe(before.revision.key)
    expect(after.source).toBe('live')
    expect(sinceBefore.files).toEqual([])
    expect(sinceAfter.files.map((file) => file.filePath)).toEqual(['src/cart.ts'])
    expect(stateAfter.stamp).not.toBe(stateBefore.stamp)
  })

  // The revisions of acme/shop #42 are its original head and one commit per push. The file list compares with each of
  // them: since the original head only the pushed file changed, and since the current head nothing.
  it('lists the revisions of a pull request newest first and compares the files with each of them', async () => {
    type Revisions = { revisions: { headSha: string; iteration: number | null; title: string | null; author: string | null }[] }
    const original = (await files('1', SHOP_42)).revision.headSha!
    await read(`/__mock/pull-requests/view/push?${SHOP_42}`, 'POST')
    const revisions = await (await read(`/clients/1/pull-requests/view/revisions?${SHOP_42}`))!.json() as Revisions
    const head = revisions.revisions[0]!.headSha
    const sinceOriginal = await files('1', SHOP_42, original)
    const sinceHead = await files('1', SHOP_42, head)
    const large = await (await read(`/clients/1/pull-requests/view/revisions?${BACKEND_42}`))!.json() as Revisions

    expect(revisions.revisions.map((revision) => revision.headSha)).toEqual([head, original])
    expect(revisions.revisions[1]).toMatchObject({ iteration: null, author: expect.any(String) })
    expect(revisions.revisions[0]!.title).toBe('Update src/cart.ts')
    expect(sinceOriginal.files.map((file) => file.filePath)).toEqual(['src/cart.ts'])
    expect(sinceHead.files).toEqual([])
    expect(large.revisions.map((revision) => revision.iteration)).toEqual([2])
  })

  // After the push above, a mark at the original head stays valid for a file that the push did not change and becomes
  // outdated for the pushed file. The newest mark that is not at the current head gives the last review of the user.
  // GitHub lists the commits oldest first and the other providers newest first; GitHub and Forgejo list the parents,
  // Azure DevOps and GitLab do not. The last commit before a push is the head commit of the pull request.
  it('lists the commits of a pull request of each provider in the order of the provider', async () => {
    const github = await commits('1', STOREFRONT_7)
    const gitLab = await commits('1', PLATFORM_SHOP_12)
    const forgejo = await commits('1', SHOP_37)
    const backend = await commits('1', BACKEND_42)

    expect(github.commits.map((commit) => commit.subject)).toEqual([
      'Add discount codes', 'Apply the discount to the cart total', 'Rename prices.ts to pricing.ts and remove the legacy coupons',
      "Merge branch 'main' into feature/delivery-date",
    ])
    expect(github.commits[3]!.sha).toBe('7a1c4e9b2d3f40516273849a0b1c2d3e4f506172')
    expect(github.commits[3]!.parents).toHaveLength(2)
    expect(gitLab.commits.map((commit) => commit.subject)[0]).toBe("Merge branch 'main' into feature/delivery-date")
    expect(gitLab.commits.every((commit) => commit.parents.length === 0)).toBe(true)
    expect(forgejo.commits[0]!.parents).toHaveLength(2)
    expect(forgejo.commits.every((commit) => FULL_HASH.test(commit.sha))).toBe(true)
    expect(backend.commits).toHaveLength(250)
    expect(backend).toMatchObject({ truncated: true, limit: 250 })
    expect(backend.commits[0]!.messageTruncated).toBe(true)
    expect(backend.commits.every((commit) => commit.parents.length === 0)).toBe(true)
  })

  it('answers the commits of gitlab.com with a throttled read and no commits', async () => {
    const throttled = await commits('1', WEB_5)

    expect(throttled).toMatchObject({ source: 'unavailable', liveFailure: 'throttled', revision: null, commits: [], truncated: false })
  })

  // The file list and the diff take a commit of the commit list and answer its changes against its first parent.
  it('answers the files and the diffs of a commit, and refuses a commit outside the commit list', async () => {
    const list = await commits('1', STOREFRONT_7)
    const added = list.commits[0]!
    const commitFiles = await (await read(`/clients/1/pull-requests/view/files?${STOREFRONT_7}&commit=${added.sha.toUpperCase()}`))!.json() as Files
      & { commit: string; commitParent: string }
    const diff = await read(`/clients/1/pull-requests/view/file-diff?${STOREFRONT_7}&revision=${encodeURIComponent(commitFiles.revision.key)}`
      + `&path=src%2Fdiscounts.ts&commit=${added.sha}`)
    const unchanged = await read(`/clients/1/pull-requests/view/file-diff?${STOREFRONT_7}&revision=${encodeURIComponent(commitFiles.revision.key)}`
      + `&path=src%2Fcart.ts&commit=${added.sha}`)
    const outside = await read(`/clients/1/pull-requests/view/files?${STOREFRONT_7}&commit=${'d'.repeat(40)}`)
    const malformed = await read(`/clients/1/pull-requests/view/files?${STOREFRONT_7}&commit=abc1234`)
    const combined = await read(`/clients/1/pull-requests/view/files?${STOREFRONT_7}&commit=${added.sha}&compareTo=${added.sha}`)

    expect(commitFiles.commit).toBe(added.sha)
    expect(commitFiles.commitParent).toBe(added.parents[0])
    expect(commitFiles.files.map((file) => file.filePath)).toEqual(['src/discounts.ts', 'assets/discount-badge.png'])
    expect(await diff!.json()).toMatchObject({ filePath: 'src/discounts.ts', availability: 'Available', commit: added.sha })
    expect(unchanged?.status).toBe(404)
    expect(outside?.status).toBe(400)
    expect(malformed?.status).toBe(400)
    expect(combined?.status).toBe(400)
  })

  // A push adds a commit with the change of the push alone, and the diffs of the earlier commits stay as they were.
  it('keeps the diff of an earlier commit after a push and gives the commit of the push its own change', async () => {
    const cartDiffOf = async (sha: string) => {
      const commitFiles = await (await read(`/clients/1/pull-requests/view/files?${STOREFRONT_7}&commit=${sha}`))!.json() as Files
      const diff = await read(`/clients/1/pull-requests/view/file-diff?${STOREFRONT_7}&revision=${encodeURIComponent(commitFiles.revision.key)}`
        + `&path=src%2Fcart.ts&commit=${sha}`)
      return (await diff!.json() as { unifiedDiff: string }).unifiedDiff
    }
    const before = await commits('1', STOREFRONT_7)
    const discount = before.commits.find((commit) => commit.subject === 'Apply the discount to the cart total')!
    const discountBefore = await cartDiffOf(discount.sha)

    await read(`/__mock/pull-requests/view/push?${STOREFRONT_7}`, 'POST')
    const after = await commits('1', STOREFRONT_7)
    const push = after.commits[after.commits.length - 1]!
    const pushDiff = await cartDiffOf(push.sha)

    expect(push.subject).toBe('Update src/cart.ts')
    expect(await cartDiffOf(discount.sha)).toBe(discountBefore)
    expect(discountBefore).not.toContain('rounded to cents')
    expect(pushDiff).toContain('+  // The discount is rounded to cents.')
    expect(pushDiff).not.toContain('+  return subtotal - discount')
  })

  it('keeps the reviewed marks of the user and tells which files changed since the user marked them', async () => {
    type Marks = { lastMarkedHeadSha: string | null; marks: { filePath: string; headSha: string; status: string }[] }
    const put = (body: unknown) => getResponse(handlers, new Request(`${BASE}/clients/1/pull-requests/view/review-marks?${SHOP_42}`, {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
    }))
    const marks = async () => await (await read(`/clients/1/pull-requests/view/review-marks?${SHOP_42}`))!.json() as Marks
    type Revisions = { revisions: { headSha: string }[] }
    const [head, original] = ((await (await read(`/clients/1/pull-requests/view/revisions?${SHOP_42}`))!.json()) as Revisions).revisions.map((revision) => revision.headSha)

    const malformed = await put({ headSha: 'abc', files: [{ path: 'src/cart.ts', reviewed: true }] })
    const earlier = await put({ headSha: original, files: [{ path: 'src/cart.ts', reviewed: true }, { path: 'src/discounts.ts', reviewed: true }] })
    await put({ headSha: head, files: [{ path: 'src/pricing.ts', reviewed: true }] })
    const stored = await marks()
    await put({ headSha: head, files: [{ path: 'src/pricing.ts', reviewed: false }] })

    expect(malformed?.status).toBe(400)
    expect(earlier?.status).toBe(204)
    expect(stored.marks.map((mark) => [mark.filePath, mark.status])).toEqual([
      ['src/cart.ts', 'outdated'], ['src/discounts.ts', 'valid'], ['src/pricing.ts', 'valid'],
    ])
    expect(stored.lastMarkedHeadSha).toBe(original)
    expect((await marks()).marks.map((mark) => mark.filePath)).toEqual(['src/cart.ts', 'src/discounts.ts'])
  })
})
