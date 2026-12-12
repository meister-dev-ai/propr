// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, ref, type Ref } from 'vue'
import PullRequestChangesTab from '@/features/pull-requests/components/PullRequestChangesTab.vue'
import PullRequestLineComposer from '@/features/pull-requests/components/PullRequestLineComposer.vue'
import { usePullRequestComments, type UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { BrowserLineComments } from '@/features/reviews/browserLineComments'
import RetainedBrowserTab from '@/features/reviews/components/RetainedBrowserTab.vue'
import { usePullRequestChanges, type UsePullRequestChanges } from '@/features/pull-requests/usePullRequestChanges'
import { usePullRequestReviewMarks, type UsePullRequestReviewMarks } from '@/features/pull-requests/usePullRequestReviewMarks'
import type {
  PullRequestReviewMarks,
  PullRequestViewConversation,
  PullRequestViewFiles,
  PullRequestViewOverview,
  PullRequestViewRevisionEntry,
} from '@/services/pullRequestViewService'

const getFiles = vi.fn()
const getFileDiff = vi.fn()
const getRevisions = vi.fn()
const getMarks = vi.fn()
const setMarks = vi.fn()
const useRetained = vi.fn()
const getAccess = vi.fn()
const post = vi.fn()
const editOwn = vi.fn()
const deleteOwn = vi.fn()

vi.mock('@/services/pullRequestViewService', () => ({
  getPullRequestViewFiles: (...args: unknown[]) => getFiles(...args),
  getPullRequestViewFileDiff: (...args: unknown[]) => getFileDiff(...args),
  getPullRequestViewRevisions: (...args: unknown[]) => getRevisions(...args),
  getPullRequestReviewMarks: (...args: unknown[]) => getMarks(...args),
  setPullRequestReviewMarks: (...args: unknown[]) => setMarks(...args),
}))

vi.mock('@/services/pullRequestCommentsService', () => ({
  getPullRequestCommentAccess: (...args: unknown[]) => getAccess(...args),
  postPullRequestComment: (...args: unknown[]) => post(...args),
  replyToPullRequestThread: vi.fn(),
  setPullRequestThreadStatus: vi.fn(),
  editOwnPullRequestComment: (...args: unknown[]) => editOwn(...args),
  deleteOwnPullRequestComment: (...args: unknown[]) => deleteOwn(...args),
}))
vi.mock('@/features/reviews/composables/useRetainedPrData', () => ({
  useRetainedPrData: (...args: unknown[]) => useRetained(...args),
}))

const HEAD = 'a'.repeat(40)
const REVIEWED = 'd'.repeat(40)
const MARKED = 'e'.repeat(40)
const EARLIER = '1234567'.padEnd(40, '0')
const identity = { provider: 'github' as const, host: 'https://github.com', repository: 'acme/shop', number: 42 }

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
      { filePath: 'src/legacy.ts', originalPath: null, changeType: 'Deleted', revisionKey: 'rev-1', additions: 0, deletions: 3 },
      { filePath: 'src/pricing.ts', originalPath: 'src/prices.ts', changeType: 'Renamed', revisionKey: 'rev-1', additions: null, deletions: null },
    ],
    commit: null,
    commitParent: null,
    ...overrides,
  }
}

const diffViewerStub = {
  name: 'JobProtocolDiffViewer',
  props: ['fileResultId', 'diff', 'loading', 'diffError', 'onRetry', 'layout', 'wrap', 'loadingText'],
  template: '<div data-testid="diff-viewer-stub">{{ diffError ?? diff?.unifiedDiff }}</div>',
}

function revisionEntry(headSha: string, overrides: Partial<PullRequestViewRevisionEntry> = {}): PullRequestViewRevisionEntry {
  return { headSha, iteration: null, title: null, author: 'Alice Example', createdAt: '2026-12-03T09:00:00Z', ...overrides }
}

function markList(overrides: Partial<PullRequestReviewMarks> = {}): PullRequestReviewMarks {
  return {
    lastMarkedHeadSha: MARKED,
    liveFailure: null,
    liveFailureMessage: null,
    marks: [
      { filePath: 'src/cart.ts', headSha: MARKED, status: 'valid' },
      { filePath: 'src/legacy.ts', headSha: MARKED, status: 'outdated' },
    ],
    ...overrides,
  }
}

const mounted: VueWrapper[] = []
// The marks of the last mounted tab.
let shownMarks: UsePullRequestReviewMarks | null = null

// A diff viewer that shows the inline threads of a file in the order of the list and reports them as anchored.
const inlineDiffViewerStub = {
  name: 'JobProtocolDiffViewer',
  props: [
    'fileResultId', 'diff', 'loading', 'diffError', 'onRetry', 'layout', 'wrap', 'loadingText', 'inlineThreads', 'lineComments',
    'scrollMode', 'showFileHeader',
  ],
  emits: ['update:anchored-ids', 'comment-line'],
  mounted(this: { $emit: (event: string, ids: string[]) => void; inlineThreads?: { id: string }[] }) {
    this.$emit('update:anchored-ids', (this.inlineThreads ?? []).map((thread) => thread.id))
  },
  template: '<div data-testid="diff-viewer-stub"><div v-for="thread in inlineThreads ?? []" :key="thread.id"><slot name="thread" :thread="thread" /></div></div>',
}

