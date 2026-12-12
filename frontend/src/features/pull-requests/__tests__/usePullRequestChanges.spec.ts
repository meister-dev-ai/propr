// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { ALL_CHANGES, usePullRequestChanges, type ChangesComparison } from '@/features/pull-requests/usePullRequestChanges'
import type { UseRetainedPrData } from '@/features/reviews/composables/useRetainedPrData'
import type {
  PullRequestViewConversation,
  PullRequestViewFileDiff,
  PullRequestViewFiles,
  PullRequestViewRevisions,
} from '@/services/pullRequestViewService'

const getFiles = vi.fn()
const getFileDiff = vi.fn()
const getRevisions = vi.fn()
const useRetained = vi.fn()

vi.mock('@/services/pullRequestViewService', () => ({
  getPullRequestViewFiles: (...args: unknown[]) => getFiles(...args),
  getPullRequestViewFileDiff: (...args: unknown[]) => getFileDiff(...args),
  getPullRequestViewRevisions: (...args: unknown[]) => getRevisions(...args),
}))

vi.mock('@/features/reviews/composables/useRetainedPrData', () => ({
  useRetainedPrData: (...args: unknown[]) => useRetained(...args),
}))

const HEAD = 'a'.repeat(40)
const NEW_HEAD = 'c'.repeat(40)
const REVIEWED = 'd'.repeat(40)
const NEWER_REVIEWED = 'e'.repeat(40)
const MARKED = 'f'.repeat(40)
const EARLIER = '1'.repeat(40)
const LAST_REVIEW: ChangesComparison = { kind: 'lastReview' }
const identity = { provider: 'github' as const, host: 'https://github.com', repository: 'acme/shop', number: 42 }
const retainedIdentity = { clientId: 'client-a', repositoryId: 'acme/shop', pullRequestId: 42 }

function fileList(overrides: Partial<PullRequestViewFiles> = {}): PullRequestViewFiles {
  return {
    source: 'live',
    readAt: '2026-12-04T10:00:00Z',
    liveFailure: null,
    liveFailureMessage: null,
    revision: { key: 'rev-1', headSha: HEAD, baseSha: 'b'.repeat(40), iteration: null },
    compareTo: null,
    lastReviewedHeadSha: REVIEWED,
    files: [
      { filePath: 'src/cart.ts', originalPath: null, changeType: 'Modified', revisionKey: 'rev-1', additions: 2, deletions: 1 },
      { filePath: 'src/pricing.ts', originalPath: 'src/prices.ts', changeType: 'Renamed', revisionKey: 'rev-1', additions: null, deletions: null },
    ],
    commit: null,
    commitParent: null,
    ...overrides,
  }
}

function fileDiff(overrides: Partial<PullRequestViewFileDiff> = {}): PullRequestViewFileDiff {
  return {
    filePath: 'src/cart.ts',
    originalPath: null,
    changeType: 'Modified',
    unifiedDiff: '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -1 +1 @@\n-a\n+b',
    isBinary: false,
    availability: 'Available',
    availabilityMessage: null,
    additions: 1,
    deletions: 1,
    revisionKey: 'rev-1',
    compareTo: null,
    source: 'live',
    liveFailure: null,
    ...overrides,
  }
}

const conversation: PullRequestViewConversation = {
  source: 'live',
  readAt: '2026-12-04T10:00:00Z',
  liveFailure: null,
  threads: [
    {
      threadId: 'general-1', kind: 'general', filePath: null, line: null, status: null, updatedAt: null, reviewState: null,
      comments: [{ commentId: '1', authorIdentity: 'bob', authorDisplayName: 'Bob Example', isAiAuthored: false, isSystem: false, publishedAt: null, editedAt: null, body: 'Looks good.', originatingJobId: null }],
    },
    {
      threadId: 'file-1', kind: 'file', filePath: 'src/cart.ts', line: 40, status: 'Active', updatedAt: '2026-12-04T09:00:00Z', reviewState: null,
      comments: [
        { commentId: '2', authorIdentity: 'bob', authorDisplayName: 'Bob Example', isAiAuthored: false, isSystem: false, publishedAt: '2026-12-04T09:00:00Z', editedAt: null, body: 'Round the discount.', originatingJobId: null },
        { commentId: '3', authorIdentity: 'alice', authorDisplayName: 'Alice Example', isAiAuthored: false, isSystem: false, publishedAt: '2026-12-04T09:10:00Z', editedAt: '2026-12-04T09:12:00Z', body: 'Done.', originatingJobId: null },
      ],
    },
  ],
}

