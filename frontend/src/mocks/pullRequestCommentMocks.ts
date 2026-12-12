// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock data of the comments of users in the PR view. The mock login always signs in as the administrator, so the
// comment mocks act for one of two personas, which POST {base}/__mock/pull-requests/view/comment-user?name=… switches:
// alice (the default) holds the role Client user and a personal token for every mock host except the GitLab mock host
// gitlab.example.com, and victor holds the role Client viewer. The account of alice's tokens is alice, so the comments whose author is alice
// are hers, and she can edit and delete them. POST {base}/__mock/pull-requests/view/comment-outcome?code=… sets the
// answer of the next write: write_unconfirmed, throttled (40 seconds), token_refused, same_account_as_connection, for the
// next comment on lines anchor_refused, and for the next edit or deletion comment_not_found or not_own_comment.
//
// A comment on lines carries an anchor. The mock answers 409 revision_changed when the revision key of the anchor is not
// the current revision, which a simulated push of the PR view mocks changes, and 409 line_outside_diff when the lines
// are not part of one hunk of the diff of the file on their side.
//
// Without the capability pull-request-actions of the license mocks, the comment access answers unlicensed and every write
// answers 409 with the payload of an unavailable capability.
//
// The comments, replies, statuses, edits and deletions that the persona writes stay in the local storage of the browser
// per pull request and client, as the reviewed marks do. The conversation of the mock merges them, so the stamp of the
// state changes after every write. A reply that the provider posts as a quote creates a thread of its own: on GitHub for
// a general comment and a review summary, and on Forgejo for every thread without a line. On Forgejo, the key of a
// thread on a line holds its first comment, so a deletion of that comment gives the thread the key of the next one.

import { http, HttpResponse, delay } from 'msw'
import { lineCommentBody } from '@/features/pull-requests/pullRequestCommentRules'
import { mockUnlicensedAccess, mockUnlicensedWrite } from '@/mocks/pullRequestLicenseMocks'

type Provider = 'azureDevOps' | 'github' | 'gitLab' | 'forgejo'
type Persona = 'alice' | 'victor'
type Outcome =
  | 'write_unconfirmed'
  | 'throttled'
  | 'token_refused'
  | 'same_account_as_connection'
  | 'anchor_refused'
  | 'comment_not_found'
  | 'not_own_comment'
const OUTCOMES: Outcome[] = [
  'write_unconfirmed', 'throttled', 'token_refused', 'same_account_as_connection', 'anchor_refused', 'comment_not_found', 'not_own_comment',
]
// The outcomes that apply only to one kind of write; the other writes leave them for the next write of that kind.
const LINE_OUTCOMES = new Set<Outcome>(['anchor_refused'])
const OWN_OUTCOMES = new Set<Outcome>(['comment_not_found', 'not_own_comment'])

/** The kind of a write, which decides the forced outcomes that apply to it. */
type WriteKind = 'comment' | 'lines' | 'own'

/** A comment of the conversation as the mock answers it. */
export interface MockComment {
  commentId: string
  authorIdentity: string
  authorDisplayName: string
  isAiAuthored: boolean
  isSystem: boolean
  publishedAt: string
  editedAt: string | null
  body: string
  originatingJobId: string | null
}

/** A thread of the conversation as the mock answers it. */
export interface MockThread {
  threadId: string
  kind: string
  filePath: string | null
  line: number | null
  oldLine?: number | null
  startLine?: number | null
  status: string | null
  updatedAt: string
  reviewState: string | null
  comments: MockComment[]
}

/** The pull request of a write request, as the PR view mocks find it. */
export interface CommentTarget {
  /** The key under which the writes of the pull request in the client are stored. */
  key: string
  provider: Provider
  hostBaseUrl: string
  clientName: string
  /** The owner or group of the repository, which a missing token names. */
  owner: string
  /** Whether the client covers the repository, so ProPR reads the pull request live. */
  live: boolean
  /** The conversation of the pull request in the client, with the writes merged. */
  threads: () => MockThread[]
  /** The current revision of the pull request, whose key a comment on lines names. */
  revision: () => { key: string; headSha: string | null; baseSha: string | null; iteration: number | null }
  /** The diff of a changed file at the current revision, or null when the revision does not change the file. */
  diffOf: (path: string) => string | null
}