interface MountOptions {
  marks?: boolean
  /** The conversation whose file threads the diffs show. */
  conversation?: () => PullRequestViewConversation | null
  /** Shows the inline threads with the stub of the diff viewer that renders them. */
  inlineThreads?: boolean
}

async function mountTab(headSha: Ref<string | null> = ref(null), extraProps: Record<string, unknown> = {}, options: MountOptions = {}) {
  const changes = usePullRequestChanges({
    clientId: 'client-a',
    identity,
    retainedIdentity: { clientId: 'client-a', repositoryId: 'acme/shop', pullRequestId: 42 },
    conversation: options.conversation ?? (() => null),
    headSha: () => headSha.value,
    lastMarkedHeadSha: () => marks?.lastMarkedHeadSha.value ?? null,
  })
  const marks = options.marks
    ? usePullRequestReviewMarks({
      clientId: 'client-a',
      identity,
      shownHead: () => (changes.source.value === 'retained' ? null : changes.revision.value?.headSha ?? null),
    })
    : null
  shownMarks = marks
  await changes.load()
  await marks?.load()
  const overview = { identity, clientId: 'client-a', webUrl: 'https://github.com/acme/shop/pull/42' } as PullRequestViewOverview
  const wrapper = mount(PullRequestChangesTab, {
    props: { changes, overview, marks, ...extraProps },
    global: { stubs: { JobProtocolDiffViewer: options.inlineThreads ? inlineDiffViewerStub : diffViewerStub } },
  })
  mounted.push(wrapper)
  await flushPromises()
  return wrapper
}

