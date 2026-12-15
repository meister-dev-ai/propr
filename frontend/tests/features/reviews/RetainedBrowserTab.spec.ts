// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, nextTick, shallowRef } from 'vue'
import RetainedBrowserTab from '@/features/reviews/components/RetainedBrowserTab.vue'
import type { RetainedPrIdentity } from '@/features/reviews/composables/useRetainedPrData'
import { browserDataSources } from '../../support/browserDataSources'

// The mock answers the requests of the retained data. The live source asks it as well and receives its answers in the
// form of the PR view, so every test below runs against the retained data and against the live changes.
const getMock = vi.fn()
const sources = browserDataSources(getMock)

vi.mock('@/services/api', () => ({
  createAdminClient: () => ({ GET: (path: string, options: Parameters<typeof sources.dispatch>[1]) => sources.dispatch(path, options) }),
  getApiErrorMessage: (error: unknown, fallback: string) => {
    if (error instanceof Error) return error.message
    if (error && typeof error === 'object') {
      const apiError = error as { message?: string }
      return apiError.message ?? fallback
    }
    return fallback
  },
}))

const identity: RetainedPrIdentity = {
  clientId: 'client-1',
  repositoryId: 'repo-a',
  pullRequestId: 42,
}

function okResponse<T>(data: T) {
  return { data, error: undefined, response: { ok: true, status: 200 } }
}

const diffViewerStub = {
  name: 'JobProtocolDiffViewer',
  props: ['fileResultId', 'diff', 'loading', 'diffError', 'onRetry', 'layout', 'wrap'],
  template: '<div data-testid="diff-viewer-stub" :data-loading="loading">{{ diff?.unifiedDiff }}</div>',
}

/** Serves the given files, no threads, and a diff whose text names the requested file and revision. */
function arrangeFiles(files: { filePath: string; revisionKey?: string }[]) {
  getMock.mockImplementation((path: string, options: { params: { query: { filePath?: string; revisionKey?: string } } }) => {
    if (path.endsWith('/threads')) return Promise.resolve(okResponse([]))
    if (path.endsWith('/files')) return Promise.resolve(okResponse(files))
    const { filePath, revisionKey } = options.params.query
    return Promise.resolve(okResponse({ filePath, unifiedDiff: `diff of ${filePath}${revisionKey ? ' at ' + revisionKey : ''}` }))
  })
}

function diffRequests(): string[] {
  return getMock.mock.calls
    .filter(([path]) => typeof path === 'string' && path.endsWith('/file-diff'))
    .map(([, options]) => (options as { params: { query: { filePath: string } } }).params.query.filePath)
}

/**
 * Replaces IntersectionObserver. Like the browser, the stand-in reports the current state when it starts to observe
 * an element and ignores a second observe call for an element it already observes. {@link report} moves the end of
 * the diff pane into or out of reach.
 */
function stubIntersectionObserver() {
  let near = false
  const callbacks = new Set<IntersectionObserverCallback>()
  const notify = (callback: IntersectionObserverCallback) =>
    callback([{ isIntersecting: near } as IntersectionObserverEntry], {} as IntersectionObserver)
  vi.stubGlobal('IntersectionObserver', class {
    private readonly callback: IntersectionObserverCallback
    private readonly observed = new Set<Element>()
    constructor(callback: IntersectionObserverCallback) {
      this.callback = callback
      callbacks.add(callback)
    }
    observe(element: Element) {
      if (this.observed.has(element)) return
      this.observed.add(element)
      queueMicrotask(() => { if (this.observed.has(element)) notify(this.callback) })
    }
    unobserve(element: Element) { this.observed.delete(element) }
    disconnect() {
      this.observed.clear()
      callbacks.delete(this.callback)
    }
  })
  return {
    report(isIntersecting: boolean) {
      near = isIntersecting
      callbacks.forEach(notify)
    },
  }
}

function shownDiffs(wrapper: ReturnType<typeof mount>): string[] {
  return wrapper.findAll('[data-testid="diff-viewer-stub"]').map(stub => stub.text())
}