/** The lines of a comment on a changed file, as the request names them. */
interface MockAnchor {
  revisionKey: string
  path: string
  side: 'new' | 'old'
  line: number
  startLine: number | null
  oldLine: number | null
  quote: string | null
}

interface Written {
  /** The threads that the writes created. */
  threads: MockThread[]
  /** The comments that replies added to a thread, by the key of the thread. */
  replies: Record<string, MockComment[]>
  /** The statuses that status changes set, by the key of the thread. */
  statuses: Record<string, string>
  /** The texts and edit times that edits set, by comment id. The comment ids of a mock conversation do not repeat. */
  edits: Record<string, { text: string; editedAt: string }>
  /** The ids of the deleted comments. */
  deleted: string[]
  /**
   * The current keys of Forgejo threads on a line whose first comment was deleted, by the key under which the thread was
   * listed first. Replies and statuses stay stored under the first key.
   */
  keys: Record<string, string>
  /** The number of writes, which the stamp of the state includes. */
  sequence: number
}

const WRITTEN_PREFIX = 'propr.mock.comments.'
const PERSONA_KEY = 'propr.mock.commentUser'
const OUTCOME_KEY = 'propr.mock.commentOutcome'
const REFUSED_KEY = 'propr.mock.commentRefusedHosts'
const memory = new Map<string, string>()
const THROTTLE_SECONDS = 40
const TEXT_LIMIT = 8_000

// The tokens of alice by host. The GitLab mock host gitlab.example.com has none, so the access names the missing token
// there; the votes on GitLab use the token for gitlab.com.
const TOKENS: Record<string, { credentialId: string; displayName: string }> = {
  'https://dev.azure.com': { credentialId: '6f0c2d1e-0000-4000-8000-00000000a001', displayName: 'Azure DevOps work' },
  'https://github.com': { credentialId: '6f0c2d1e-0000-4000-8000-00000000a002', displayName: 'GitHub personal' },
  'https://git.example.com': { credentialId: '6f0c2d1e-0000-4000-8000-00000000a003', displayName: 'Forgejo work' },
  'https://gitlab.com': { credentialId: '6f0c2d1e-0000-4000-8000-00000000a004', displayName: 'GitLab work' },
}

// The canonical status names of the API and the names of the provider that the conversation shows.
const STATUS_NAMES: Record<string, string> = {
  active: 'Active',
  pending: 'Pending',
  fixed: 'Fixed',
  wontfix: 'WontFix',
  closed: 'Closed',
  bydesign: 'ByDesign',
}

const PROVIDER_NAMES: Record<Provider, string> = { azureDevOps: 'Azure DevOps', github: 'GitHub', gitLab: 'GitLab', forgejo: 'Forgejo' }
const FORGEJO_STATUS_NOTE = 'Forgejo has no API to resolve a conversation. Resolve it in Forgejo.'

// The state stays in the local storage of the browser, and in memory where there is none.
function read(key: string): string | null {
  try {
    if (globalThis.localStorage) return globalThis.localStorage.getItem(key)
  } catch {
    // The memory holds the state when the local storage refuses access.
  }
  return memory.get(key) ?? null
}

function write(key: string, value: string | null): void {
  try {
    if (globalThis.localStorage) {
      if (value === null) globalThis.localStorage.removeItem(key)
      else globalThis.localStorage.setItem(key, value)
      return
    }
  } catch {
    // The memory holds the state when the local storage refuses access.
  }
  if (value === null) memory.delete(key)
  else memory.set(key, value)
}

const hostKey = (host: string) => host.trim().replace(/\/+$/, '').toLowerCase()

function persona(): Persona {
  return read(PERSONA_KEY) === 'victor' ? 'victor' : 'alice'
}

function refusedHosts(): string[] {
  return JSON.parse(read(REFUSED_KEY) ?? '[]') as string[]
}

