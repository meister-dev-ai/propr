// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import PullRequestCommitsTab from '@/features/pull-requests/components/PullRequestCommitsTab.vue'
import RetainedBrowserTab from '@/features/reviews/components/RetainedBrowserTab.vue'
import { usePullRequestCommits } from '@/features/pull-requests/usePullRequestCommits'
import type { ScmProvider } from '@/services/pullRequestHubService'
import type {
  PullRequestViewCommit,
  PullRequestViewCommits,
  PullRequestViewFiles,
  PullRequestViewOverview,
} from '@/services/pullRequestViewService'

const getCommits = vi.fn()
const getFiles = vi.fn()
const getFileDiff = vi.fn()

vi.mock('@/services/pullRequestViewService', () => ({
  getPullRequestViewCommits: (...args: unknown[]) => getCommits(...args),
  getPullRequestViewFiles: (...args: unknown[]) => getFiles(...args),
  getPullRequestViewFileDiff: (...args: unknown[]) => getFileDiff(...args),
}))

const MERGE = '9a0b84b92f6d3e4c5b6a7f8e9d0c1b2a3f4e5d6c'
const FEATURE = '4f2e1d0c9b8a7f6e5d4c3b2a1f0e9d8c7b6a5f4e'
const MAIN = '1c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d'
const revision = { key: 'head:base:', headSha: MERGE, baseSha: 'b0'.repeat(20), iteration: null }

const WEB_URLS: Record<ScmProvider, string> = {
  github: 'https://github.com/acme/shop/pull/42',
  gitLab: 'https://gitlab.example.com/acme/shop/-/merge_requests/42',
  forgejo: 'https://git.example.com/acme/shop/pulls/42',
  azureDevOps: 'https://dev.azure.com/acme/Shop/_git/shop/pullrequest/42',
}

function commit(sha: string, message: string | null, overrides: Partial<PullRequestViewCommit> = {}): PullRequestViewCommit {
  return {
    sha,
    parents: [],
    subject: message?.split('\n')[0] ?? null,
    message,
    messageTruncated: false,
    authorName: 'Alice Example',
    authoredAt: '2026-12-04T09:00:00Z',
    ...overrides,
  }
}

