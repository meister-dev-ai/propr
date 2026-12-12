// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { getResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { pullRequestViewHandlers } from '@/mocks/pullRequestViewMocks'

const BASE = 'http://mock.test/api'
const handlers = pullRequestViewHandlers(BASE)

const ADO_1187 = 'provider=azureDevOps&host=https%3A%2F%2Fdev.azure.com&repository=repo-propr&number=1187'
const GITHUB_7 = 'provider=github&host=https%3A%2F%2Fgithub.com&repository=acme%2Fstorefront&number=7'
const GITLAB_12 = 'provider=gitLab&host=https%3A%2F%2Fgitlab.example.com&repository=301&number=12'
const SHOP_42 = 'provider=forgejo&host=https%3A%2F%2Fgit.example.com&repository=7&number=42'

interface Thread {
  threadId: string
  kind: string
  status: string | null
  comments: { commentId: string; authorIdentity: string; body: string; editedAt: string | null }[]
}

async function call(path: string, method = 'GET', body?: unknown): Promise<Response> {
  const init: RequestInit = { method }
  if (body !== undefined) {
    init.body = JSON.stringify(body)
    init.headers = { 'Content-Type': 'application/json' }
  }
  return (await getResponse(handlers, new Request(`${BASE}${path}`, init)))!
}

async function threadsOf(identity: string): Promise<Thread[]> {
  return ((await (await call(`/clients/1/pull-requests/view/threads?${identity}`)).json()) as { threads: Thread[] }).threads
}

async function stampOf(identity: string): Promise<string> {
  return ((await (await call(`/clients/1/pull-requests/view/state?${identity}`)).json()) as { stamp: string }).stamp
}

async function accessOf(identity: string) {
  return (await call(`/clients/1/pull-requests/view/comment-access?${identity}`)).json()
}