/** Reads a value of the mock state, which the vote mocks share with the comment mocks. */
export const readMockState = read

/** Writes or, with null, removes a value of the mock state. */
export const writeMockState = write

/** The persona that the comment and vote mocks act for. */
export const mockPersona = persona

/** The personal token of alice for a host, with the account of the token, or null where she has none. */
export function mockPersonalToken(host: string) {
  const token = TOKENS[hostKey(host)]
  return token ? { ...token, accountLogin: 'alice' } : null
}

/** Whether the provider refused the token of alice for a host at its last check. */
export function mockTokenRefused(host: string): boolean {
  return refusedHosts().includes(hostKey(host))
}

// Stored writes of an earlier version of the mock hold no edits, deletions and keys, so the defaults fill them.
function writtenOf(key: string): Written {
  const stored = read(WRITTEN_PREFIX + key)
  const empty: Written = { threads: [], replies: {}, statuses: {}, edits: {}, deleted: [], keys: {}, sequence: 0 }
  return stored ? { ...empty, ...JSON.parse(stored) as Partial<Written> } : empty
}

// The key under which a thread was listed first, under which its replies and its status are stored.
function firstKeyOf(written: Written, threadKey: string): string {
  return Object.entries(written.keys).find(([, current]) => current === threadKey)?.[0] ?? threadKey
}

function saveWritten(key: string, written: Written): void {
  write(WRITTEN_PREFIX + key, JSON.stringify(written))
}

// Writes get identifiers above those of the mock conversation, which end below 9100.
function nextId(written: Written): string {
  return String(9101 + written.sequence)
}

function quote(answered: string | undefined, text: string): string {
  const quoted = (answered ?? '').split('\n').map((line) => `> ${line}`).join('\n')
  return answered ? `${quoted}\n\n${text}` : text
}

/**
 * Merges the writes of the persona into the conversation of a pull request in a client: replies, statuses and edits,
 * without the deleted comments. A thread without a remaining comment leaves the conversation.
 */
export function withWrittenComments(key: string, threads: MockThread[]): MockThread[] {
  const written = writtenOf(key)
  const deleted = new Set(written.deleted)
  return [...threads, ...written.threads].flatMap((thread) => {
    const replies = written.replies[thread.threadId] ?? []
    const status = written.statuses[thread.threadId]
    const comments = [...thread.comments, ...replies]
      .filter((comment) => !deleted.has(comment.commentId))
      .map((comment) => {
        const edit = written.edits[comment.commentId]
        return edit ? { ...comment, body: edit.text, editedAt: edit.editedAt } : comment
      })
    if (comments.length === 0) return []
    return [{
      ...thread,
      threadId: written.keys[thread.threadId] ?? thread.threadId,
      status: status ?? thread.status,
      comments,
      updatedAt: replies.at(-1)?.publishedAt ?? thread.updatedAt,
    }]
  })
}

/** The part of the state stamp that changes with every write, including a status change. */
export function writtenStamp(key: string): string {
  return String(writtenOf(key).sequence)
}

function tokenOf(target: CommentTarget) {
  const token = TOKENS[hostKey(target.hostBaseUrl)]
  return token ? { ...token, accountLogin: 'alice' } : null
}

function statusesOf(provider: Provider): string[] {
  if (provider === 'azureDevOps') return ['active', 'pending', 'fixed', 'wontFix', 'closed', 'byDesign']
  return provider === 'forgejo' ? [] : ['active', 'fixed']
}

// GitHub edits the text of a submitted review, and no provider deletes one.
function editableKindsOf(provider: Provider): string[] {
  return provider === 'github' ? ['general', 'file', 'reviewSummary'] : ['general', 'file']
}

const DELETABLE_KINDS = ['general', 'file']

/**
 * The comment access of the persona, as `GET …/comment-access` answers it. Without the capability, the code and message
 * of the license replace every other refusal and the token stays, as ProPR answers it, so the conversation still marks
 * the comments of the user.
 */