function commitList(overrides: Partial<PullRequestViewCommits> = {}): PullRequestViewCommits {
  return {
    source: 'live',
    liveFailure: null,
    liveFailureMessage: null,
    revision,
    commits: [
      commit(MERGE, "Merge branch 'main' into feature/cart", { parents: [FEATURE, MAIN] }),
      commit(FEATURE, 'Add discount codes\n\nEach code has a percentage.\nCodes ignore case.', { parents: [MAIN], authorName: 'Bob Builder' }),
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
    files: [
      { filePath: 'src/discounts.ts', originalPath: null, changeType: 'Added', revisionKey: revision.key, additions: 3, deletions: 0 },
      { filePath: 'src/legacy.ts', originalPath: null, changeType: 'Deleted', revisionKey: revision.key, additions: 0, deletions: 2 },
    ],
    commit: FEATURE,
    commitParent: MAIN,
    ...overrides,
  }
}

const diffViewerStub = {
  name: 'JobProtocolDiffViewer',
  props: ['fileResultId', 'diff', 'loading', 'diffError', 'onRetry', 'layout', 'wrap', 'loadingText'],
  template: '<div data-testid="diff-viewer-stub">{{ diffError ?? diff?.unifiedDiff }}</div>',
}

const mounted: VueWrapper[] = []

async function mountTab(options: { provider?: ScmProvider; commit?: string | null } = {}) {
  const provider = options.provider ?? 'forgejo'
  const identity = { provider, host: new URL(WEB_URLS[provider]).origin, repository: 'acme/shop', number: 42 }
  const commits = usePullRequestCommits({ clientId: 'client-a', identity })
  await commits.load()
  const overview = { identity, clientId: 'client-a', webUrl: WEB_URLS[provider] } as PullRequestViewOverview
  const wrapper = mount(PullRequestCommitsTab, {
    props: { commits, overview, identity, commit: options.commit ?? null },
    global: { stubs: { JobProtocolDiffViewer: diffViewerStub } },
  })
  mounted.push(wrapper)
  await flushPromises()
  return { wrapper, commits }
}

describe('PullRequestCommitsTab', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getCommits.mockResolvedValue(commitList())
    getFiles.mockResolvedValue(commitFiles())
    getFileDiff.mockImplementation((_client: string, _identity: unknown, _revision: string, path: string) =>
      Promise.resolve({
        revisionChanged: false,
        diff: {
          filePath: path, originalPath: null, changeType: 'Added', unifiedDiff: `diff of ${path}`, isBinary: false, availability: 'Available',
          availabilityMessage: null, additions: 1, deletions: 0, revisionKey: revision.key, compareTo: null, source: 'live', liveFailure: null,
        },
      }))
  })

  afterEach(() => {
    mounted.splice(0).forEach(wrapper => wrapper.unmount())
  })

  it('lists the commits in the order of the provider with subject, author, short hash and the merge commit marked', async () => {
    const { wrapper } = await mountTab()

    const rows = wrapper.findAll('[data-testid="commit-row"]')
    expect(rows.map(row => row.get('[data-testid="commit-open"]').text())).toEqual(["Merge branch 'main' into feature/cart", 'Add discount codes'])
    expect(rows.map(row => row.get('[data-testid="commit-row-sha"]').text())).toEqual(['9a0b84b', '4f2e1d0'])
    expect(rows[1]!.get('[data-testid="commit-row-author"]').text()).toBe('Bob Builder')
    expect(rows[0]!.find('[data-testid="commit-merge"]').exists()).toBe(true)
    expect(rows[1]!.find('[data-testid="commit-merge"]').exists()).toBe(false)
    // The message after the subject opens on request; a commit with a subject alone has none.
    expect(rows[0]!.find('[data-testid="commit-row-message"]').exists()).toBe(false)
    expect(rows[1]!.get('.commit-row-body').text()).toBe('Each code has a percentage.\nCodes ignore case.')
    expect(wrapper.find('[data-testid="commits-truncated"]').exists()).toBe(false)
  })

  it.each([
    ['github', `https://github.com/acme/shop/commit/${MERGE}`],
    ['gitLab', `https://gitlab.example.com/acme/shop/-/commit/${MERGE}`],
    ['forgejo', `https://git.example.com/acme/shop/commit/${MERGE}`],
    ['azureDevOps', `https://dev.azure.com/acme/Shop/_git/shop/commit/${MERGE}`],
  ] as const)('links each commit of %s to the commit on the provider', async (provider, expected) => {
    const { wrapper } = await mountTab({ provider })

    expect(wrapper.findAll('[data-testid="commit-row-provider-link"]')[0]!.attributes('href')).toBe(expected)
  })

  it('states the limit when the pull request has more commits than the list holds', async () => {
    getCommits.mockResolvedValue(commitList({ truncated: true }))
    const { wrapper } = await mountTab({ provider: 'github' })

    expect(wrapper.get('[data-testid="commits-truncated"]').text()).toBe(
      'ProPR lists at most 250 commits of a pull request. This pull request has more, so the list ends after the first 250 commits that GitHub returns.',
    )
  })

  it('states that the retained data holds no commits when ProPR cannot read them, and reads them again on request', async () => {
    getCommits.mockResolvedValueOnce(commitList({ source: 'unavailable', liveFailure: 'throttled', revision: null, commits: [] }))
    const { wrapper } = await mountTab()

    expect(wrapper.get('[data-testid="commits-live-failure-text"]').text()).toBe(
      'ProPR could not read the commits from the provider. The provider limited the rate of requests. ProPR reads the pull request again on the '
      + 'next refresh. The data that ProPR retained for this client holds no commits.',
    )
    expect(wrapper.find('[data-testid="commits-list"]').exists()).toBe(false)

    await wrapper.get('[data-testid="commits-retry-live"]').trigger('click')
    await flushPromises()
    expect(getCommits).toHaveBeenCalledTimes(2)
    expect(wrapper.findAll('[data-testid="commit-row"]')).toHaveLength(2)
  })

  it('selects a commit and returns to the list', async () => {
    const { wrapper } = await mountTab()

    await wrapper.findAll('[data-testid="commit-open"]')[1]!.trigger('click')
    expect(wrapper.emitted('select')).toEqual([[FEATURE]])

    await wrapper.setProps({ commit: FEATURE })
    await flushPromises()
    await wrapper.get('[data-testid="commit-back"]').trigger('click')
    expect(wrapper.emitted('select')).toEqual([[FEATURE], [null]])
  })

  it('shows the files and diffs of the selected commit against its first parent, with links at the commit', async () => {
    const { wrapper } = await mountTab({ commit: FEATURE })

    expect(getFiles).toHaveBeenCalledWith('client-a', expect.objectContaining({ provider: 'forgejo' }), null, FEATURE)
    expect(wrapper.get('[data-testid="commit-subject"]').text()).toBe('Add discount codes')
    expect(wrapper.get('[data-testid="commit-author"]').text()).toBe('Bob Builder')
    expect(wrapper.get('[data-testid="commit-sha"]').text()).toBe('4f2e1d0')
    expect(wrapper.get('[data-testid="commit-parent"]').text()).toBe('compared with its parent 1c2d3e4')
    expect(wrapper.get('[data-testid="commit-provider-link"]').attributes('href')).toBe(`https://git.example.com/acme/shop/commit/${FEATURE}`)
    expect(wrapper.get('[data-testid="browser-file-count"]').text()).toBe('2 / 2')
    expect(getFileDiff).toHaveBeenCalledWith('client-a', expect.anything(), revision.key, 'src/discounts.ts', null, FEATURE)
    const sections = wrapper.findAll('[data-testid="browser-diff-section"]')
    expect(sections.map(section => section.attributes('data-diff-file-path'))).toEqual(['src/discounts.ts', 'src/legacy.ts'])
    expect(sections[0]!.get('[data-testid="diff-viewer-stub"]').text()).toBe('diff of src/discounts.ts')
    // A deleted file does not exist at the commit, so only the added file links to the provider.
    expect(sections[0]!.get('[data-testid="diff-file-provider-link"]').attributes('href'))
      .toBe(`https://git.example.com/acme/shop/src/commit/${FEATURE}/src/discounts.ts`)
    expect(sections[1]!.find('[data-testid="diff-file-provider-link"]').exists()).toBe(false)
  })

  // The providers anchor a comment on a line of the diff of the pull request, so the diff of a commit takes no comments
  // on lines and no reviewed marks.
  it('offers no line comments and no reviewed marks on the diff of a commit', async () => {
    const { wrapper } = await mountTab({ commit: FEATURE })

    const browser = wrapper.getComponent(RetainedBrowserTab)
    expect(browser.props('lineComments')).toBeNull()
    expect(browser.props('marks')).toBeNull()
    // Without threads and findings, the filter by findings and comments has no use.
    expect(wrapper.find('[data-testid="browser-presence-filter"]').exists()).toBe(false)
  })

  it('gives the reason when ProPR cannot read the changes of the commit and reads them again on request', async () => {
    getFiles.mockResolvedValueOnce(commitFiles({
      source: 'unavailable', liveFailure: 'failed', liveFailureMessage: 'This commit has no parent commit.', revision: null, files: [], commitParent: null,
    }))
    const { wrapper } = await mountTab({ commit: FEATURE })

    expect(wrapper.get('[data-testid="retained-error"]').text()).toContain('This commit has no parent commit.')
    await wrapper.get('[data-testid="retained-retry"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="browser-file-count"]').text()).toBe('2 / 2')
  })

  it('says so when the commits of the pull request do not include the commit of the address', async () => {
    const { wrapper } = await mountTab({ commit: 'd'.repeat(40) })

    expect(wrapper.get('[data-testid="commit-unknown"]').text()).toContain('The commits of the pull request do not include ddddddd.')
    expect(getFiles).not.toHaveBeenCalled()
  })

  it('does not call a commit of the address missing when the list of commits ends at the limit', async () => {
    getCommits.mockResolvedValue(commitList({ truncated: true }))
    const { wrapper } = await mountTab({ commit: 'd'.repeat(40) })

    const notice = wrapper.get('[data-testid="commit-unknown"]').text()
    expect(notice).toContain('ddddddd is not among the first 250 commits that ProPR lists for this pull request')
    expect(notice).not.toContain('do not include')
    expect(getFiles).not.toHaveBeenCalled()
  })

  it('reads the commits again when a diff request finds new commits, and then the files of the commit', async () => {
    const pushed = { ...revision, key: 'new:base:' }
    getFileDiff.mockImplementation((_client: string, _identity: unknown, key: string, path: string) => Promise.resolve(key === pushed.key
      ? {
        revisionChanged: false,
        diff: {
          filePath: path, originalPath: null, changeType: 'Added', unifiedDiff: `diff of ${path} after the push`, isBinary: false, availability: 'Available',
          availabilityMessage: null, additions: 1, deletions: 0, revisionKey: key, compareTo: null, source: 'live', liveFailure: null,
        },
      }
      : { revisionChanged: true, message: 'The pull request has a new revision.', revision: pushed }))
    getCommits.mockResolvedValueOnce(commitList()).mockResolvedValue(commitList({ revision: pushed }))
    getFiles.mockResolvedValueOnce(commitFiles()).mockResolvedValue(commitFiles({ revision: pushed, files: commitFiles().files.map(file => ({ ...file, revisionKey: pushed.key })) }))
    const { wrapper } = await mountTab({ commit: FEATURE })

    expect(getCommits).toHaveBeenCalledTimes(2)
    expect(getFiles).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="commit-new-commits"]').exists()).toBe(false)
    expect(wrapper.findAll('[data-testid="diff-viewer-stub"]')[0]!.text()).toBe('diff of src/discounts.ts after the push')
  })
})