function section(wrapper: VueWrapper, path: string) {
  return wrapper.get(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
}

describe('PullRequestChangesTab', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getFiles.mockResolvedValue(fileList())
    getFileDiff.mockImplementation((_client, _identity, _revision, path: string) =>
      Promise.resolve({ revisionChanged: false, diff: { filePath: path, unifiedDiff: `diff of ${path}`, availability: 'Available', isBinary: false } }))
    getRevisions.mockResolvedValue({
      source: 'live', liveFailure: null, liveFailureMessage: null, revision: fileList().revision, truncated: false,
      revisions: [revisionEntry(HEAD, { title: 'Round the discount' }), revisionEntry(EARLIER, { title: 'Apply discount codes' })],
    })
    getMarks.mockResolvedValue(markList())
    setMarks.mockResolvedValue(true)
  })

  afterEach(() => {
    for (const wrapper of mounted.splice(0)) wrapper.unmount()
  })

  it('shows the changes since the last ProPR review and the message of a failed comparison next to the selector', async () => {
    const wrapper = await mountTab()
    const selector = wrapper.get<HTMLSelectElement>('[data-testid="changes-comparison"]')
    expect(selector.findAll('option').map((option) => option.text())).toEqual(['All changes', 'Since the last ProPR review', '1234567 · Apply discount codes'])
    expect(selector.findAll('option')[1]!.attributes('disabled')).toBeUndefined()

    getFiles.mockResolvedValue(fileList({ compareTo: REVIEWED, files: [fileList().files[0]!] }))
    await selector.setValue('lastReview')
    await flushPromises()
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, REVIEWED)
    expect(wrapper.findAll('[data-testid="browser-diff-section"]').map((item) => item.attributes('data-diff-file-path'))).toEqual(['src/cart.ts'])
    expect(getFileDiff).toHaveBeenLastCalledWith('client-a', identity, 'rev-1', 'src/cart.ts', REVIEWED)

    getFiles.mockRejectedValue(new Error('The provider answered with an error.'))
    await selector.setValue('all')
    await flushPromises()
    expect(wrapper.get('[data-testid="changes-read-error"]').text()).toBe('The provider answered with an error.')
    expect(selector.element.value).toBe('lastReview')
    expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(1)
  })

  it('offers the comparison with the last ProPR review only after a completed review', async () => {
    getFiles.mockResolvedValue(fileList({ lastReviewedHeadSha: null }))
    const wrapper = await mountTab()

    const selector = wrapper.get('[data-testid="changes-comparison"]')
    expect(selector.findAll('option')[1]!.attributes('disabled')).toBeDefined()
    expect(selector.attributes('title')).toBe('No ProPR review of this pull request has completed in this client.')
  })

  it('shows the empty comparison and returns to all changes from it', async () => {
    const wrapper = await mountTab()
    getFiles.mockResolvedValue(fileList({ compareTo: REVIEWED, files: [] }))
    await wrapper.get('[data-testid="changes-comparison"]').setValue('lastReview')
    await flushPromises()
    expect(wrapper.get('[data-testid="retained-empty"]').text()).toContain('No file changed since the last ProPR review.')

    getFiles.mockResolvedValue(fileList())
    await wrapper.get('[data-testid="changes-show-all"]').trigger('click')
    await flushPromises()

    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, null)
    expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(3)
  })

  it('shows a notice when the pull request changes no files', async () => {
    getFiles.mockResolvedValue(fileList({ files: [] }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="retained-empty"]').text()).toBe('The pull request changes no files.')
  })

  it('shows a notice about new commits and loads them on request', async () => {
    const headSha = ref<string | null>(HEAD)
    const wrapper = await mountTab(headSha)
    expect(wrapper.find('[data-testid="changes-new-commits"]').exists()).toBe(false)

    headSha.value = 'c'.repeat(40)
    await flushPromises()
    expect(wrapper.get('[data-testid="changes-new-commits"]').text()).toContain('The pull request has new commits.')

    getFiles.mockResolvedValue(fileList({
      revision: { key: 'rev-2', headSha: 'c'.repeat(40), baseSha: 'b'.repeat(40), iteration: null },
      files: fileList().files.map((file) => ({ ...file, revisionKey: 'rev-2' })),
    }))
    await wrapper.get('[data-testid="changes-load-new-commits"]').trigger('click')
    await flushPromises()

    expect(getFiles).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="changes-new-commits"]').exists()).toBe(false)
    expect(getFileDiff).toHaveBeenLastCalledWith('client-a', identity, 'rev-2', expect.any(String), null)
  })

  it('shows the notice about new commits when a diff request finds a new revision', async () => {
    getFileDiff.mockResolvedValue({ revisionChanged: true, message: 'The pull request has a new revision. Load its changes again.', revision: null })
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="changes-new-commits"]').text()).toContain('The pull request has new commits.')
    expect(section(wrapper, 'src/cart.ts').text()).toContain('The pull request has new commits. Load them to see the diff of this file.')
  })

  it('shows the old path of a renamed file, and the line counts only where the file list has them', async () => {
    const wrapper = await mountTab()

    expect(section(wrapper, 'src/pricing.ts').get('[data-testid="diff-file-original-path"]').text()).toBe('from src/prices.ts')
    expect(section(wrapper, 'src/pricing.ts').find('[data-testid="diff-file-counts"]').exists()).toBe(false)
    expect(section(wrapper, 'src/cart.ts').find('[data-testid="diff-file-original-path"]').exists()).toBe(false)
    const counts = section(wrapper, 'src/cart.ts').get('[data-testid="diff-file-counts"]')
    expect(counts.findAll('span').map((count) => count.text())).toEqual(['+2', '−1'])
    expect(counts.attributes('aria-label')).toBe('2 lines added, 1 line removed')
    expect(section(wrapper, 'src/legacy.ts').get('[data-testid="diff-file-counts"]').findAll('span').map((count) => count.text())).toEqual(['+0', '−3'])
  })

  it('links each file to the provider at the head commit of the shown files, except a deleted file', async () => {
    const wrapper = await mountTab()

    expect(section(wrapper, 'src/cart.ts').get('[data-testid="diff-file-provider-link"]').attributes('href'))
      .toBe(`https://github.com/acme/shop/blob/${HEAD}/src/cart.ts`)
    expect(section(wrapper, 'src/legacy.ts').find('[data-testid="diff-file-provider-link"]').exists()).toBe(false)
  })

  it('resolves the relative links and images of a Markdown file at the commit and the path of each side', async () => {
    getFiles.mockResolvedValue(fileList({
      files: [{ filePath: 'docs/guide.md', originalPath: 'old/guide.md', changeType: 'Renamed', revisionKey: 'rev-1', additions: 1, deletions: 1 }],
    }))
    const unifiedDiff = ['--- a/old/guide.md', '+++ b/docs/guide.md', '@@ -3,3 +3,3 @@', ' See [the setup](setup.md#install).',
      '-![Old flow](images/old.png)', '+![Flow](images/flow.svg#detail)', ' [Outside](../../../outside.md) [Encoded](..%2F..%2Fother.md)'].join('\n')
    getFileDiff.mockResolvedValue({ revisionChanged: false, diff: { filePath: 'docs/guide.md', unifiedDiff, availability: 'Available', isBinary: false } })
    const wrapper = await mountTab()

    const body = section(wrapper, 'docs/guide.md').get('[data-testid="markdown-diff-body"]')
    expect(body.get('a[href*="setup.md"]').attributes('href')).toBe(`https://github.com/acme/shop/blob/${HEAD}/docs/setup.md#install`)
    expect(body.get('img[alt="Flow"]').attributes('src')).toBe(`https://github.com/acme/shop/raw/${HEAD}/docs/images/flow.svg#detail`)
    expect(body.get('img[alt="Old flow"]').attributes('src')).toBe(`https://github.com/acme/shop/raw/${'b'.repeat(40)}/old/images/old.png`)
    const shownAsText = body.findAll('a').filter((link) => ['Outside', 'Encoded'].includes(link.text()))
    expect(shownAsText.map((link) => link.attributes('href'))).toEqual([undefined, undefined])
  })

  it('shows the loading text of a live diff or of a retained diff after the source of the files', async () => {
    const wrapper = await mountTab()
    expect(wrapper.findComponent(diffViewerStub).props('loadingText')).toBe('Loading the diff…')

    useRetained.mockReturnValue({
      files: ref([{ filePath: 'src/auth.ts', revisionKey: 'archive-rev', changeType: 'Modified' }]),
      error: ref(null),
      load: vi.fn().mockResolvedValue(undefined),
      loadFileDiff: vi.fn().mockResolvedValue({ filePath: 'src/auth.ts', unifiedDiff: 'retained diff', availability: 'Available' }),
    })
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'refused', revision: null, files: [] }))
    const fallback = await mountTab()
    expect(fallback.findComponent(diffViewerStub).props('loadingText')).toBe('Loading reviewed diff…')
  })

  it('shows the retained files with the reason when ProPR cannot read the changes live', async () => {
    useRetained.mockReturnValue({
      files: ref([{ filePath: 'src/auth.ts', revisionKey: 'archive-rev', changeType: 'Modified' }]),
      error: ref(null),
      load: vi.fn().mockResolvedValue(undefined),
      loadFileDiff: vi.fn().mockResolvedValue({ filePath: 'src/auth.ts', unifiedDiff: 'retained diff', availability: 'Available' }),
    })
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'noConnection', revision: null, files: [] }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="changes-source-text"]').text()).toBe(
      'ProPR could not read the changes from the provider. This client has no active source control connection for the host of the pull request.'
      + ' The files and diffs below come from the data that ProPR retained for this client.')
    expect(wrapper.find('[data-testid="changes-comparison"]').exists()).toBe(false)
    expect(section(wrapper, 'src/auth.ts').text()).toContain('retained diff')
    expect(section(wrapper, 'src/auth.ts').find('[data-testid="diff-file-provider-link"]').exists()).toBe(false)
  })

  it('reads the changes from the provider again from the retained data and returns to the live files', async () => {
    useRetained.mockReturnValue({
      files: ref([{ filePath: 'src/auth.ts', revisionKey: 'archive-rev', changeType: 'Modified' }]),
      error: ref(null),
      load: vi.fn().mockResolvedValue(undefined),
      loadFileDiff: vi.fn().mockResolvedValue({ filePath: 'src/auth.ts', unifiedDiff: 'retained diff', availability: 'Available' }),
    })
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'throttled', revision: null, files: [] }))
    const wrapper = await mountTab()
    const retry = wrapper.get('[data-testid="changes-retry-live"]')
    expect(retry.text()).toBe('Read the changes from the provider again')

    getFiles.mockRejectedValueOnce(new Error('The provider did not answer.'))
    await retry.trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="changes-retry-live-error"]').text()).toBe('The provider did not answer.')
    expect(wrapper.find('[data-testid="changes-read-error"]').exists()).toBe(false)
    expect(section(wrapper, 'src/auth.ts').text()).toContain('retained diff')

    getFiles.mockResolvedValue(fileList())
    await wrapper.get('[data-testid="changes-retry-live"]').trigger('click')
    await flushPromises()

    expect(wrapper.find('[data-testid="changes-source-notice"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="changes-comparison"]').exists()).toBe(true)
    expect(wrapper.findAll('[data-testid="browser-diff-section"]').map((item) => item.attributes('data-diff-file-path')))
      .toEqual(['src/cart.ts', 'src/legacy.ts', 'src/pricing.ts'])
    expect(section(wrapper, 'src/cart.ts').text()).toContain('diff of src/cart.ts')
  })

  it('shows a notice with a retry when the comments of the pull request could not be loaded', async () => {
    const wrapper = await mountTab(ref(null), { commentsError: 'The provider answered with an error.' })
    const notice = wrapper.get('[data-testid="changes-comments-error"]')
    expect(notice.text()).toContain('The comments of the pull request could not be loaded, so the diffs show no comments. The provider answered with an error.')

    await notice.get('[data-testid="changes-comments-retry"]').trigger('click')
    expect(wrapper.emitted('retry-comments')).toHaveLength(1)

    await wrapper.setProps({ commentsShown: true })
    expect(wrapper.get('[data-testid="changes-comments-error"]').text())
      .toContain('Reading the comments again failed. The diffs show the comments of the last successful read.')
    await wrapper.setProps({ commentsError: '' })
    expect(wrapper.find('[data-testid="changes-comments-error"]').exists()).toBe(false)
  })

  it('gives the reason and the retained empty state when ProPR can neither read live nor retained any diff', async () => {
    useRetained.mockReturnValue({ files: ref([]), error: ref(null), load: vi.fn().mockResolvedValue(undefined), loadFileDiff: vi.fn() })
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'notCovered', revision: null, files: [] }))
    const wrapper = await mountTab()

    expect(wrapper.get('[data-testid="changes-source-text"]').text()).toBe(
      'ProPR could not read the changes from the provider. No crawl configuration, webhook configuration or enabled scope of this client covers the repository.')
    expect(wrapper.get('[data-testid="retained-empty"]').text()).toContain('No retained data for this pull request.')
  })

  it('shows a notice for a requested file that the pull request does not change', async () => {
    const wrapper = await mountTab()

    await wrapper.setProps({ focus: { path: 'src/gone.ts', line: 3, request: 1 } })
    await flushPromises()

    expect(wrapper.get('[data-testid="browser-focus-notice"]').text()).toBe('The pull request does not change src/gone.ts.')
  })

  it('offers the changes since the last review of the user and since each earlier revision', async () => {
    const wrapper = await mountTab(ref(null), {}, { marks: true })
    const selector = wrapper.get<HTMLSelectElement>('[data-testid="changes-comparison"]')

    expect(selector.findAll('option').map((option) => option.text())).toEqual([
      'All changes', 'Since the last ProPR review', 'Since my last review', '1234567 · Apply discount codes',
    ])
    expect(selector.get('[data-testid="changes-revisions"]').attributes('label')).toBe('Since a revision')
    expect(selector.findAll('option')[3]!.attributes('title')).toContain('Alice Example')
    expect(selector.attributes('title')).toBeUndefined()

    getFiles.mockResolvedValue(fileList({ compareTo: MARKED, files: [fileList().files[0]!] }))
    await selector.setValue('myReview')
    await flushPromises()
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, MARKED)
    expect(wrapper.get('[data-testid="changes-review-count"]').text()).toBe('1 / 1 reviewed')

    getFiles.mockResolvedValue(fileList({ compareTo: EARLIER, files: [] }))
    await selector.setValue(`revision:${EARLIER}`)
    await flushPromises()
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, EARLIER)
    expect(selector.element.value).toBe(`revision:${EARLIER}`)
    expect(wrapper.get('[data-testid="retained-empty"]').text()).toContain('No file changed since this revision.')
  })

  it('lists the iterations of an Azure DevOps pull request by their numbers in the selector', async () => {
    getRevisions.mockResolvedValue({
      source: 'live', liveFailure: null, liveFailureMessage: null, revision: fileList().revision, truncated: false,
      revisions: [revisionEntry(HEAD, { iteration: 4 }), revisionEntry(EARLIER, { iteration: 3, title: 'Round the discount' }), revisionEntry(REVIEWED, { iteration: 2 })],
    })
    const wrapper = await mountTab()

    const revisions = wrapper.get('[data-testid="changes-revisions"]').findAll('option').map((option) => option.text())
    expect(revisions).toEqual(['Iteration 3 · Round the discount', 'Iteration 2'])
  })

  it('offers the changes since the last review of the user only after a mark at an earlier commit', async () => {
    getMarks.mockResolvedValue(markList({ lastMarkedHeadSha: null }))
    const wrapper = await mountTab(ref(null), {}, { marks: true })

    const selector = wrapper.get('[data-testid="changes-comparison"]')
    expect(selector.findAll('option')[2]!.attributes('disabled')).toBeDefined()
    expect(selector.attributes('title')).toBe('You have not marked a file as reviewed at an earlier commit of this pull request.')
  })

  it('counts the reviewed files among the shown files and follows the marks of the user', async () => {
    const wrapper = await mountTab(ref(null), {}, { marks: true })
    expect(wrapper.get('[data-testid="changes-review-count"]').text()).toBe('1 / 3 reviewed')
    expect(section(wrapper, 'src/cart.ts').attributes('data-collapsed')).toBe('')
    expect(section(wrapper, 'src/legacy.ts').find('[data-testid="diff-file-outdated"]').exists()).toBe(true)

    await section(wrapper, 'src/pricing.ts').get('[data-testid="review-mark-checkbox"]').trigger('change')
    expect(wrapper.get('[data-testid="changes-review-count"]').text()).toBe('2 / 3 reviewed')
    await shownMarks!.flush()
    expect(setMarks).toHaveBeenCalledWith('client-a', identity, HEAD, [{ path: 'src/pricing.ts', reviewed: true }])
  })

  it('offers a retry when ProPR could not load the marks and keeps the checkboxes disabled until then', async () => {
    getMarks.mockRejectedValueOnce(new Error('ProPR could not load your reviewed marks.'))
    const wrapper = await mountTab(ref(null), {}, { marks: true })

    expect(wrapper.get('[data-testid="changes-marks-error"]').text()).toContain('ProPR could not load your reviewed marks.')
    expect(wrapper.find('[data-testid="changes-review-count"]').exists()).toBe(false)
    expect(section(wrapper, 'src/cart.ts').get('[data-testid="review-mark-checkbox"]').attributes('disabled')).toBeDefined()

    await wrapper.get('[data-testid="changes-marks-retry"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="changes-marks-error"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="changes-review-count"]').text()).toBe('1 / 3 reviewed')
    expect(section(wrapper, 'src/pricing.ts').get('[data-testid="review-mark-checkbox"]').attributes('disabled')).toBeUndefined()
  })

  it('returns the files of a failed save to their stored marks and stores them again on retry', async () => {
    setMarks.mockRejectedValueOnce(new Error('ProPR could not save your reviewed marks.'))
    const wrapper = await mountTab(ref(null), {}, { marks: true })

    await section(wrapper, 'src/pricing.ts').get('[data-testid="review-mark-checkbox"]').trigger('change')
    await shownMarks!.flush()
    await flushPromises()
    expect(wrapper.get('[data-testid="changes-marks-save-error"]').text()).toContain('ProPR could not save your reviewed marks.')
    expect(wrapper.get('[data-testid="changes-review-count"]').text()).toBe('1 / 3 reviewed')

    await wrapper.get('[data-testid="changes-marks-save-retry"]').trigger('click')
    await shownMarks!.flush()
    await flushPromises()
    expect(setMarks).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="changes-marks-save-error"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="changes-review-count"]').text()).toBe('2 / 3 reviewed')
  })

  it('gives the reason when ProPR could not compare marks of files that show as changed since the review', async () => {
    getMarks.mockResolvedValue(markList({ liveFailure: 'failed', liveFailureMessage: 'GitHub answered 502.' }))
    const wrapper = await mountTab(ref(null), {}, { marks: true })

    expect(wrapper.get('[data-testid="changes-marks-compare-error"]').text()).toContain('GitHub answered 502.')
  })

  it('shows no marks and no counter for the retained files', async () => {
    useRetained.mockReturnValue({
      files: ref([{ filePath: 'src/cart.ts', revisionKey: 'archive-rev', changeType: 'Modified' }]),
      error: ref(null),
      load: vi.fn().mockResolvedValue(undefined),
      loadFileDiff: vi.fn().mockResolvedValue({ filePath: 'src/cart.ts', unifiedDiff: 'retained diff', availability: 'Available' }),
    })
    getFiles.mockResolvedValue(fileList({ source: 'unavailable', liveFailure: 'noConnection', revision: null, files: [] }))
    const wrapper = await mountTab(ref(null), {}, { marks: true })

    expect(getMarks).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="review-mark-checkbox"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="changes-review-count"]').exists()).toBe(false)
    expect(section(wrapper, 'src/cart.ts').attributes('data-collapsed')).toBeUndefined()
  })

  describe('comments on lines', () => {
    // Hosts the comments in a component, so their watchers and their unmount hook run as in the PR view.
    async function commentsOf(canComment = true, refusal: { code: string; message: string } | null = null): Promise<UsePullRequestComments> {
      getAccess.mockResolvedValue({
        canComment, code: canComment ? null : 'comment_role', message: canComment ? null : 'Viewers cannot comment.', provider: 'github',
        token: canComment ? { credentialId: 'c1', displayName: 'GitHub work', accountLogin: 'alice' } : null, statuses: [], statusNote: null,
        ...refusal,
      })
      let comments!: UsePullRequestComments
      mounted.push(mount(defineComponent({
        setup() {
          comments = usePullRequestComments({
            target: () => ({ clientId: 'client-a', identity }), enabled: () => true, conversation: () => null, onWritten: () => {},
          })
          return () => null
        },
      })))
      await flushPromises()
      return comments
    }

    function lineComments(wrapper: VueWrapper): BrowserLineComments | null {
      return wrapper.findComponent(RetainedBrowserTab).props('lineComments') as BrowserLineComments | null
    }

    const cart = { filePath: 'src/cart.ts', revisionKey: 'rev-1', changeType: 'Modified' }

    it('takes comments on lines in all changes', async () => {
      const wrapper = await mountTab(ref(null), { comments: await commentsOf(), liveConversation: true })

      expect(lineComments(wrapper)?.enabled(cart)).toBe(true)
      expect(wrapper.find('[data-testid="changes-line-comments-hint"]').exists()).toBe(false)
    })

    it('points from a comparison to all changes for comments on lines', async () => {
      const wrapper = await mountTab(ref(null), { comments: await commentsOf(), liveConversation: true })
      getFiles.mockResolvedValue(fileList({ compareTo: REVIEWED }))
      await wrapper.get('[data-testid="changes-comparison"]').setValue('lastReview')
      await flushPromises()

      expect(wrapper.get('[data-testid="changes-line-comments-hint"]').text()).toBe('Switch to All changes to comment on lines.')
      expect(lineComments(wrapper)?.enabled(cart)).toBe(false)

      getFiles.mockResolvedValue(fileList())
      await wrapper.get('[data-testid="changes-line-comments-all"]').trigger('click')
      await flushPromises()
      expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, null)
      expect(wrapper.find('[data-testid="changes-line-comments-hint"]').exists()).toBe(false)
      expect(lineComments(wrapper)?.enabled(cart)).toBe(true)
    })

    it('offers no comments on lines to a user who cannot comment', async () => {
      const wrapper = await mountTab(ref(null), { comments: await commentsOf(false), liveConversation: true })

      expect(lineComments(wrapper)?.enabled(cart)).toBe(false)
      expect(wrapper.find('[data-testid="changes-line-comments-hint"]').exists()).toBe(false)
    })

    it('offers no comments on lines without a license for pull request actions, and shows no message about it', async () => {
      const message = "This installation's license does not cover pull request actions. A license that includes them is required."
      const comments = await commentsOf(false, { code: 'unlicensed', message })
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true }, { inlineThreads: true })

      expect(lineComments(wrapper)?.enabled(cart)).toBe(false)
      expect(wrapper.findComponent({ name: 'JobProtocolDiffViewer' }).props()).toMatchObject({ lineComments: false })
      expect(wrapper.find('[data-testid="changes-line-comments-hint"]').exists()).toBe(false)
      expect(wrapper.text()).not.toContain(message)
    })

    it('holds the draft of a line composer for the file of its line until the text is posted or removed', async () => {
      const comments = await commentsOf()
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true })
      const lines = lineComments(wrapper)!

      lines.open(cart, {
        side: 'new', line: 39, oldLine: null, text: 'const a = 1', startLine: null, startColumn: null, endColumn: null,
        quote: null, quoteNote: null, selectedLines: 0,
      })
      expect(lines.composer()).toMatchObject({ path: 'src/cart.ts', side: 'new', line: 39, revisionKey: 'rev-1', placed: true })
      expect(lines.holdsDraft('src/cart.ts')).toBe(false)
      comments.setDraft('Check this.')
      expect(lines.holdsDraft('src/cart.ts')).toBe(true)
      expect(lines.holdsDraft('src/legacy.ts')).toBe(false)
    })

    const line39 = {
      side: 'new' as const, line: 39, oldLine: null, text: 'const a = 1', startLine: null, startColumn: null, endColumn: null,
      quote: null, quoteNote: null, selectedLines: 0,
    }
    const refusal = (code: string, message: string) => ({ written: false, code, message, retryAfterSeconds: null, providerStatus: null })

    it('keeps the draft of a line whose file new commits removed above the file list and moves it to the next line without a question', async () => {
      const comments = await commentsOf()
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true })
      const lines = lineComments(wrapper)!
      lines.open(cart, line39)
      comments.setDraft('Check this.')

      getFiles.mockResolvedValue(fileList({
        revision: { key: 'rev-2', headSha: 'f'.repeat(40), baseSha: 'b'.repeat(40), iteration: null },
        files: [{ filePath: 'src/legacy.ts', originalPath: null, changeType: 'Deleted', revisionKey: 'rev-2', additions: 0, deletions: 3 }],
      }))
      await (wrapper.props('changes') as UsePullRequestChanges).loadNewCommits()
      await flushPromises()

      expect(comments.composer.value?.line).toMatchObject({ path: 'src/cart.ts', revisionKey: 'rev-2', placed: false })
      const above = wrapper.get('[data-testid="line-composer-outside-files"]')
      expect(above.get('[data-testid="line-composer-outside-files-path"]').text()).toBe('src/cart.ts is not part of the shown changes.')
      expect((above.get('[data-testid="comment-composer-text"]').element as HTMLTextAreaElement).value).toBe('Check this.')
      expect(above.get('[data-testid="comment-composer-notice"]').text()).toBe('The line is no longer part of the diff. Choose a line and post again.')
      expect(above.get('[data-testid="comment-composer-submit"]').attributes('disabled')).toBeDefined()

      lines.open({ filePath: 'src/legacy.ts', revisionKey: 'rev-2', changeType: 'Deleted' }, { ...line39, side: 'old', line: 2, text: 'const legacy = 1' })
      expect(comments.discardQuestion.value).toBe(false)
      expect(comments.composer.value?.line).toMatchObject({ path: 'src/legacy.ts', side: 'old', line: 2, revisionKey: 'rev-2', placed: true })
      expect(comments.draft.value).toBe('Check this.')
    })

    it('reads the file list and the diff of the file again after the provider refused the line', async () => {
      const comments = await commentsOf()
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true })
      lineComments(wrapper)!.open(cart, line39)
      comments.setDraft('Check this.')
      post.mockResolvedValue(refusal('line_outside_diff', 'Line 39 is not part of the diff of src/cart.ts.'))
      await comments.submit()
      const reloadDiff = vi.fn()
      const composer = mount(PullRequestLineComposer, { props: { comments, changes: wrapper.props('changes') as UsePullRequestChanges, reloadDiff } })
      mounted.push(composer)
      const reads = getFiles.mock.calls.length

      await composer.get('[data-testid="line-composer-reload"]').trigger('click')
      await flushPromises()

      expect(getFiles).toHaveBeenCalledTimes(reads + 1)
      expect(reloadDiff).toHaveBeenCalledWith('src/cart.ts')
    })

    it('previews a comment on selected code with the quote that ProPR posts below the text', async () => {
      const comments = await commentsOf()
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true })
      lineComments(wrapper)!.open(cart, { ...line39, startColumn: 7, endColumn: 12, quote: 'a = 1', selectedLines: 1 })
      comments.setDraft('Use a **constant**.')
      const composer = mount(PullRequestLineComposer, { props: { comments, changes: wrapper.props('changes') as UsePullRequestChanges } })
      mounted.push(composer)

      await composer.get('[data-testid="comment-composer-preview-mode"]').trigger('click')

      const preview = composer.get('[data-testid="comment-composer-preview"]')
      expect(preview.find('strong').text()).toBe('constant')
      expect(preview.find('blockquote pre').text()).toBe('a = 1')
    })

    it('shows the notices about new commits and about a line that left the diff in the warning colour', async () => {
      const comments = await commentsOf()
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true })
      lineComments(wrapper)!.open(cart, line39)
      comments.setDraft('Check this.')
      post.mockResolvedValue({ ...refusal('revision_changed', 'The pull request has a new revision.'), revision: 'rev-2' })
      await comments.submit()
      const composer = mount(PullRequestLineComposer, { props: { comments, changes: wrapper.props('changes') as UsePullRequestChanges } })
      mounted.push(composer)

      const notice = () => composer.get('[data-testid="comment-composer-notice"]')
      expect(notice().text()).toContain('The pull request has new commits.')
      expect(notice().classes()).toContain('comment-composer-notice--notice')

      comments.placeLine('rev-2', false)
      await flushPromises()
      expect(notice().text()).toBe('The line is no longer part of the diff. Choose a line and post again.')
      expect(notice().classes()).toContain('comment-composer-notice--notice')
    })
  })

  describe('own comments on inline threads', () => {
    const conversation = (body = 'Intended: the last code wins.'): PullRequestViewConversation => ({
      source: 'live',
      readAt: null,
      liveFailure: null,
      threads: [{
        threadId: 'file:src/cart.ts:40:9003', kind: 'file', filePath: 'src/cart.ts', line: 40, status: 'Active', updatedAt: null, reviewState: null,
        comments: [
          {
            commentId: '9003', authorIdentity: 'bob', authorDisplayName: 'Bob Example', isAiAuthored: false, isSystem: false,
            publishedAt: '2026-12-04T09:00:00Z', editedAt: null, body: 'An unknown code removes the discount.', originatingJobId: null,
          },
          {
            commentId: '9004', authorIdentity: 'alice', authorDisplayName: 'Alice Example', isAiAuthored: false, isSystem: false,
            publishedAt: '2026-12-04T09:10:00Z', editedAt: null, body, originatingJobId: null,
          },
        ],
      }],
    })

    // Hosts the comments as the PR view does: the Changes tab shows the conversation with the edits and deletions that
    // wait for the provider.
    async function mountWithComments(canComment = true) {
      getAccess.mockResolvedValue({
        canComment, code: canComment ? null : 'comment_role', message: canComment ? null : 'Viewers cannot comment.', provider: 'github',
        token: canComment ? { credentialId: 'c1', displayName: 'GitHub work', accountLogin: 'alice' } : null, statuses: [], statusNote: null,
        editableThreadKinds: ['general', 'file', 'reviewSummary'], deletableThreadKinds: ['general', 'file'],
      })
      const shown = ref(conversation())
      let comments!: UsePullRequestComments
      mounted.push(mount(defineComponent({
        setup() {
          comments = usePullRequestComments({
            target: () => ({ clientId: 'client-a', identity }), enabled: () => true, conversation: () => shown.value, onWritten: () => {},
          })
          return () => null
        },
      })))
      await flushPromises()
      const wrapper = await mountTab(ref(null), { comments, liveConversation: true }, {
        conversation: () => comments.shownConversation.value,
        inlineThreads: true,
      })
      return { wrapper, comments, shown }
    }

    const inline = (wrapper: VueWrapper) => section(wrapper, 'src/cart.ts').get('[data-testid="inline-thread"][data-thread-id="file:src/cart.ts:40:9003"]')
    const ownComment = (wrapper: VueWrapper) => inline(wrapper).findAll('.retained-inline-comment')[1]!

    it('offers Edit and Delete on the comment of the user only and edits it in place', async () => {
      editOwn.mockResolvedValue({ written: true, commentId: '9004', threadKey: 'file:src/cart.ts:40:9003' })
      const { wrapper, shown } = await mountWithComments()

      expect(inline(wrapper).findAll('.retained-inline-comment')[0]!.find('[data-testid="own-comment-actions"]').exists()).toBe(false)
      expect(ownComment(wrapper).get('[data-testid="retained-comment-own"]').text()).toBe('You')
      await ownComment(wrapper).get('[data-testid="own-comment-edit"]').trigger('click')

      const editor = ownComment(wrapper).get('[data-testid="comment-composer"]')
      expect(editor.attributes('aria-label')).toBe('Edit your comment')
      expect((editor.get('textarea').element as HTMLTextAreaElement).value).toBe('Intended: the last code wins.')
      expect(ownComment(wrapper).find('.retained-inline-comment-body').exists()).toBe(false)
      await editor.get('textarea').setValue('Intended: the last code entered wins.')
      await editor.trigger('keydown', { key: 'Enter', ctrlKey: true })
      await flushPromises()

      expect(editOwn).toHaveBeenCalledWith('client-a', identity, 'file:src/cart.ts:40:9003', '9004', 'Intended: the last code entered wins.')
      expect(ownComment(wrapper).find('[data-testid="comment-composer"]').exists()).toBe(false)
      expect(ownComment(wrapper).get('.retained-inline-comment-body').text()).toBe('Intended: the last code entered wins.')
      expect(ownComment(wrapper).get('[data-testid="own-comment-pending"]').text()).toBe('Saved, waiting for GitHub')

      shown.value = conversation('Intended: the last code entered wins.')
      await flushPromises()
      expect(ownComment(wrapper).find('[data-testid="own-comment-pending"]').exists()).toBe(false)
      expect(ownComment(wrapper).find('[data-testid="own-comment-edit"]').exists()).toBe(true)
    })

    it('deletes the comment of the user after the question and leaves it out of the inline thread', async () => {
      deleteOwn.mockResolvedValue({ written: true, commentId: '9004', threadKey: 'file:src/cart.ts:40:9003' })
      const { wrapper } = await mountWithComments()

      await ownComment(wrapper).get('[data-testid="own-comment-delete"]').trigger('click')
      const dialog = wrapper.get('.confirm-dialog')
      expect(dialog.text()).toContain('Delete your comment on GitHub? The comment cannot be restored.')
      await dialog.findAll('button').find((button) => button.text() === 'Delete')!.trigger('click')
      await flushPromises()

      expect(deleteOwn).toHaveBeenCalledWith('client-a', identity, 'file:src/cart.ts:40:9003', '9004')
      expect(inline(wrapper).findAll('.retained-inline-comment')).toHaveLength(1)
      expect(inline(wrapper).text()).not.toContain('Intended: the last code wins.')
    })

    it('offers no Edit and no Delete to a user who cannot comment', async () => {
      const { wrapper } = await mountWithComments(false)

      expect(inline(wrapper).findAll('.retained-inline-comment')).toHaveLength(2)
      expect(wrapper.find('[data-testid="own-comment-actions"]').exists()).toBe(false)
    })
  })
})