export function commentAccessOf(target: CommentTarget) {
  const access = licensedCommentAccessOf(target)
  const unlicensed = mockUnlicensedAccess()
  return unlicensed ? { ...access, canComment: false, ...unlicensed } : access
}

function licensedCommentAccessOf(target: CommentTarget) {
  const base = {
    provider: target.provider,
    statuses: statusesOf(target.provider),
    statusNote: target.provider === 'forgejo' ? FORGEJO_STATUS_NOTE : null,
    editableThreadKinds: editableKindsOf(target.provider),
    deletableThreadKinds: DELETABLE_KINDS,
  }
  if (!target.live) {
    return {
      ...base,
      canComment: false,
      code: 'not_live',
      message: `${target.clientName} does not cover the repository of this pull request, so commenting is not possible.`,
      token: null,
    }
  }
  if (persona() === 'victor') {
    return {
      ...base,
      canComment: false,
      code: 'comment_role',
      message: `Your role in ${target.clientName} allows reading this pull request. Commenting needs the role Client user.`,
      token: null,
    }
  }
  const token = tokenOf(target)
  if (!token) {
    return {
      ...base,
      canComment: false,
      code: 'no_covering_token',
      message: `To comment, add a source control account for ${target.owner} on ${new URL(target.hostBaseUrl).host} in your settings.`,
      token: null,
    }
  }
  if (refusedHosts().includes(hostKey(target.hostBaseUrl))) {
    return {
      ...base,
      canComment: false,
      code: 'token_refused',
      message: `${PROVIDER_NAMES[target.provider]} refused your token ${token.displayName} at its last check. Check or replace it in your settings.`,
      token,
    }
  }
  return { ...base, canComment: true, code: null, message: null, token }
}

const refusal = (status: number, code: string, error: string, extra: Record<string, unknown> = {}, headers: Record<string, string> = {}) =>
  HttpResponse.json({ error, code, retryAfterSeconds: null, providerStatus: null, ...extra }, { status, headers })

const COMMENT_GONE = 'The comment no longer exists.'
const notOwn = (tokenName: string) => `You can edit and delete only comments of the account alice of your token ${tokenName}.`

// The checks of a write before the provider: the role, the token and a forced outcome. Returns the answer of a refused
// write, or null when the write goes ahead. The forced position refusal applies to the next comment on lines, and the
// forced refusals of an own comment to the next edit or deletion.
function refuseWrite(target: CommentTarget, kind: WriteKind = 'comment') {
  const access = commentAccessOf(target)
  if (!access.canComment) return refusal(403, access.code!, access.message!)
  const provider = PROVIDER_NAMES[target.provider]
  const outcome = read(OUTCOME_KEY) as Outcome | null
  if (outcome && LINE_OUTCOMES.has(outcome) && kind !== 'lines') return null
  if (outcome && OWN_OUTCOMES.has(outcome) && kind !== 'own') return null
  write(OUTCOME_KEY, null)
  switch (outcome) {
    case 'anchor_refused':
      return refusal(409, outcome, `${provider} refused the comment on this line (HTTP 422). Load the changes again and choose the line.`, { providerStatus: 422 })
    case 'write_unconfirmed':
      return refusal(502, outcome, `${provider} did not confirm the comment. Check whether it appears before you post it again.`)
    case 'throttled':
      return refusal(
        429,
        outcome,
        `${provider} limits the requests of your account. Try again in ${THROTTLE_SECONDS} seconds.`,
        { retryAfterSeconds: THROTTLE_SECONDS },
        { 'Retry-After': String(THROTTLE_SECONDS) },
      )
    case 'token_refused':
      write(REFUSED_KEY, JSON.stringify([...refusedHosts(), hostKey(target.hostBaseUrl)]))
      return refusal(403, outcome, `${provider} refused your token ${access.token!.displayName}. Check or replace it in your settings.`)
    case 'same_account_as_connection':
      return refusal(
        403,
        outcome,
        `ProPR itself posts with the account alice in ${target.clientName}, and your token ${access.token!.displayName} uses the same account. Nobody could tell your comments and votes from those of ProPR. To comment, add a token of another ${provider} account.`,
      )
    case 'comment_not_found':
      return refusal(404, outcome, COMMENT_GONE)
    case 'not_own_comment':
      return refusal(403, outcome, notOwn(access.token!.displayName))
    default:
      return null
  }
}