describe.each(sources.all)('RetainedBrowserTab with the $name', (source) => {
  async function mountWithLoadedData() {
    const retained = source.create(identity)
    await retained.load()
    return mount(RetainedBrowserTab, {
      props: { retained, clientId: identity.clientId },
      global: { stubs: { JobProtocolDiffViewer: diffViewerStub } },
    })
  }

  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders the empty notice when retention returns nothing', async () => {
    getMock.mockResolvedValue(okResponse([]))

    const wrapper = await mountWithLoadedData()

    expect(wrapper.find('[data-testid="retained-empty"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="retained-error"]').exists()).toBe(false)
  })

  // A failed read of the archive leaves the tab with the error and a retry, which reads the archive again.
  it('reads the archive again from the retry after a failed read', async () => {
    getMock.mockResolvedValue({ data: undefined, error: { message: 'The archive is unavailable.' }, response: { ok: false, status: 503 } })
    const wrapper = await mountWithLoadedData()
    expect(wrapper.get('[data-testid="retained-error"]').text()).toContain('The archive is unavailable.')

    getMock.mockReset()
    getMock.mockResolvedValue(okResponse([]))
    await wrapper.get('[data-testid="retained-retry"]').trigger('click')
    await flushPromises()

    expect(getMock).toHaveBeenCalledWith('/clients/{clientId}/review-archive/pull-requests/files', expect.anything())
    expect(wrapper.find('[data-testid="retained-error"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retained-empty"]').exists()).toBe(true)
  })

  it('shows the diffs of all matching files in tree order without a selection', async () => {
    getMock.mockImplementation((path: string, options: { params: { query: { filePath?: string } } }) => {
      if (path.endsWith('/threads')) {
        return Promise.resolve(
          okResponse([{ threadId: 't1', filePath: 'src/foo.ts', line: 5, status: 'Active', comments: [{ body: 'note', isAiAuthored: true }] }]),
        )
      }
      if (path.endsWith('/files')) {
        return Promise.resolve(okResponse([
          { filePath: 'src/foo.ts', changeType: 'Modified', isBinary: false, revisionKey: 'rev-1' },
          { filePath: 'README.md', changeType: 'Modified', isBinary: false, revisionKey: 'rev-1' },
          { filePath: 'docs/guide.md', changeType: 'Added', isBinary: false, revisionKey: 'rev-1' },
        ]))
      }
      return Promise.resolve(okResponse({ filePath: options.params.query.filePath, unifiedDiff: `@@ ${options.params.query.filePath} @@`, isBinary: false }))
    })

    const wrapper = await mountWithLoadedData()
    await flushPromises()

    // Folders come before files at each level, as in the file tree.
    expect(wrapper.findAll('[data-testid="browser-diff-section"]').map(section => section.attributes('data-diff-file-path')))
      .toEqual(['docs/guide.md', 'src/foo.ts', 'README.md'])
    expect(shownDiffs(wrapper)).toEqual(['@@ docs/guide.md @@', '@@ src/foo.ts @@', '@@ README.md @@'])
    expect(diffRequests().sort()).toEqual(['README.md', 'docs/guide.md', 'src/foo.ts'])
    expect(wrapper.get('[data-testid="browser-scope-count"]').text()).toBe('3 files')
    expect(wrapper.find('[data-testid="browser-show-all"]').exists()).toBe(false)
  })

  it('shows only the selected file and returns to all files from the scope bar', async () => {
    arrangeFiles([{ filePath: 'src/Auth.ts' }, { filePath: 'src/Cache.ts' }])
    const wrapper = await mountWithLoadedData()
    await flushPromises()

    await wrapper.get('[data-file-path="src/Cache.ts"]').trigger('click')
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Cache.ts'])
    expect(wrapper.get('[data-testid="browser-scope-path"]').text()).toBe('src/Cache.ts')
    expect(wrapper.get('[data-testid="retained-file-item"][data-file-path="src/Cache.ts"]').attributes('aria-pressed')).toBe('true')

    await wrapper.get('[data-testid="browser-show-all"]').trigger('click')
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Auth.ts', 'diff of src/Cache.ts'])
    // Each diff is requested once, however often the scope changes.
    expect(diffRequests()).toHaveLength(2)
  })

  it('shows the diffs of all files in a selected folder, including its subfolders', async () => {
    arrangeFiles([{ filePath: 'src/auth/Token.ts' }, { filePath: 'src/Main.ts' }, { filePath: 'docs/guide.md' }, { filePath: 'srcx/Other.ts' }])
    const wrapper = await mountWithLoadedData()
    await flushPromises()

    await wrapper.get('[data-testid="retained-file-folder"][data-folder-path="src"]').trigger('click')

    expect(shownDiffs(wrapper)).toEqual(['diff of src/auth/Token.ts', 'diff of src/Main.ts'])
    expect(wrapper.get('[data-testid="browser-scope-path"]').text()).toBe('src')
    expect(wrapper.get('[data-testid="browser-scope-count"]').text()).toBe('2 files')
  })

  it('counts a file in a folder when its path repeats a separator', async () => {
    arrangeFiles([{ filePath: 'src//auth/a.ts' }, { filePath: 'src/other.ts' }])
    const wrapper = await mountWithLoadedData()
    await flushPromises()

    await wrapper.get('[data-testid="retained-file-folder"][data-folder-path="src/auth"]').trigger('click')
    await flushPromises()

    expect(shownDiffs(wrapper)).toEqual(['diff of src//auth/a.ts'])
    wrapper.unmount()
  })

  it('shows the file of a focus request and shows it again on the next request', async () => {
    arrangeFiles([{ filePath: 'src/Auth.ts' }, { filePath: 'src/Cache.ts' }])
    const retained = source.create(identity)
    await retained.load()
    const wrapper = mount(RetainedBrowserTab, {
      props: { retained, clientId: identity.clientId, focus: { path: 'src/Cache.ts', line: 12, request: 1 } },
      global: { stubs: { JobProtocolDiffViewer: diffViewerStub } },
    })
    await flushPromises()
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Cache.ts'])

    await wrapper.get('[data-testid="browser-show-all"]').trigger('click')
    expect(shownDiffs(wrapper)).toHaveLength(2)
    await wrapper.setProps({ focus: { path: 'src/Cache.ts', line: 12, request: 2 } })
    await flushPromises()
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Cache.ts'])
    expect(wrapper.find('[data-testid="browser-focus-notice"]').exists()).toBe(false)
  })

  it('shows a notice when ProPR retained no diff of the requested file until the user selects a file', async () => {
    arrangeFiles([{ filePath: 'src/Auth.ts' }])
    const retained = source.create(identity)
    await retained.load()
    const wrapper = mount(RetainedBrowserTab, {
      props: { retained, clientId: identity.clientId, focus: { path: 'src/Gone.ts', line: 3, request: 1 } },
      global: { stubs: { JobProtocolDiffViewer: diffViewerStub } },
    })
    await flushPromises()

    expect(wrapper.get('[data-testid="browser-focus-notice"]').text()).toBe('ProPR retained no diff of src/Gone.ts for this pull request.')
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Auth.ts'])

    await wrapper.get('[data-file-path="src/Auth.ts"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="browser-focus-notice"]').exists()).toBe(false)
  })

  it('selects a file from the header of its diff', async () => {
    arrangeFiles([{ filePath: 'a.ts' }, { filePath: 'b.ts' }])
    const wrapper = await mountWithLoadedData()
    await flushPromises()

    await wrapper.findAll('[data-testid="diff-file-path"]')[1]!.trigger('click')

    expect(shownDiffs(wrapper)).toEqual(['diff of b.ts'])
  })

  it('keeps the selected file while it matches the filters', async () => {
    arrangeFiles([{ filePath: 'src/Auth.ts' }, { filePath: 'src/Cache.ts' }])
    const wrapper = await mountWithLoadedData()
    await wrapper.get('[data-file-path="src/Auth.ts"]').trigger('click')
    await flushPromises()
    await wrapper.get('input[aria-label="Search files"]').setValue('AUTH')
    expect(wrapper.findAll('[data-testid="retained-file-item"]')).toHaveLength(1)
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Auth.ts'])
    await wrapper.get('[data-testid="browser-clear-filters"]').trigger('click')
    expect(wrapper.findAll('[data-testid="retained-file-item"]')).toHaveLength(2)
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Auth.ts'])
  })

  it('returns to all matching files when the filters exclude the selected file', async () => {
    arrangeFiles([{ filePath: 'src/Auth.ts' }, { filePath: 'src/Cache.ts' }])
    const wrapper = await mountWithLoadedData()
    await wrapper.get('[data-file-path="src/Auth.ts"]').trigger('click')
    await flushPromises()

    await wrapper.get('input[aria-label="Search files"]').setValue('CACHE')
    await flushPromises()

    expect(wrapper.find('[data-testid="browser-show-all"]').exists()).toBe(false)
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Cache.ts'])
    expect(wrapper.findAll('.retained-file-item--active')).toHaveLength(0)
    await wrapper.get('[data-testid="browser-clear-filters"]').trigger('click')
    expect(shownDiffs(wrapper)).toEqual(['diff of src/Auth.ts', 'diff of src/Cache.ts'])
  })

  it.each([false, true])('shows the newer revision when it replaces a retained file (earlier response pending: %s)', async pending => {
    let resolveEarlier!: (value: ReturnType<typeof okResponse>) => void
    getMock.mockImplementation((path: string, options: { params: { query: { revisionKey?: string } } }) => {
      if (path.endsWith('/threads')) return Promise.resolve(okResponse([]))
      if (path.endsWith('/files')) return Promise.resolve(okResponse([{ filePath: 'src/Auth.ts', revisionKey: 'rev-1' }]))
      if (options.params.query.revisionKey === 'rev-2') return Promise.resolve(okResponse({ filePath: 'src/Auth.ts', unifiedDiff: 'current diff' }))
      return new Promise(resolve => { resolveEarlier = resolve })
    })
    const wrapper = await mountWithLoadedData()
    await flushPromises()
    if (!pending) {
      resolveEarlier(okResponse({ filePath: 'src/Auth.ts', unifiedDiff: 'earlier diff' }))
      await flushPromises()
    }
    const shownBeforeTheNewRevision = shownDiffs(wrapper)

    wrapper.props('retained').files.value = [{ filePath: 'src/Auth.ts', revisionKey: 'rev-2' }]
    await flushPromises()
    if (pending) {
      resolveEarlier(okResponse({ filePath: 'src/Auth.ts', unifiedDiff: 'earlier diff' }))
      await flushPromises()
    }

    expect(shownBeforeTheNewRevision.includes('earlier diff')).toBe(!pending)
    expect(shownDiffs(wrapper)).toEqual(['current diff'])
    wrapper.unmount()
  })

  it('ignores a diff response that arrives after the retained data was replaced', async () => {
    let resolveFirst!: (value: ReturnType<typeof okResponse>) => void
    getMock.mockImplementation((path: string) => {
      if (path.endsWith('/threads')) return Promise.resolve(okResponse([]))
      if (path.endsWith('/files')) return Promise.resolve(okResponse([{ filePath: 'src/Auth.ts' }]))
      return new Promise(resolve => { resolveFirst = resolve })
    })
    // The PR review view keeps the retained data in a shallow ref and replaces it when the pull request changes.
    const first = source.create(identity)
    await first.load()
    const current = shallowRef(first)
    const Host = defineComponent({
      setup: () => () => h(RetainedBrowserTab, { retained: current.value, clientId: identity.clientId }),
    })
    const wrapper = mount(Host, { global: { stubs: { JobProtocolDiffViewer: diffViewerStub } } })
    await flushPromises()
    const pendingFirst = resolveFirst

    arrangeFiles([{ filePath: 'src/Auth.ts' }])
    const replacement = source.create({ ...identity, pullRequestId: 43 })
    await replacement.load()
    current.value = replacement
    await flushPromises()
    pendingFirst(okResponse({ filePath: 'src/Auth.ts', unifiedDiff: 'diff of the earlier pull request' }))
    await flushPromises()

    expect(shownDiffs(wrapper)).toEqual(['diff of src/Auth.ts'])
    wrapper.unmount()
  })

  it('adds file diffs in batches when the reader reaches the end of the diff pane', async () => {
    const observer = stubIntersectionObserver()
    try {
      arrangeFiles(Array.from({ length: 25 }, (_, index) => ({ filePath: `src/file-${String(index).padStart(2, '0')}.ts` })))
      const wrapper = await mountWithLoadedData()
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(10)
      expect(diffRequests()).toHaveLength(10)
      expect(wrapper.get('[data-testid="browser-diff-more"]').text()).toContain('Showing 10 of 25 files.')

      observer.report(true)
      await nextTick()
      // The ten added diffs push the end of the pane out of reach.
      observer.report(false)
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(20)

      await wrapper.get('[data-testid="browser-show-more"]').trigger('click')
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(25)
      expect(wrapper.find('[data-testid="browser-diff-more"]').exists()).toBe(false)
      expect(diffRequests()).toHaveLength(25)
      wrapper.unmount()
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('waits for the rendered diffs to load before it adds the next batch', async () => {
    const observer = stubIntersectionObserver()
    const resolvers: (() => void)[] = []
    getMock.mockImplementation((path: string, options: { params: { query: { filePath?: string } } }) => {
      if (path.endsWith('/threads')) return Promise.resolve(okResponse([]))
      if (path.endsWith('/files')) return Promise.resolve(okResponse(Array.from({ length: 15 }, (_, index) => ({ filePath: `f${String(index).padStart(2, '0')}.ts` }))))
      return new Promise(resolve => { resolvers.push(() => resolve(okResponse({ filePath: options.params.query.filePath, unifiedDiff: 'diff' }))) })
    })
    try {
      const wrapper = await mountWithLoadedData()
      await flushPromises()
      observer.report(true)
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(10)

      resolvers.forEach(resolve => resolve())
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(15)
      wrapper.unmount()
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('keeps adding batches of loaded diffs while the end of the diff pane stays in reach', async () => {
    const observer = stubIntersectionObserver()
    try {
      arrangeFiles(Array.from({ length: 30 }, (_, index) => ({ filePath: `src/file-${String(index).padStart(2, '0')}.ts` })))
      const wrapper = await mountWithLoadedData()
      observer.report(true)
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(30)

      // Returning to all files starts again with one batch, and its diffs are already loaded.
      await wrapper.findAll('[data-testid="diff-file-path"]')[0].trigger('click')
      await flushPromises()
      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(1)
      await wrapper.get('[data-testid="browser-show-all"]').trigger('click')
      await flushPromises()

      expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(30)
      expect(diffRequests()).toHaveLength(30)
      wrapper.unmount()
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('hides and shows the file tree and keeps the choice', async () => {
    arrangeFiles([{ filePath: 'a.ts' }])
    const wrapper = await mountWithLoadedData()
    const toggle = wrapper.get('[data-testid="browser-tree-toggle"]')
    expect(toggle.attributes('aria-expanded')).toBe('true')

    await toggle.trigger('click')

    expect(wrapper.get('#browser-file-pane').attributes('style')).toContain('display: none')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(toggle.attributes('aria-label')).toBe('Show file tree')
    expect(localStorage.getItem('propr.prReviewBrowser.fileTreeCollapsed')).toBe('true')
    wrapper.unmount()

    const reopened = await mountWithLoadedData()
    expect(reopened.get('#browser-file-pane').attributes('style')).toContain('display: none')
    await reopened.get('[data-testid="browser-tree-toggle"]').trigger('click')
    expect(reopened.get('#browser-file-pane').attributes('style') ?? '').not.toContain('display: none')
    reopened.unmount()
  })

  it('resizes the file tree from the keyboard within its limits and keeps the width', async () => {
    arrangeFiles([{ filePath: 'a.ts' }])
    const wrapper = await mountWithLoadedData()
    const splitter = wrapper.get('[data-testid="browser-splitter"]')
    expect(splitter.attributes('aria-valuenow')).toBe('320')

    await splitter.trigger('keydown', { key: 'ArrowRight' })
    expect(splitter.attributes('aria-valuenow')).toBe('336')
    await splitter.trigger('keydown', { key: 'ArrowLeft', shiftKey: true })
    expect(splitter.attributes('aria-valuenow')).toBe('272')
    await splitter.trigger('keydown', { key: 'Home' })
    expect(splitter.attributes('aria-valuenow')).toBe('180')
    expect(localStorage.getItem('propr.prReviewBrowser.fileTreeWidth')).toBe('180')
    wrapper.unmount()

    const reopened = await mountWithLoadedData()
    expect(reopened.get('[data-testid="browser-splitter"]').attributes('aria-valuenow')).toBe('180')
    expect(reopened.get('.retained-archive-grid').attributes('style')).toContain('--browser-tree-width: 180px')
    reopened.unmount()
  })

  it('resizes the file tree from its width on the screen when the stored width is wider', async () => {
    localStorage.setItem('propr.prReviewBrowser.fileTreeWidth', '2000')
    arrangeFiles([{ filePath: 'a.ts' }])
    const wrapper = await mountWithLoadedData()
    // The grid shows the tree at no more than 60 % of its width of 1000 pixels.
    Object.defineProperty(wrapper.get('.retained-archive-grid').element, 'clientWidth', { configurable: true, value: 1000 })
    const splitter = wrapper.get('[data-testid="browser-splitter"]')

    await splitter.trigger('keydown', { key: 'ArrowLeft' })
    expect(splitter.attributes('aria-valuenow')).toBe('584')

    localStorage.setItem('propr.prReviewBrowser.fileTreeWidth', '2000')
    wrapper.unmount()
    const dragged = await mountWithLoadedData()
    Object.defineProperty(dragged.get('.retained-archive-grid').element, 'clientWidth', { configurable: true, value: 1000 })
    const draggedSplitter = dragged.get('[data-testid="browser-splitter"]')
    // jsdom has no PointerEvent, so the drag is made of mouse events that carry a pointer id.
    const pointer = (type: string, clientX: number) => {
      const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX })
      Object.defineProperty(event, 'pointerId', { value: 1 })
      draggedSplitter.element.dispatchEvent(event)
    }
    pointer('pointerdown', 600)
    pointer('pointermove', 550)
    pointer('pointerup', 550)
    await nextTick()
    expect(draggedSplitter.attributes('aria-valuenow')).toBe('550')
    expect(localStorage.getItem('propr.prReviewBrowser.fileTreeWidth')).toBe('550')
    dragged.unmount()
  })

  it('applies one diff layout to every file and keeps the choice', async () => {
    arrangeFiles([{ filePath: 'a.ts' }, { filePath: 'b.ts' }])
    const wrapper = await mountWithLoadedData()
    await flushPromises()

    await wrapper.get('[data-testid="diff-mode-side-by-side"]').trigger('click')

    expect(wrapper.findAllComponents(diffViewerStub).map(viewer => viewer.props('layout'))).toEqual(['side-by-side', 'side-by-side'])
    expect(localStorage.getItem('propr.prReviewBrowser.diffLayout')).toBe('side-by-side')
    wrapper.unmount()

    const reopened = await mountWithLoadedData()
    await flushPromises()
    expect(reopened.findAllComponents(diffViewerStub).map(viewer => viewer.props('layout'))).toEqual(['side-by-side', 'side-by-side'])
    expect(reopened.get('[data-testid="diff-mode-side-by-side"]').attributes('aria-pressed')).toBe('true')
    expect(reopened.get('[data-testid="diff-mode-line-by-line"]').attributes('aria-pressed')).toBe('false')
    reopened.unmount()
  })

  it('wraps long lines in every diff on request and keeps the choice', async () => {
    arrangeFiles([{ filePath: 'a.ts' }, { filePath: 'b.ts' }])
    const wrapper = await mountWithLoadedData()
    await flushPromises()
    const toggle = wrapper.get('[data-testid="diff-wrap"]')
    expect(toggle.attributes('aria-pressed')).toBe('false')
    expect(wrapper.findAllComponents(diffViewerStub).map(viewer => viewer.props('wrap'))).toEqual([false, false])

    await toggle.trigger('click')

    expect(toggle.attributes('aria-pressed')).toBe('true')
    expect(wrapper.findAllComponents(diffViewerStub).map(viewer => viewer.props('wrap'))).toEqual([true, true])
    expect(localStorage.getItem('propr.prReviewBrowser.diffWrap')).toBe('true')
    wrapper.unmount()

    const reopened = await mountWithLoadedData()
    await flushPromises()
    expect(reopened.get('[data-testid="diff-wrap"]').attributes('aria-pressed')).toBe('true')
    expect(reopened.findAllComponents(diffViewerStub).map(viewer => viewer.props('wrap'))).toEqual([true, true])
    await reopened.get('[data-testid="diff-wrap"]').trigger('click')
    expect(localStorage.getItem('propr.prReviewBrowser.diffWrap')).toBe('false')
    reopened.unmount()
  })

  it('keeps the search and the findings filter visible and the finding metadata filters in the panel with chips', async () => {
    getMock.mockImplementation((path: string) => Promise.resolve(okResponse(
      path.endsWith('/files') ? [{ filePath: 'src/Auth.ts' }, { filePath: 'src/Cache.ts' }] : [],
    )))
    const wrapper = await mountWithLoadedData()
    expect(wrapper.find('[data-testid="browser-more-filters"]').exists()).toBe(false)
    const finding = {
      id: 'f1', clientId: 'client-1', repositoryId: 'repo-a', pullRequestId: 42, jobId: 'job-1',
      filePath: 'src/Auth.ts', lineNumber: 7, severity: 'Warning', message: 'Validate the token.',
      coreTags: ['security'], disposition: null, rejectionReason: null,
      providerThreadId: 'thread-1', observedAt: '2026-01-01T00:00:00Z',
    }
    await wrapper.setProps({ findings: [finding], showFindingFilters: true })

    expect(wrapper.find('input[aria-label="Search files"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="browser-presence-filter"]').exists()).toBe(true)
    expect(wrapper.find('[aria-label="Filter finding kinds"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="browser-file-count"]').text()).toBe('2 / 2')

    await wrapper.get('[data-testid="browser-more-filters"]').trigger('click')
    await wrapper.get('[aria-label="Filter finding kinds"]').setValue('security')
    await wrapper.get('[aria-label="Filter finding outcomes"]').setValue('falsepositive')
    const chips = () => wrapper.findAll('[data-testid="browser-more-filters-chip"]')
    expect(chips().map(chip => chip.text())).toEqual(['Kind: Security', 'Outcome: False positive'])
    expect(wrapper.get('[data-testid="browser-more-filters-count"]').text()).toBe('2')

    await chips()[1]!.trigger('click')
    expect(chips().map(chip => chip.text())).toEqual(['Kind: Security'])
    expect(wrapper.get('[data-testid="browser-file-count"]').text()).toBe('1 / 2')
    await wrapper.get('[data-testid="browser-clear-filters"]').trigger('click')
    expect(chips()).toHaveLength(0)
    wrapper.unmount()
  })

  it('identifies a refresh and retained metadata after a refresh failure', async () => {
    getMock.mockImplementation((path: string) => Promise.resolve(okResponse(
      path.endsWith('/files') ? [{ filePath: 'src/Auth.ts' }] : [],
    )))
    const wrapper = await mountWithLoadedData()
    const finding = {
      id: 'f1', clientId: 'client-1', repositoryId: 'repo-a', pullRequestId: 42, jobId: 'job-1',
      filePath: 'src/Auth.ts', lineNumber: 7, severity: 'Warning', message: 'Validate the token.',
      coreTags: ['security'], disposition: 'Dismissed', rejectionReason: 'Redundant',
      providerThreadId: 'thread-1', observedAt: '2026-01-01T00:00:00Z',
    }
    await wrapper.setProps({ findings: [finding], metadataLoading: true })
    expect(wrapper.get('[role="status"]').text()).toBe('Refreshing finding details…')
    await wrapper.setProps({ metadataLoading: false, metadataError: 'Refresh unavailable' })
    expect(wrapper.get('[role="status"]').text()).toContain('Showing the last loaded details.')
    expect(wrapper.get('[role="status"]').text()).toContain('Refresh unavailable')
    await wrapper.setProps({ findings: [] })
    expect(wrapper.get('[role="status"]').text()).toContain('Finding details unavailable.')
    expect(wrapper.get('[role="status"]').text()).not.toContain('Showing the last loaded details.')
    wrapper.unmount()
  })

})