describe('pull request comment mocks', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('answers the access of alice per host and of victor everywhere', async () => {
    expect(await accessOf(ADO_1187)).toMatchObject({
      canComment: true,
      token: { displayName: 'Azure DevOps work', accountLogin: 'alice' },
      statuses: ['active', 'pending', 'fixed', 'wontFix', 'closed', 'byDesign'],
    })
    expect(await accessOf(SHOP_42)).toMatchObject({
      canComment: true,
      statuses: [],
      statusNote: expect.stringContaining('Forgejo has no API'),
      editableThreadKinds: ['general', 'file'],
      deletableThreadKinds: ['general', 'file'],
    })
    expect(await accessOf(GITLAB_12)).toMatchObject({
      canComment: false,
      code: 'no_covering_token',
      message: 'To comment, add a source control account for acme/platform on gitlab.example.com in your settings.',
    })

    await call('/__mock/pull-requests/view/comment-user?name=victor', 'POST')
    expect(await accessOf(GITHUB_7)).toMatchObject({ canComment: false, code: 'comment_role' })
    expect((await call(`/clients/1/pull-requests/view/comments?${GITHUB_7}`, 'POST', { text: 'Hi' })).status).toBe(403)
  })

  it('stores a general comment in the conversation and changes the stamp', async () => {
    const before = await stampOf(ADO_1187)

    const response = await call(`/clients/1/pull-requests/view/comments?${ADO_1187}`, 'POST', { text: 'Ready to merge.' })

    expect(response.status).toBe(201)
    const written = await response.json() as { commentId: string; threadKey: string }
    const thread = (await threadsOf(ADO_1187)).find((candidate) => candidate.threadId === written.threadKey)!
    expect(thread).toMatchObject({ kind: 'general', status: 'Active' })
    expect(thread.comments).toMatchObject([{ commentId: written.commentId, authorIdentity: 'alice', body: 'Ready to merge.' }])
    expect(await stampOf(ADO_1187)).not.toBe(before)
  })

  it('replies inside an Azure DevOps thread and a Forgejo line thread, and as a quote on GitHub and Forgejo general comments', async () => {
    await call(`/clients/1/pull-requests/view/comments/replies?${ADO_1187}`, 'POST', { threadKey: 'file:src/cart.ts:40:9003', text: 'Done.' })
    const ado = (await threadsOf(ADO_1187)).find((thread) => thread.threadId === 'file:src/cart.ts:40:9003')!
    expect(ado.comments.at(-1)).toMatchObject({ authorIdentity: 'alice', body: 'Done.' })

    const github = await (await call(`/clients/1/pull-requests/view/comments/replies?${GITHUB_7}`, 'POST', { threadKey: 'comment-9012', text: 'Thanks.' })).json() as { threadKey: string }
    const quoted = (await threadsOf(GITHUB_7)).find((thread) => thread.threadId === github.threadKey)!
    expect(quoted.kind).toBe('general')
    expect(quoted.comments[0]!.body).toMatch(/^> The checkout page after the change:[\s\S]*\n\nThanks\.$/)

    const onLine = await (await call(`/clients/1/pull-requests/view/comments/replies?${SHOP_42}`, 'POST', { threadKey: 'file:src/discounts.ts:13:9009', text: 'Yes.' })).json() as { threadKey: string }
    expect(onLine.threadKey).toBe('file:src/discounts.ts:13:9009')
    const line = (await threadsOf(SHOP_42)).find((thread) => thread.threadId === onLine.threadKey)!
    expect(line.comments.at(-1)).toMatchObject({ authorIdentity: 'alice', body: 'Yes.' })

    const forgejo = await (await call(`/clients/1/pull-requests/view/comments/replies?${SHOP_42}`, 'POST', { threadKey: 'comment-9007', text: 'Later.' })).json() as { threadKey: string }
    expect(forgejo.threadKey).toMatch(/^comment-/)
    const forgejoQuote = (await threadsOf(SHOP_42)).find((thread) => thread.threadId === forgejo.threadKey)!
    expect(forgejoQuote.kind).toBe('general')
    expect(forgejoQuote.comments[0]!.body).toMatch(/^> [\s\S]*\n\nLater\.$/)
  })

  it('sets the statuses of the provider and refuses them on Forgejo', async () => {
    const ado = await call(`/clients/1/pull-requests/view/comments/status?${ADO_1187}`, 'PUT', { threadKey: 'file:src/cart.ts:40:9003', status: 'wontFix' })
    expect(ado.status).toBe(200)
    expect((await threadsOf(ADO_1187)).find((thread) => thread.threadId === 'file:src/cart.ts:40:9003')!.status).toBe('WontFix')

    const forgejo = await call(`/clients/1/pull-requests/view/comments/status?${SHOP_42}`, 'PUT', { threadKey: 'file:src/cart.ts:40:9003', status: 'fixed' })
    expect(forgejo.status).toBe(409)
    expect(await forgejo.json()).toMatchObject({ code: 'action_unsupported' })
  })

  it('answers the next write with the forced outcome once', async () => {
    await call('/__mock/pull-requests/view/comment-outcome?code=throttled', 'POST')

    const throttled = await call(`/clients/1/pull-requests/view/comments?${GITHUB_7}`, 'POST', { text: 'Hi' })
    expect(throttled.status).toBe(429)
    expect(throttled.headers.get('Retry-After')).toBe('40')
    expect(await throttled.json()).toMatchObject({ code: 'throttled', retryAfterSeconds: 40 })
    expect((await call(`/clients/1/pull-requests/view/comments?${GITHUB_7}`, 'POST', { text: 'Hi' })).status).toBe(201)

    await call('/__mock/pull-requests/view/comment-outcome?code=token_refused', 'POST')
    expect((await call(`/clients/1/pull-requests/view/comments?${GITHUB_7}`, 'POST', { text: 'Hi' })).status).toBe(403)
    expect(await accessOf(GITHUB_7)).toMatchObject({ canComment: false, code: 'token_refused' })
  })

  describe('comments on lines', () => {
    async function revisionKeyOf(identity: string): Promise<string> {
      return ((await (await call(`/clients/1/pull-requests/view/files?${identity}`)).json()) as { revision: { key: string } }).revision.key
    }

    async function postOnLines(identity: string, anchor: Record<string, unknown>, text = 'Name the fields.') {
      return call(`/clients/1/pull-requests/view/comments?${identity}`, 'POST', { text, anchor })
    }

    it('starts a thread on lines with the quote, and keeps the first line of a range on GitHub only', async () => {
      const range = { path: 'src/discounts.ts', side: 'new', line: 3, startLine: 1, quote: 'export interface DiscountCode {\n  code: string\n  percent: number' }
      const github = await postOnLines(GITHUB_7, { ...range, revisionKey: await revisionKeyOf(GITHUB_7) })
      const forgejo = await postOnLines(SHOP_42, { ...range, revisionKey: await revisionKeyOf(SHOP_42) })
      const old = await postOnLines(ADO_1187, { revisionKey: await revisionKeyOf(ADO_1187), path: 'src/cart.ts', side: 'old', line: 39 }, 'Why removed?')

      expect([github.status, forgejo.status, old.status]).toEqual([201, 201, 201])
      const threadOf = async (identity: string, response: Response) => {
        const key = ((await response.json()) as { threadKey: string }).threadKey
        return (await threadsOf(identity)).find((thread) => thread.threadId === key)
      }
      expect(await threadOf(GITHUB_7, github)).toMatchObject({
        kind: 'file', filePath: 'src/discounts.ts', line: 3, oldLine: null, startLine: 1,
        comments: [{ authorIdentity: 'alice', body: 'Name the fields.\n\n> ~~~\n> export interface DiscountCode {\n>   code: string\n>   percent: number\n> ~~~' }],
      })
      expect(await threadOf(SHOP_42, forgejo)).toMatchObject({ line: 3, startLine: null })
      expect(await threadOf(ADO_1187, old)).toMatchObject({ filePath: 'src/cart.ts', line: null, oldLine: 39, comments: [{ body: 'Why removed?' }] })
    })

    it('refuses lines outside one hunk of the diff and files that the revision does not change', async () => {
      const revisionKey = await revisionKeyOf(ADO_1187)
      const line = await postOnLines(ADO_1187, { revisionKey, path: 'src/cart.ts', side: 'new', line: 10 })
      const range = await postOnLines(ADO_1187, { revisionKey, path: 'src/cart.ts', side: 'new', line: 39, startLine: 37 })
      const file = await postOnLines(ADO_1187, { revisionKey, path: 'README.md', side: 'new', line: 1 })
      const context = await postOnLines(ADO_1187, { revisionKey, path: 'src/cart.ts', side: 'new', line: 38, oldLine: 12 })

      expect(line.status).toBe(409)
      expect(await line.json()).toMatchObject({ code: 'line_outside_diff', error: 'Line 10 of src/cart.ts is not part of the diff. Choose a line of the diff.' })
      expect(await range.json()).toMatchObject({ code: 'line_outside_diff', error: 'Lines 37 to 39 of src/cart.ts are not part of one hunk of the diff. Choose lines of the diff.' })
      expect(await file.json()).toMatchObject({ code: 'line_outside_diff', error: 'The file is not part of the changes of this pull request.' })
      expect(await context.json()).toMatchObject({ code: 'line_outside_diff' })
      expect((await postOnLines(ADO_1187, { revisionKey, path: 'src/cart.ts', side: 'up', line: 3 })).status).toBe(400)
    })

    it('answers a forced position refusal on the next comment on lines and leaves general comments alone', async () => {
      const revisionKey = await revisionKeyOf(ADO_1187)
      expect((await call('/__mock/pull-requests/view/comment-outcome?code=anchor_refused', 'POST')).status).toBe(200)

      expect((await call(`/clients/1/pull-requests/view/comments?${ADO_1187}`, 'POST', { text: 'General.' })).status).toBe(201)
      const refused = await postOnLines(ADO_1187, { revisionKey, path: 'src/cart.ts', side: 'new', line: 39 })
      expect(refused.status).toBe(409)
      expect(await refused.json()).toMatchObject({
        code: 'anchor_refused', providerStatus: 422,
        error: 'Azure DevOps refused the comment on this line (HTTP 422). Load the changes again and choose the line.',
      })
      expect((await postOnLines(ADO_1187, { revisionKey, path: 'src/cart.ts', side: 'new', line: 39 })).status).toBe(201)
    })

    it('answers revision_changed with the new revision after a simulated push', async () => {
      const before = await revisionKeyOf(GITHUB_7)
      expect((await call(`/__mock/pull-requests/view/push?${GITHUB_7}`, 'POST')).status).toBe(200)
      const after = await revisionKeyOf(GITHUB_7)

      const outdated = await postOnLines(GITHUB_7, { revisionKey: before, path: 'src/cart.ts', side: 'new', line: 39 })
      expect(outdated.status).toBe(409)
      expect(await outdated.json()).toMatchObject({ code: 'revision_changed', revision: { key: after } })
      expect(after).not.toBe(before)
      expect((await postOnLines(GITHUB_7, { revisionKey: after, path: 'src/cart.ts', side: 'new', line: 39 })).status).toBe(201)
    })
  })

  describe('edits and deletions of own comments', () => {
    const own = (identity: string) => `/clients/1/pull-requests/view/comments/own?${identity}`
    const edit = (identity: string, threadKey: string, commentId: string, text = 'Edited.') => call(own(identity), 'PUT', { threadKey, commentId, text })
    const remove = (identity: string, threadKey: string, commentId: string) =>
      call(`${own(identity)}&threadKey=${encodeURIComponent(threadKey)}&commentId=${commentId}`, 'DELETE')
    const threadOf = async (identity: string, threadKey: string) => (await threadsOf(identity)).find((thread) => thread.threadId === threadKey)

    it('edits a comment of alice and keeps the edit in the conversation', async () => {
      const before = await stampOf(SHOP_42)

      const response = await edit(SHOP_42, 'comment-9001', '9002', 'Yes, product confirmed it.')

      expect(response.status).toBe(200)
      expect(await response.json()).toEqual({ commentId: '9002', threadKey: 'comment-9001', state: null })
      const comment = (await threadOf(SHOP_42, 'comment-9001'))!.comments[1]!
      expect(comment).toMatchObject({ commentId: '9002', body: 'Yes, product confirmed it.' })
      expect(comment.editedAt).not.toBeNull()
      expect(await stampOf(SHOP_42)).not.toBe(before)
    })

    it('deletes a comment of alice and the thread with its last comment', async () => {
      const reply = await remove(SHOP_42, 'file:src/cart.ts:40:9003', '9004')
      expect(await reply.json()).toEqual({ commentId: '9004', threadKey: 'file:src/cart.ts:40:9003', state: null })
      expect((await threadOf(SHOP_42, 'file:src/cart.ts:40:9003'))!.comments.map((comment) => comment.commentId)).toEqual(['9003'])

      const written = await (await call(`/clients/1/pull-requests/view/comments?${GITHUB_7}`, 'POST', { text: 'Ready.' })).json() as { commentId: string; threadKey: string }
      const last = await remove(GITHUB_7, written.threadKey, written.commentId)
      expect(await last.json()).toEqual({ commentId: written.commentId, threadKey: null, state: null })
      expect(await threadOf(GITHUB_7, written.threadKey)).toBeUndefined()
    })

    it('gives a Forgejo thread on a line the key of its next comment after the deletion of its first comment', async () => {
      const revisionKey = ((await (await call(`/clients/1/pull-requests/view/files?${SHOP_42}`)).json()) as { revision: { key: string } }).revision.key
      const first = await (await call(`/clients/1/pull-requests/view/comments?${SHOP_42}`, 'POST', {
        text: 'Name the fields.', anchor: { revisionKey, path: 'src/discounts.ts', side: 'new', line: 3 },
      })).json() as { commentId: string; threadKey: string }
      const second = await (await call(`/clients/1/pull-requests/view/comments/replies?${SHOP_42}`, 'POST', { threadKey: first.threadKey, text: 'Done.' }))
        .json() as { commentId: string }

      const deleted = await (await remove(SHOP_42, first.threadKey, first.commentId)).json() as { threadKey: string }

      expect(deleted.threadKey).toBe(`file:src/discounts.ts:3:${second.commentId}`)
      expect(await threadOf(SHOP_42, first.threadKey)).toBeUndefined()
      expect((await threadOf(SHOP_42, deleted.threadKey))!.comments.map((comment) => comment.body)).toEqual(['Done.'])

      await call(`/clients/1/pull-requests/view/comments/replies?${SHOP_42}`, 'POST', { threadKey: deleted.threadKey, text: 'Thanks.' })
      expect((await threadOf(SHOP_42, deleted.threadKey))!.comments.map((comment) => comment.body)).toEqual(['Done.', 'Thanks.'])
    })

    it('refuses comments of other authors, other kinds and missing comments as ProPR does', async () => {
      const bob = await edit(SHOP_42, 'comment-9001', '9001')
      expect(bob.status).toBe(403)
      expect(await bob.json()).toMatchObject({
        code: 'not_own_comment', error: 'You can edit and delete only comments of the account alice of your token Forgejo work.',
      })
      expect(await (await remove(SHOP_42, 'file:src/cart.ts:40:9003', '9003')).json()).toMatchObject({ code: 'not_own_comment' })

      const summary = await edit(SHOP_42, 'review-9008', '9008')
      expect(summary.status).toBe(409)
      expect(await summary.json()).toMatchObject({ code: 'action_unsupported', error: 'ProPR cannot edit this kind of comment on Forgejo.' })
      expect(await (await remove(GITHUB_7, 'review-9005', '9005')).json())
        .toMatchObject({ code: 'action_unsupported', error: 'ProPR cannot delete this kind of comment on GitHub.' })
      expect(await (await edit(ADO_1187, '9006', '9006')).json()).toMatchObject({ code: 'action_unsupported' })

      expect(await (await edit(SHOP_42, 'comment-1', '1')).json()).toMatchObject({ code: 'thread_not_found' })
      const missing = await remove(SHOP_42, 'comment-9001', '1')
      expect(missing.status).toBe(404)
      expect(await missing.json()).toMatchObject({ code: 'comment_not_found' })
      expect((await edit(SHOP_42, 'comment-9001', '9002', ' ')).status).toBe(400)

      await call('/__mock/pull-requests/view/comment-user?name=victor', 'POST')
      expect(await (await edit(SHOP_42, 'comment-9001', '9002')).json()).toMatchObject({ code: 'comment_role' })
    })

    it('answers a forced refusal of an own comment on the next edit or deletion and leaves other writes alone', async () => {
      await call('/__mock/pull-requests/view/comment-outcome?code=not_own_comment', 'POST')
      expect((await call(`/clients/1/pull-requests/view/comments?${SHOP_42}`, 'POST', { text: 'General.' })).status).toBe(201)
      const refused = await edit(SHOP_42, 'comment-9001', '9002')
      expect(refused.status).toBe(403)
      expect(await refused.json()).toMatchObject({ code: 'not_own_comment' })
      expect((await edit(SHOP_42, 'comment-9001', '9002')).status).toBe(200)

      await call('/__mock/pull-requests/view/comment-outcome?code=comment_not_found', 'POST')
      const gone = await remove(SHOP_42, 'comment-9001', '9002')
      expect(gone.status).toBe(404)
      expect(await gone.json()).toMatchObject({ code: 'comment_not_found', error: 'The comment no longer exists.' })
    })
  })
})