/**
 * The checks of an edit or a deletion, in the order of ProPR: the role, the token and a forced outcome, the thread, the
 * comment in the thread, the kind of the thread and the comment, and the author. Returns the thread and the comment, or
 * the answer of a refused write.
 */
function locateOwnComment(target: CommentTarget, action: 'edit' | 'delete', threadKey: string, commentId: string) {
  const refused = refuseWrite(target, 'own')
  if (refused) return { refused }
  const thread = target.threads().find((candidate) => candidate.threadId === threadKey)
  if (!thread) return { refused: refusal(404, 'thread_not_found', 'The thread no longer exists.') }
  const comment = thread.comments.find((candidate) => candidate.commentId === commentId)
  if (!comment) return { refused: refusal(404, 'comment_not_found', COMMENT_GONE) }
  if (thread.kind === 'activity' || comment.isSystem) {
    return { refused: refusal(409, 'action_unsupported', `Entries that the provider wrote itself cannot be ${action === 'edit' ? 'edited' : 'deleted'}.`) }
  }
  const kinds = action === 'edit' ? editableKindsOf(target.provider) : DELETABLE_KINDS
  if (!kinds.includes(thread.kind)) {
    return { refused: refusal(409, 'action_unsupported', `ProPR cannot ${action} this kind of comment on ${PROVIDER_NAMES[target.provider]}.`) }
  }
  if (comment.isAiAuthored || comment.authorIdentity.trim().toLowerCase() !== 'alice') {
    return { refused: refusal(403, 'not_own_comment', notOwn(tokenOf(target)!.displayName)) }
  }
  return { thread, comment }
}

// The key of a thread after the deletion of a comment: none when no comment remains, the key of the next comment for a
// Forgejo thread on a line that lost its first comment, and the same key otherwise.
function keyAfterDeletion(provider: Provider, thread: MockThread, commentId: string): string | null {
  const remaining = thread.comments.filter((comment) => comment.commentId !== commentId)
  if (remaining.length === 0) return null
  const onLine = provider === 'forgejo' && thread.kind === 'file' && (!!thread.line || !!thread.oldLine)
  if (!onLine || thread.comments[0]?.commentId !== commentId) return thread.threadId
  return thread.threadId.replace(/:[^:]+$/, `:${remaining[0]!.commentId}`)
}

function readText(body: { text?: unknown }): string | null {
  return typeof body.text === 'string' && body.text.trim().length > 0 && body.text.length <= TEXT_LIMIT ? body.text : null
}

const textRequired = () => HttpResponse.json({ error: 'text is required and holds at most 8,000 characters.' }, { status: 400 })

const positiveLine = (value: unknown) => (typeof value === 'number' && Number.isInteger(value) && value > 0 ? value : null)

/** The anchor of a request, or the message of the 400 answer for an incomplete anchor. */
function readAnchor(anchor: Record<string, unknown>): MockAnchor | string {
  const line = positiveLine(anchor.line)
  const side = anchor.side === 'new' || anchor.side === 'old' ? anchor.side : null
  if (typeof anchor.revisionKey !== 'string' || !anchor.revisionKey || typeof anchor.path !== 'string' || !anchor.path || !side || !line) {
    return 'anchor needs revisionKey, path, side new or old, and a line from 1.'
  }
  const startLine = anchor.startLine == null ? null : positiveLine(anchor.startLine)
  if (startLine !== null && startLine > line) return 'anchor.startLine lies after anchor.line.'
  const quote = typeof anchor.quote === 'string' && anchor.quote ? anchor.quote : null
  if (quote && quote.length > 1500) return 'anchor.quote holds at most 1,500 characters.'
  return { revisionKey: anchor.revisionKey, path: anchor.path, side, line, startLine, oldLine: anchor.oldLine == null ? null : positiveLine(anchor.oldLine), quote }
}

