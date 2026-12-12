// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { beforeEach, describe, expect, it, vi } from 'vitest'
import {
  COMMIT_REVISION_CHANGED,
  usePullRequestCommitChanges,
  usePullRequestCommits,
} from '@/features/pull-requests/usePullRequestCommits'
import type {
  PullRequestViewCommits,
  PullRequestViewFileDiff,
  PullRequestViewFiles,
} from '@/services/pullRequestViewService'

const getCommits = vi.fn()
const getFiles = vi.fn()
const getFileDiff = vi.fn()

vi.mock('@/services/pullRequestViewService', () => ({
  getPullRequestViewCommits: (...args: unknown[]) => getCommits(...args),
  getPullRequestViewFiles: (...args: unknown[]) => getFiles(...args),
  getPullRequestViewFileDiff: (...args: unknown[]) => getFileDiff(...args),
}))

const NEWER = 'c2'.repeat(20)
const OLDER = 'c1'.repeat(20)
const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: 'acme/shop', number: 42 }
const revision = { key: 'head:base:', headSha: NEWER, baseSha: 'b0'.repeat(20), iteration: null }

function commitList(overrides: Partial<PullRequestViewCommits> = {}): PullRequestViewCommits {
  return {
    source: 'live',
    liveFailure: null,
    liveFailureMessage: null,
    revision,
    commits: [
      { sha: NEWER, parents: [OLDER], subject: 'Apply the discount', message: 'Apply the discount', messageTruncated: false, authorName: 'Alice', authoredAt: null },
      { sha: OLDER, parents: [], subject: 'Add the codes', message: 'Add the codes', messageTruncated: false, authorName: 'Alice', authoredAt: null },
    ],
    truncated: false,
    limit: 250,
    ...overrides,
  }
}

function commitFiles(overrides: Partial<PullRequestViewFiles> = {}): PullRequestViewFiles {
  return {
    source: 'live',
    readAt: '2026-12-07T08:00:00Z',
    liveFailure: null,
    liveFailureMessage: null,
    revision,
    compareTo: null,
    lastReviewedHeadSha: null,
    files: [{ filePath: 'src/cart.ts', originalPath: null, changeType: 'Modified', revisionKey: revision.key, additions: 2, deletions: 1 }],
    commit: NEWER,
    commitParent: OLDER,
    ...overrides,
  }
}

function fileDiff(overrides: Partial<PullRequestViewFileDiff> = {}): PullRequestViewFileDiff {
  return {
    filePath: 'src/cart.ts',
    originalPath: null,
    changeType: 'Modified',
    unifiedDiff: '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -1 +1 @@\n-a\n+b\n',
    isBinary: false,
    availability: 'Available',
    availabilityMessage: null,
    additions: 1,
    deletions: 1,
    revisionKey: revision.key,
    compareTo: null,
    source: 'live',
    liveFailure: null,
    ...overrides,
  }
}

