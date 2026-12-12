// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { shallowRef } from 'vue'
import type { Mock } from 'vitest'
import { usePullRequestChanges } from '@/features/pull-requests/usePullRequestChanges'
import {
  useRetainedPrData,
  type RetainedPrIdentity,
  type RetainedThread,
  type UseRetainedPrData,
} from '@/features/reviews/composables/useRetainedPrData'
import type { PullRequestViewConversation, PullRequestViewThread } from '@/services/pullRequestViewService'

interface RequestOptions {
  params: { path?: Record<string, unknown>; query: Record<string, unknown> }
}

interface Answer {
  data?: unknown
  error?: unknown
  response: { ok: boolean; status: number }
}

interface ArchiveFile {
  filePath?: string | null
  revisionKey?: string | null
  changeType?: string | null
  isBinary?: boolean
}

interface ArchiveDiff {
  filePath?: string | null
  unifiedDiff?: string | null
  changeType?: string | null
  isBinary?: boolean
}

/** A source of the data of RetainedBrowserTab, created for the coordinates of a pull request. */
export interface BrowserDataSource {
  name: string
  create: (identity: RetainedPrIdentity) => UseRetainedPrData
}

// The revision key of the live file list for an archive file without a revision. A diff request with it asks the
// archive for the file without a revision, as the archive source does.
const LIVE_REVISION = 'live-revision'

const ARCHIVE_PATHS = {
  threads: '/clients/{clientId}/review-archive/pull-requests/threads',
  files: '/clients/{clientId}/review-archive/pull-requests/files',
  diff: '/clients/{clientId}/review-archive/pull-requests/file-diff',
} as const

function ok(data: unknown): Answer {
  return { data, error: undefined, response: { ok: true, status: 200 } }
}

function toLiveThread(thread: RetainedThread): PullRequestViewThread {
  return {
    threadId: thread.threadId ?? null,
    kind: thread.filePath ? 'file' : 'general',
    filePath: thread.filePath ?? null,
    line: thread.line ?? null,
    status: thread.status ?? null,
    updatedAt: thread.updatedAt ?? null,
    reviewState: null,
    comments: (thread.comments ?? []).map((comment) => ({
      commentId: comment.commentId ?? null,
      authorIdentity: comment.authorIdentity ?? '',
      authorDisplayName: comment.authorIdentity ?? '',
      isAiAuthored: comment.isAiAuthored ?? false,
      isSystem: false,
      publishedAt: comment.publishedAt ?? null,
      editedAt: null,
      body: comment.body ?? '',
      originatingJobId: comment.originatingJobId ?? null,
    })),
  }
}

/**
 * The two data sources of RetainedBrowserTab for a spec that answers the requests of the retained data with `archive`:
 * the retained data itself, and the live changes of the PR view. The live source asks `archive` as well and returns its
 * answers in the form of the PR view: the archive files become the live file list, the archive diffs the live diffs,
 * and the archive threads the conversation. One spec then covers both sources with the same answers, and the calls of
 * `archive` record the requests of both.
 *
 * The spec passes {@link dispatch} as the GET method of the API client.
 */
export function browserDataSources(archive: Mock) {
  function archiveQuery(identity: { repositoryId: string; pullRequestId: number }) {
    return { repositoryId: identity.repositoryId, pullRequestId: identity.pullRequestId }
  }

  // The live identity carries the repository and the number of the retained coordinates, so the archive requests of
  // the live source carry the same coordinates as the requests of the archive source.
  async function dispatchLive(path: string, options: RequestOptions): Promise<Answer> {
    const query = options.params.query
    const coordinates = { repositoryId: String(query.repository), pullRequestId: Number(query.number) }
    const archiveOptions = (extra: Record<string, unknown> = {}) => ({
      params: { path: options.params.path, query: { ...archiveQuery(coordinates), ...extra } },
    })
    if (path.endsWith('/pull-requests/view/files')) {
      const answer = (await archive(ARCHIVE_PATHS.files, archiveOptions())) as Answer
      if (!answer.response.ok) return answer
      const files = (answer.data ?? []) as ArchiveFile[]
      return ok({
        source: 'live',
        readAt: '2026-12-01T10:00:00Z',
        liveFailure: null,
        liveFailureMessage: null,
        revision: { key: LIVE_REVISION, headSha: 'a'.repeat(40), baseSha: 'b'.repeat(40), iteration: null },
        compareTo: query.compareTo ?? null,
        lastReviewedHeadSha: null,
        files: files.map((file) => ({
          filePath: file.filePath,
          originalPath: null,
          changeType: file.changeType ?? null,
          revisionKey: file.revisionKey ?? LIVE_REVISION,
          additions: null,
          deletions: null,
        })),
      })
    }
    if (path.endsWith('/pull-requests/view/file-diff')) {
      const revisionKey = query.revision === LIVE_REVISION ? undefined : query.revision
      const answer = (await archive(ARCHIVE_PATHS.diff, archiveOptions({ filePath: query.path, revisionKey }))) as Answer
      if (!answer.response.ok) return answer
      const diff = (answer.data ?? {}) as ArchiveDiff
      return ok({
        ...diff,
        originalPath: null,
        availability: diff.isBinary ? 'Binary' : 'Available',
        availabilityMessage: null,
        revisionKey: query.revision,
        compareTo: query.compareTo ?? null,
        source: 'live',
        liveFailure: null,
      })
    }
    // The live source reads the revisions of the shown files for its comparison selector.
    if (path.endsWith('/pull-requests/view/revisions')) {
      return ok({
        source: 'live',
        readAt: '2026-12-01T10:00:00Z',
        liveFailure: null,
        liveFailureMessage: null,
        revision: { key: LIVE_REVISION, headSha: 'a'.repeat(40), baseSha: 'b'.repeat(40), iteration: null },
        revisions: [],
        truncated: false,
      })
    }
    throw new Error(`Unexpected request ${path}`)
  }

  function dispatch(path: string, options: RequestOptions): Promise<Answer> {
    return path.includes('/pull-requests/view/') ? dispatchLive(path, options) : Promise.resolve(archive(path, options))
  }

  const retainedSource: BrowserDataSource = {
    name: 'retained data',
    create: (identity) => useRetainedPrData(identity),
  }

  const liveSource: BrowserDataSource = {
    name: 'live changes',
    create: (identity) => {
      const conversation = shallowRef<PullRequestViewConversation | null>(null)
      const changes = usePullRequestChanges({
        clientId: identity.clientId,
        identity: { provider: 'github', host: 'https://github.com', repository: identity.repositoryId, number: identity.pullRequestId },
        retainedIdentity: identity,
        conversation: () => conversation.value,
        headSha: () => null,
      })
      const loadFiles = changes.load
      // The PR view reads the conversation next to the changes, so the source reads the threads with the files.
      changes.load = async () => {
        const [threads] = await Promise.all([
          archive(ARCHIVE_PATHS.threads, { params: { path: { clientId: identity.clientId }, query: archiveQuery(identity) } }) as Promise<Answer>,
          loadFiles(),
        ])
        const retained = threads.response.ok ? ((threads.data ?? []) as RetainedThread[]) : []
        conversation.value = { source: 'live', readAt: null, liveFailure: null, threads: retained.map(toLiveThread) }
      }
      return changes
    },
  }

  return { dispatch, all: [retainedSource, liveSource] }
}