/** Whether one hunk of the diff holds the lines from first to last on one side, as the hunk headers give them. */
function covers(diff: string, oldSide: boolean, first: number, last: number): boolean {
  return [...diff.matchAll(/^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@/gm)].some((hunk) => {
    const start = Number(oldSide ? hunk[1] : hunk[3])
    const count = Number((oldSide ? hunk[2] : hunk[4]) ?? 1)
    return start > 0 && count > 0 && first >= start && last <= start + count - 1
  })
}

// The thread that a comment on lines starts. GitHub and Azure DevOps keep the first line of a range, GitLab and Forgejo
// place a range on its last line.
function lineThread(provider: Provider, id: string, anchor: MockAnchor, comment: MockComment): MockThread {
  const old = anchor.side === 'old'
  return {
    threadId: provider === 'azureDevOps' ? id : `file:${anchor.path}:${old ? 'old:' : ''}${anchor.line}:${id}`,
    kind: 'file',
    filePath: anchor.path,
    line: old ? null : anchor.line,
    oldLine: old ? anchor.line : null,
    startLine: provider === 'azureDevOps' || provider === 'github' ? anchor.startLine : null,
    status: 'Active',
    updatedAt: comment.publishedAt,
    reviewState: null,
    comments: [comment],
  }
}

/** The answer to a comment on lines: the checks of the anchor against the revision and the diff, then the new thread. */
function postOnLines(target: CommentTarget, text: string, anchor: MockAnchor) {
  if (lineCommentBody(text, anchor.quote).length > TEXT_LIMIT) {
    return HttpResponse.json({ error: 'The text and the quote together hold at most 8,000 characters.' }, { status: 400 })
  }
  const refused = refuseWrite(target, 'lines')
  if (refused) return refused
  const revision = target.revision()
  if (anchor.revisionKey !== revision.key) {
    return refusal(409, 'revision_changed', 'The pull request has a new revision. Load its changes again and choose the line.', { revision })
  }
  const diff = target.diffOf(anchor.path)
  if (!diff) return refusal(409, 'line_outside_diff', 'The file is not part of the changes of this pull request.')
  const first = anchor.startLine ?? anchor.line
  if (!covers(diff, anchor.side === 'old', first, anchor.line) || (anchor.oldLine !== null && !covers(diff, true, anchor.oldLine, anchor.oldLine))) {
    const message = first < anchor.line
      ? `Lines ${first} to ${anchor.line} of ${anchor.path} are not part of one hunk of the diff. Choose lines of the diff.`
      : `Line ${anchor.line} of ${anchor.path} is not part of the diff. Choose a line of the diff.`
    return refusal(409, 'line_outside_diff', message)
  }
  const written = writtenOf(target.key)
  const id = nextId(written)
  const thread = lineThread(target.provider, id, anchor, authored(id, lineCommentBody(text, anchor.quote)))
  saveWritten(target.key, { ...written, threads: [...written.threads, thread], sequence: written.sequence + 1 })
  return HttpResponse.json({ commentId: id, threadKey: thread.threadId, state: null }, { status: 201 })
}

function authored(id: string, body: string): MockComment {
  return {
    commentId: id,
    authorIdentity: 'alice',
    authorDisplayName: 'Alice Example',
    isAiAuthored: false,
    isSystem: false,
    publishedAt: new Date().toISOString(),
    editedAt: null,
    body,
    originatingJobId: null,
  }
}

function generalThread(provider: Provider, id: string, comment: MockComment): MockThread {
  return {
    threadId: provider === 'azureDevOps' ? id : `comment-${id}`,
    kind: 'general',
    filePath: null,
    line: null,
    status: provider === 'azureDevOps' ? 'Active' : null,
    updatedAt: comment.publishedAt,
    reviewState: null,
    comments: [comment],
  }
}