describe('usePullRequestCommits', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('lists the commits in the order of the provider with the limit of the list', async () => {
    getCommits.mockResolvedValue(commitList({ truncated: true }))
    const commits = usePullRequestCommits({ clientId: 'client-a', identity })

    await commits.load()

    expect(getCommits).toHaveBeenCalledWith('client-a', identity)
    expect(commits.loaded.value).toBe(true)
    expect(commits.commits.value.map(commit => commit.sha)).toEqual([NEWER, OLDER])
    expect(commits.truncated.value).toBe(true)
    expect(commits.limit.value).toBe(250)
    expect(commits.revision.value).toEqual(revision)
    expect(commits.find(NEWER.toUpperCase())?.subject).toBe('Apply the discount')
    expect(commits.find('d'.repeat(40))).toBeNull()
  })

  it('keeps the reason of a failed live read with an empty list, because ProPR retains no commits', async () => {
    getCommits.mockResolvedValue(commitList({ source: 'unavailable', liveFailure: 'refused', liveFailureMessage: 'Bad credentials.', revision: null, commits: [] }))
    const commits = usePullRequestCommits({ clientId: 'client-a', identity })

    await commits.load()

    expect(commits.error.value).toBeNull()
    expect(commits.liveFailure.value).toBe('refused')
    expect(commits.liveFailureMessage.value).toBe('Bad credentials.')
    expect(commits.commits.value).toEqual([])
  })

  it('keeps the shown commits while a later read runs and reports a failed request', async () => {
    getCommits.mockResolvedValueOnce(commitList())
    const commits = usePullRequestCommits({ clientId: 'client-a', identity })
    await commits.load()

    let answer: (value: PullRequestViewCommits) => void = () => {}
    getCommits.mockReturnValueOnce(new Promise<PullRequestViewCommits>(resolve => { answer = resolve }))
    const reading = commits.load()
    expect(commits.reading.value).toBe(true)
    expect(commits.loading.value).toBe(false)
    expect(commits.commits.value).toHaveLength(2)
    answer(commitList({ commits: commitList().commits.slice(0, 1) }))
    await reading
    expect(commits.reading.value).toBe(false)
    expect(commits.commits.value).toHaveLength(1)

    getCommits.mockRejectedValueOnce(new Error('The server is not reachable.'))
    await commits.load()
    expect(commits.error.value).toBe('The server is not reachable.')

    getCommits.mockResolvedValueOnce(null)
    await commits.load()
    expect(commits.error.value).toBe('ProPR does not know this pull request in this client.')
  })
})

describe('usePullRequestCommitChanges', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('lists the files of the commit against its first parent and reads their diffs with the commit', async () => {
    getFiles.mockResolvedValue(commitFiles())
    getFileDiff.mockResolvedValue({ revisionChanged: false, diff: fileDiff() })
    const changes = usePullRequestCommitChanges({ clientId: 'client-a', identity, commit: NEWER })

    await changes.load()
    const diff = await changes.loadFileDiff('src/cart.ts', revision.key)

    expect(getFiles).toHaveBeenCalledWith('client-a', identity, null, NEWER)
    expect(changes.parent.value).toBe(OLDER)
    expect(changes.revision.value).toEqual(revision)
    expect(changes.files.value).toEqual([{
      filePath: 'src/cart.ts', revisionKey: revision.key, changeType: 'Modified', originalPath: null, additions: 2, deletions: 1, compareTo: OLDER,
    }])
    expect(getFileDiff).toHaveBeenCalledWith('client-a', identity, revision.key, 'src/cart.ts', null, NEWER)
    expect(diff?.unifiedDiff).toContain('+b')
    // The file threads of the pull request belong to the diff of the pull request, so a commit shows none.
    expect(changes.threads.value).toEqual([])
    expect(changes.commentCountForFile('src/cart.ts')).toBe(0)
    expect(changes.empty.value).toBe(false)
  })

  it('gives the reason as the error when ProPR cannot read the changes of the commit', async () => {
    getFiles.mockResolvedValue(commitFiles({
      source: 'unavailable', liveFailure: 'failed', liveFailureMessage: 'This commit has no parent commit.', revision: null, files: [], commitParent: null,
    }))
    const changes = usePullRequestCommitChanges({ clientId: 'client-a', identity, commit: OLDER })

    await changes.load()

    expect(changes.error.value).toBe(
      'ProPR could not read the changes of this commit from the provider. The provider answered with an error, or ProPR could not read the answer. '
      + 'This commit has no parent commit.',
    )
    expect(changes.files.value).toEqual([])
  })

  it('reports new commits when a diff request finds a new revision of the pull request', async () => {
    getFiles.mockResolvedValue(commitFiles())
    getFileDiff.mockResolvedValue({ revisionChanged: true, message: 'The pull request has a new revision.', revision: { ...revision, key: 'new:base:' } })
    const onRevisionChanged = vi.fn()
    const changes = usePullRequestCommitChanges({ clientId: 'client-a', identity, commit: NEWER, onRevisionChanged })
    await changes.load()

    await expect(changes.loadFileDiff('src/cart.ts', revision.key)).rejects.toThrow(COMMIT_REVISION_CHANGED)

    expect(changes.revisionChanged.value).toBe(true)
    expect(onRevisionChanged).toHaveBeenCalledTimes(1)
  })
})