function revisionList(overrides: Partial<PullRequestViewRevisions> = {}): PullRequestViewRevisions {
  return {
    source: 'live',
    liveFailure: null,
    liveFailureMessage: null,
    revision: { key: 'rev-1', headSha: HEAD, baseSha: 'b'.repeat(40), iteration: null },
    revisions: [
      { headSha: HEAD, iteration: null, title: 'Round the discount', author: 'Alice Example', createdAt: '2026-12-04T09:00:00Z' },
      { headSha: EARLIER, iteration: null, title: 'Apply discount codes', author: 'Alice Example', createdAt: '2026-12-03T09:00:00Z' },
    ],
    truncated: false,
    ...overrides,
  }
}

function create(headSha = ref<string | null>(null), shownConversation: PullRequestViewConversation = conversation, lastMarked = ref<string | null>(null)) {
  return usePullRequestChanges({
    clientId: 'client-a',
    identity,
    retainedIdentity,
    conversation: () => shownConversation,
    headSha: () => headSha.value,
    lastMarkedHeadSha: () => lastMarked.value,
  })
}

describe('usePullRequestChanges', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getFiles.mockResolvedValue(fileList())
    getFileDiff.mockResolvedValue({ revisionChanged: false, diff: fileDiff() })
    getRevisions.mockResolvedValue(revisionList())
  })

  it('offers the live file list and the file threads of the conversation in the form of the retained data', async () => {
    const changes = create()
    expect(changes.source.value).toBeNull()
    const loading = changes.load()
    expect(changes.loading.value).toBe(true)
    await loading

    expect(getFiles).toHaveBeenCalledWith('client-a', identity, null)
    expect(changes.loading.value).toBe(false)
    expect(changes.error.value).toBeNull()
    expect(changes.empty.value).toBe(false)
    expect(changes.source.value).toBe('live')
    expect(changes.files.value).toEqual([
      { filePath: 'src/cart.ts', revisionKey: 'rev-1', changeType: 'Modified', originalPath: null, additions: 2, deletions: 1, compareTo: null },
      { filePath: 'src/pricing.ts', revisionKey: 'rev-1', changeType: 'Renamed', originalPath: 'src/prices.ts', additions: null, deletions: null, compareTo: null },
    ])
    expect(changes.threadCountForFile('src/cart.ts')).toBe(1)
    expect(changes.commentCountForFile('src/cart.ts')).toBe(2)
    expect(changes.commentCountForFile('src/pricing.ts')).toBe(0)
    expect(changes.prLevelThreads.value.map((thread) => thread.threadId)).toEqual(['general-1'])
    // The inline threads keep the display names of the conversation.
    const thread = changes.threads.value.find((candidate) => candidate.threadId === 'file-1')
    expect(thread?.comments?.map((comment) => (comment as { authorDisplayName?: string }).authorDisplayName)).toEqual(['Bob Example', 'Alice Example'])
  })

  it('counts the threads of a file whose path the provider writes with a leading slash', async () => {
    const slashed = { ...conversation, threads: conversation.threads.map((thread) => thread.filePath ? { ...thread, filePath: '/src/cart.ts' } : thread) }
    const changes = create(ref<string | null>(null), slashed)
    await changes.load()

    expect(changes.threadCountForFile('src/cart.ts')).toBe(1)
    expect(changes.commentCountForFile('src/cart.ts')).toBe(2)
  })

  it('is empty when the pull request changes no files', async () => {
    getFiles.mockResolvedValue(fileList({ files: [] }))
    const changes = create()
    await changes.load()

    expect(changes.empty.value).toBe(true)
  })

  it('reads a diff at the revision of the file list and returns it in the form of the diff viewer', async () => {
    const changes = create()
    await changes.load()

    const diff = await changes.loadFileDiff('src/cart.ts', 'rev-1')

    expect(getFileDiff).toHaveBeenCalledWith('client-a', identity, 'rev-1', 'src/cart.ts', null)
    expect(diff).toEqual({
      filePath: 'src/cart.ts',
      unifiedDiff: fileDiff().unifiedDiff,
      changeType: 'Modified',
      isBinary: false,
      originalPath: null,
      availability: 'Available',
      availabilityMessage: null,
    })
  })

  it('gives the reason for a diff that ProPR could not read live', async () => {
    getFileDiff.mockResolvedValue({ revisionChanged: false, diff: fileDiff({ unifiedDiff: null, availability: 'ProviderUnavailable', liveFailure: 'throttled' }) })
    const changes = create()
    await changes.load()

    const diff = await changes.loadFileDiff('src/cart.ts', 'rev-1')

    expect(diff?.availabilityMessage).toBe('The provider limited the rate of requests. ProPR reads the pull request again on the next refresh.')
  })

  it('marks new commits when a diff request finds a new revision, and loads them on request', async () => {
    const changes = create()
    await changes.load()
    getFileDiff.mockResolvedValue({ revisionChanged: true, message: 'The pull request has a new revision. Load its changes again.', revision: null })

    await expect(changes.loadFileDiff('src/cart.ts', 'rev-1')).rejects.toThrow('The pull request has new commits. Load them to see the diff of this file.')
    expect(changes.newCommits.value).toBe(true)

    getFiles.mockResolvedValue(fileList({ revision: { key: 'rev-2', headSha: NEW_HEAD, baseSha: 'b'.repeat(40), iteration: null } }))
    const loading = changes.loadNewCommits()
    expect(changes.reading.value).toBe(true)
    // The shown files stay until the new list has arrived.
    expect(changes.loading.value).toBe(false)
    expect(changes.files.value).toHaveLength(2)
    await loading

    expect(changes.newCommits.value).toBe(false)
    expect(changes.revision.value?.key).toBe('rev-2')
    expect(changes.reading.value).toBe(false)
  })

  it('hides the notice about new commits once the loaded files carry the new head, before the state reports it', async () => {
    const headSha = ref<string | null>(HEAD)
    const changes = create(headSha)
    await changes.load()
    getFileDiff.mockResolvedValue({ revisionChanged: true, message: 'The pull request has a new revision.', revision: null })
    await expect(changes.loadFileDiff('src/cart.ts', 'rev-1')).rejects.toThrow()
    expect(changes.newCommits.value).toBe(true)

    // The state still reports the head that it reported when the new files were requested.
    getFiles.mockResolvedValue(fileList({ revision: { key: 'rev-2', headSha: NEW_HEAD, baseSha: 'b'.repeat(40), iteration: null } }))
    await changes.loadNewCommits()
    expect(changes.revision.value?.headSha).toBe(NEW_HEAD)
    expect(changes.newCommits.value).toBe(false)

    headSha.value = NEW_HEAD
    expect(changes.newCommits.value).toBe(false)

    // A later head than the shown files marks new commits again.
    headSha.value = 'f'.repeat(40)
    expect(changes.newCommits.value).toBe(true)
  })

  it('marks new commits when the state of the pull request has another head commit', async () => {
    const headSha = ref<string | null>(HEAD.toUpperCase())
    const changes = create(headSha)
    await changes.load()
    expect(changes.newCommits.value).toBe(false)

    headSha.value = NEW_HEAD

    expect(changes.newCommits.value).toBe(true)
  })

  it('shows the changes since the last ProPR review and compares the diffs with the same commit', async () => {
    const changes = create()
    await changes.load()
    getFiles.mockResolvedValue(fileList({ compareTo: REVIEWED, files: [fileList().files[0]!] }))

    await changes.setComparison(LAST_REVIEW)

    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, REVIEWED)
    expect(changes.comparison.value).toEqual(LAST_REVIEW)
    expect(changes.shownComparison.value).toEqual(LAST_REVIEW)
    expect(changes.files.value.map((file) => [file.filePath, file.compareTo])).toEqual([['src/cart.ts', REVIEWED]])
    await changes.loadFileDiff('src/cart.ts', 'rev-1')
    expect(getFileDiff).toHaveBeenLastCalledWith('client-a', identity, 'rev-1', 'src/cart.ts', REVIEWED)

    getFiles.mockResolvedValue(fileList())
    await changes.setComparison(ALL_CHANGES)
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, null)
    expect(changes.files.value).toHaveLength(2)
  })

  it('compares with the head commit of a review that completed since the selection', async () => {
    const changes = create()
    await changes.load()
    getFiles
      .mockResolvedValueOnce(fileList({ compareTo: REVIEWED, lastReviewedHeadSha: NEWER_REVIEWED, files: [] }))
      .mockResolvedValueOnce(fileList({ compareTo: NEWER_REVIEWED, lastReviewedHeadSha: NEWER_REVIEWED, files: [] }))

    await changes.setComparison(LAST_REVIEW)

    expect(getFiles.mock.calls.map((call) => call[2])).toEqual([null, REVIEWED, NEWER_REVIEWED])
    expect(changes.lastReviewedHeadSha.value).toBe(NEWER_REVIEWED)
  })

  it('offers no comparison without a completed review', async () => {
    getFiles.mockResolvedValue(fileList({ lastReviewedHeadSha: null }))
    const changes = create()
    await changes.load()

    await changes.setComparison(LAST_REVIEW)

    expect(getFiles).toHaveBeenCalledTimes(1)
    expect(changes.comparison.value).toEqual(ALL_CHANGES)
  })

  it('keeps the shown files and returns to their comparison when another comparison fails', async () => {
    const changes = create()
    await changes.load()
    getFiles.mockRejectedValue(new Error('compareTo is not the head commit of a completed ProPR review of this pull request in this client.'))

    await changes.setComparison(LAST_REVIEW)

    expect(changes.readError.value).toBe('compareTo is not the head commit of a completed ProPR review of this pull request in this client.')
    expect(changes.comparison.value).toEqual(ALL_CHANGES)
    expect(changes.error.value).toBeNull()
    expect(changes.files.value).toHaveLength(2)

    getFiles.mockResolvedValue(fileList({ liveFailure: 'refused', liveFailureMessage: 'GitHub answered 401.', revision: null, files: [] }))
    await changes.setComparison(LAST_REVIEW)
    expect(changes.readError.value).toBe('The provider refused the credentials of the source control connection of this client. GitHub answered 401.')
    expect(changes.source.value).toBe('live')
    expect(changes.files.value).toHaveLength(2)
  })

  it('shows the changes since the last review of the user with the head commit of the newest earlier mark', async () => {
    const lastMarked = ref<string | null>(null)
    const changes = create(ref<string | null>(null), conversation, lastMarked)
    await changes.load()

    await changes.setComparison({ kind: 'myReview' })
    expect(getFiles).toHaveBeenCalledTimes(1)
    expect(changes.comparison.value).toEqual(ALL_CHANGES)

    lastMarked.value = MARKED
    getFiles.mockResolvedValue(fileList({ compareTo: MARKED, files: [fileList().files[0]!] }))
    await changes.setComparison({ kind: 'myReview' })

    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, MARKED)
    expect(changes.shownComparison.value).toEqual({ kind: 'myReview' })
    await changes.loadFileDiff('src/cart.ts', 'rev-1')
    expect(getFileDiff).toHaveBeenLastCalledWith('client-a', identity, 'rev-1', 'src/cart.ts', MARKED)
  })

  it('reads the revisions once per revision of the shown files and compares with a selected revision', async () => {
    const changes = create()
    await changes.load()
    await vi.waitFor(() => expect(changes.revisions.value).toHaveLength(2))
    await changes.load()

    expect(getRevisions).toHaveBeenCalledTimes(1)
    expect(getRevisions).toHaveBeenCalledWith('client-a', identity)
    expect(changes.revisions.value.map((revision) => revision.title)).toEqual(['Round the discount', 'Apply discount codes'])

    getFiles.mockResolvedValue(fileList({ compareTo: EARLIER, files: [fileList().files[0]!] }))
    await changes.setComparison({ kind: 'revision', headSha: EARLIER })
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, EARLIER)
    expect(changes.shownComparison.value).toEqual({ kind: 'revision', headSha: EARLIER })

    getFiles.mockResolvedValue(fileList({ revision: { key: 'rev-2', headSha: NEW_HEAD, baseSha: 'b'.repeat(40), iteration: null } }))
    await changes.loadNewCommits()
    await vi.waitFor(() => expect(getRevisions).toHaveBeenCalledTimes(2))
  })

  it('gives the reason of a failed read of the revisions and reads them again with the next file list', async () => {
    getRevisions.mockRejectedValueOnce(new Error('The revisions of the pull request could not be loaded.'))
    const changes = create()
    await changes.load()
    await vi.waitFor(() => expect(changes.revisionsError.value).toBe('The revisions of the pull request could not be loaded.'))
    expect(changes.revisions.value).toEqual([])

    await changes.load()
    await vi.waitFor(() => expect(changes.revisions.value).toHaveLength(2))
    expect(changes.revisionsError.value).toBe('')
  })

  it('reads the revisions of the same revision again after the provider failed to list them', async () => {
    getRevisions.mockResolvedValueOnce(revisionList({ source: 'unavailable', liveFailure: 'throttled', liveFailureMessage: 'GitHub answered 429.', revisions: [] }))
    const changes = create()
    await changes.load()
    await vi.waitFor(() => expect(changes.revisionsError.value).toBe(
      'The provider limited the rate of requests. ProPR reads the pull request again on the next refresh. GitHub answered 429.'))
    expect(changes.revisions.value).toEqual([])

    await changes.load()
    await vi.waitFor(() => expect(changes.revisions.value).toHaveLength(2))
    expect(getRevisions).toHaveBeenCalledTimes(2)
    expect(changes.revisionsError.value).toBe('')
  })

  it('takes the head commit of a review that completed while all changes are shown and keeps the shown files', async () => {
    getFiles.mockResolvedValue(fileList({ lastReviewedHeadSha: null }))
    const changes = create()
    await changes.load()
    expect(changes.lastReviewedHeadSha.value).toBeNull()

    getFiles.mockResolvedValue(fileList({
      revision: { key: 'rev-2', headSha: NEW_HEAD, baseSha: 'b'.repeat(40), iteration: null },
      lastReviewedHeadSha: REVIEWED,
      files: [],
    }))
    await changes.refreshLastReview()

    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, null)
    expect(changes.lastReviewedHeadSha.value).toBe(REVIEWED)
    expect(changes.revision.value?.key).toBe('rev-1')
    expect(changes.files.value).toHaveLength(2)
  })

  it('reads the changes since a review that completed while the comparison is shown', async () => {
    const changes = create()
    await changes.load()
    getFiles.mockResolvedValue(fileList({ compareTo: REVIEWED, files: [fileList().files[0]!] }))
    await changes.setComparison(LAST_REVIEW)

    getFiles.mockImplementation((_client, _identity, compareTo: string | null) => Promise.resolve(fileList({
      compareTo, lastReviewedHeadSha: NEWER_REVIEWED, files: compareTo === NEWER_REVIEWED ? [] : [fileList().files[0]!],
    })))
    await changes.refreshLastReview()

    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, NEWER_REVIEWED)
    expect(changes.shownComparison.value).toEqual(LAST_REVIEW)
    expect(changes.files.value).toEqual([])
  })

  it('reads no review head while the retained data is shown', async () => {
    useRetained.mockReturnValue({ files: ref([]), error: ref(null), load: vi.fn().mockResolvedValue(undefined), loadFileDiff: vi.fn() })
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'refused', revision: null, files: [] }))
    const changes = create()
    await changes.load()

    await changes.refreshLastReview()
    expect(getFiles).toHaveBeenCalledTimes(1)
  })

  it('shows the retained files and diffs with the reason when ProPR cannot read the file list live', async () => {
    const archive: Pick<UseRetainedPrData, 'files' | 'error' | 'load' | 'loadFileDiff'> = {
      files: ref([{ filePath: 'src/auth.ts', revisionKey: 'archive-rev', changeType: 'Modified' }]),
      error: ref(null),
      load: vi.fn().mockResolvedValue(undefined),
      loadFileDiff: vi.fn().mockResolvedValue({ filePath: 'src/auth.ts', unifiedDiff: 'retained diff', availability: 'Available' }),
    }
    useRetained.mockReturnValue(archive)
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'notCovered', liveFailureMessage: null, revision: null, files: [] }))
    const changes = create(ref<string | null>(NEW_HEAD))

    await changes.load()

    expect(useRetained).toHaveBeenCalledWith(retainedIdentity)
    expect(changes.source.value).toBe('retained')
    expect(changes.liveFailure.value).toBe('notCovered')
    expect(changes.files.value.map((file) => file.filePath)).toEqual(['src/auth.ts'])
    expect(changes.newCommits.value).toBe(false)
    expect(await changes.loadFileDiff('src/auth.ts', 'archive-rev')).toMatchObject({ unifiedDiff: 'retained diff' })
    expect(archive.loadFileDiff).toHaveBeenCalledWith('src/auth.ts', 'archive-rev')
    expect(getFileDiff).not.toHaveBeenCalled()
    // The threads still come from the conversation.
    expect(changes.threadCountForFile('src/cart.ts')).toBe(1)
  })

  it('returns from the retained data to the live changes once ProPR reads them again', async () => {
    const archive: Pick<UseRetainedPrData, 'files' | 'error' | 'load' | 'loadFileDiff'> = {
      files: ref([{ filePath: 'src/auth.ts', revisionKey: 'archive-rev', changeType: 'Modified' }]),
      error: ref(null),
      load: vi.fn().mockResolvedValue(undefined),
      loadFileDiff: vi.fn(),
    }
    useRetained.mockReturnValue(archive)
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'refused', revision: null, files: [] }))
    const changes = create()
    await changes.load()
    expect(changes.source.value).toBe('retained')

    // A second failure keeps the retained files, which ProPR read once.
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'throttled', revision: null, files: [] }))
    await changes.load()
    expect(changes.source.value).toBe('retained')
    expect(changes.liveFailure.value).toBe('throttled')
    expect(changes.files.value.map((file) => file.filePath)).toEqual(['src/auth.ts'])
    expect(archive.load).toHaveBeenCalledTimes(1)

    // An error keeps the retained files as well and gives its message.
    getFiles.mockRejectedValueOnce(new Error('The provider did not answer.'))
    await changes.load()
    expect(changes.source.value).toBe('retained')
    expect(changes.readError.value).toBe('The provider did not answer.')
    expect(changes.error.value).toBeNull()

    getFiles.mockResolvedValue(fileList())
    const reading = changes.load()
    expect(changes.reading.value).toBe(true)
    expect(changes.loading.value).toBe(false)
    await reading

    expect(changes.source.value).toBe('live')
    expect(changes.liveFailure.value).toBeNull()
    expect(changes.readError.value).toBe('')
    expect(changes.files.value.map((file) => file.filePath)).toEqual(['src/cart.ts', 'src/pricing.ts'])
    await changes.loadFileDiff('src/cart.ts', 'rev-1')
    expect(getFileDiff).toHaveBeenCalledWith('client-a', identity, 'rev-1', 'src/cart.ts', null)
    expect(archive.loadFileDiff).not.toHaveBeenCalled()
  })

  it('shows the error of a failed first read and reads again on request', async () => {
    getFiles.mockRejectedValueOnce(new Error('The installation has no database.'))
    const changes = create()

    await changes.load()
    expect(changes.error.value).toBe('The installation has no database.')
    expect(changes.loading.value).toBe(false)

    await changes.load()
    expect(changes.error.value).toBeNull()
    expect(changes.files.value).toHaveLength(2)
  })

  it('ignores a file list that arrives after a later read', async () => {
    const changes = create()
    await changes.load()
    let resolveEarlier!: (value: PullRequestViewFiles) => void
    getFiles.mockImplementationOnce(() => new Promise((resolve) => { resolveEarlier = resolve }))
    getFiles.mockResolvedValueOnce(fileList({ files: [] }))

    const earlier = changes.setComparison(LAST_REVIEW)
    await changes.setComparison(ALL_CHANGES)
    resolveEarlier(fileList({ compareTo: REVIEWED }))
    await earlier

    expect(changes.shownComparison.value).toEqual(ALL_CHANGES)
    expect(changes.files.value).toEqual([])
  })
})