/** The answer to a general comment or a comment on lines, which the mock stores for the pull request. */
export function postMockComment(target: CommentTarget, body: { text?: unknown; anchor?: unknown }) {
  const anchor = body.anchor && typeof body.anchor === 'object' ? readAnchor(body.anchor as Record<string, unknown>) : null
  if (typeof anchor === 'string') return HttpResponse.json({ error: anchor }, { status: 400 })
  const text = readText(body)
  if (!text) return textRequired()
  if (anchor) return postOnLines(target, text, anchor)
  const refused = refuseWrite(target)
  if (refused) return refused
  const written = writtenOf(target.key)
  const id = nextId(written)
  const thread = generalThread(target.provider, id, authored(id, text))
  saveWritten(target.key, { ...written, threads: [...written.threads, thread], sequence: written.sequence + 1 })
  return HttpResponse.json({ commentId: id, threadKey: thread.threadId, state: null }, { status: 201 })
}

/** The answer to a reply to a thread. */
export function postMockReply(target: CommentTarget, body: { threadKey?: unknown; text?: unknown }) {
  const text = readText(body)
  if (typeof body.threadKey !== 'string' || !body.threadKey) return HttpResponse.json({ error: 'threadKey is required.' }, { status: 400 })
  if (!text) return textRequired()
  const refused = refuseWrite(target)
  if (refused) return refused
  const thread = target.threads().find((candidate) => candidate.threadId === body.threadKey)
  if (!thread) return refusal(404, 'thread_not_found', 'The thread no longer exists.')
  if (thread.kind === 'activity') return refusal(409, 'action_unsupported', 'Entries that the provider wrote itself take no replies and no status.')
  const written = writtenOf(target.key)
  const id = nextId(written)
  const answered = thread.comments.filter((comment) => !comment.isSystem).at(-1)?.body
  // GitHub has no replies to an issue comment or a review summary, and Forgejo has no API for replies, so the
  // reply there is a new comment that quotes the answered comment. A reply to a Forgejo thread on a line is a review
  // comment on the same line, which the conversation lists in the same thread.
  const forgejoLine = target.provider === 'forgejo' && thread.kind === 'file' && (!!thread.line || !!thread.oldLine)
  if ((target.provider === 'forgejo' && !forgejoLine) || (target.provider === 'github' && thread.kind !== 'file')) {
    const created = generalThread(target.provider, id, authored(id, quote(answered, text)))
    saveWritten(target.key, { ...written, threads: [...written.threads, created], sequence: written.sequence + 1 })
    return HttpResponse.json({ commentId: id, threadKey: created.threadId, state: null }, { status: 201 })
  }
  const stored = firstKeyOf(written, thread.threadId)
  const replies = { ...written.replies, [stored]: [...(written.replies[stored] ?? []), authored(id, text)] }
  saveWritten(target.key, { ...written, replies, sequence: written.sequence + 1 })
  return HttpResponse.json({ commentId: id, threadKey: thread.threadId, state: null }, { status: 201 })
}

/** The answer to a change of the status of a thread. */
export function setMockStatus(target: CommentTarget, body: { threadKey?: unknown; status?: unknown }) {
  const status = typeof body.status === 'string' ? STATUS_NAMES[body.status.toLowerCase()] : undefined
  if (typeof body.threadKey !== 'string' || !body.threadKey || !status) {
    return HttpResponse.json({ error: 'threadKey is required, and status must be one of active, pending, fixed, wontFix, closed, byDesign.' }, { status: 400 })
  }
  const refused = refuseWrite(target)
  if (refused) return refused
  const thread = target.threads().find((candidate) => candidate.threadId === body.threadKey)
  if (!thread) return refusal(404, 'thread_not_found', 'The thread no longer exists.')
  if (target.provider === 'forgejo') return refusal(409, 'action_unsupported', FORGEJO_STATUS_NOTE)
  const accepted = statusesOf(target.provider).some((name) => name.toLowerCase() === (body.status as string).toLowerCase())
  if (!thread.status || (thread.kind !== 'general' && thread.kind !== 'file') || !accepted) {
    return refusal(409, 'action_unsupported', `${PROVIDER_NAMES[target.provider]} has no status for this thread.`)
  }
  const written = writtenOf(target.key)
  const statuses = { ...written.statuses, [firstKeyOf(written, thread.threadId)]: status }
  saveWritten(target.key, { ...written, statuses, sequence: written.sequence + 1 })
  return HttpResponse.json({ commentId: null, threadKey: thread.threadId, state: null })
}

/**
 * The handlers of the comment endpoints. `find` returns the pull request of a request in the client of the path, or
 * null when the client does not reach it.
 */
export function pullRequestCommentHandlers(base: string, find: (request: Request, clientId: string) => CommentTarget | null) {
  const notFound = () => HttpResponse.json({ error: 'The client does not reach this pull request.' }, { status: 404 })

  return [
    http.post(`${base}/__mock/pull-requests/view/comment-user`, ({ request }) => {
      const name = new URL(request.url).searchParams.get('name')
      write(PERSONA_KEY, name === 'victor' ? 'victor' : 'alice')
      write(OUTCOME_KEY, null)
      write(REFUSED_KEY, null)
      return HttpResponse.json({ name: persona() })
    }),

    http.post(`${base}/__mock/pull-requests/view/comment-outcome`, ({ request }) => {
      const code = new URL(request.url).searchParams.get('code')
      if (!OUTCOMES.includes(code as Outcome)) return HttpResponse.json({ error: `code must be one of ${OUTCOMES.join(', ')}.` }, { status: 400 })
      write(OUTCOME_KEY, code)
      return HttpResponse.json({ code })
    }),

    http.get(`${base}/clients/:clientId/pull-requests/view/comment-access`, async ({ request, params }) => {
      await delay(120)
      const target = find(request, params.clientId as string)
      return target ? HttpResponse.json(commentAccessOf(target)) : notFound()
    }),

    http.post(`${base}/clients/:clientId/pull-requests/view/comments`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as { text?: unknown; anchor?: unknown }
      return postMockComment(target, body)
    }),

    http.post(`${base}/clients/:clientId/pull-requests/view/comments/replies`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as { threadKey?: unknown; text?: unknown }
      return postMockReply(target, body)
    }),

    http.put(`${base}/clients/:clientId/pull-requests/view/comments/status`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as { threadKey?: unknown; status?: unknown }
      return setMockStatus(target, body)
    }),

    http.put(`${base}/clients/:clientId/pull-requests/view/comments/own`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const body = await request.json() as { threadKey?: unknown; commentId?: unknown; text?: unknown }
      if (typeof body.threadKey !== 'string' || !body.threadKey || typeof body.commentId !== 'string' || !body.commentId) {
        return HttpResponse.json({ error: 'threadKey and commentId are required.' }, { status: 400 })
      }
      const text = readText(body)
      if (!text) return textRequired()
      const located = locateOwnComment(target, 'edit', body.threadKey, body.commentId)
      if ('refused' in located) return located.refused
      const written = writtenOf(target.key)
      const edits = { ...written.edits, [located.comment.commentId]: { text, editedAt: new Date().toISOString() } }
      saveWritten(target.key, { ...written, edits, sequence: written.sequence + 1 })
      return HttpResponse.json({ commentId: located.comment.commentId, threadKey: located.thread.threadId, state: null })
    }),

    http.delete(`${base}/clients/:clientId/pull-requests/view/comments/own`, async ({ request, params }) => {
      await delay(300)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const target = find(request, params.clientId as string)
      if (!target) return notFound()
      const query = new URL(request.url).searchParams
      const threadKey = query.get('threadKey')
      const commentId = query.get('commentId')
      if (!threadKey || !commentId) return HttpResponse.json({ error: 'threadKey and commentId are required.' }, { status: 400 })
      const located = locateOwnComment(target, 'delete', threadKey, commentId)
      if ('refused' in located) return located.refused
      const written = writtenOf(target.key)
      const next = keyAfterDeletion(target.provider, located.thread, commentId)
      const keys = next && next !== threadKey ? { ...written.keys, [firstKeyOf(written, threadKey)]: next } : written.keys
      saveWritten(target.key, { ...written, deleted: [...written.deleted, commentId], keys, sequence: written.sequence + 1 })
      return HttpResponse.json({ commentId, threadKey: next, state: null })
    }),
  ]
}
