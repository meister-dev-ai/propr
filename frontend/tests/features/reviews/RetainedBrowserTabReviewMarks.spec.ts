// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { nextTick, reactive } from 'vue'
import type { BrowserReviewMarks } from '@/features/reviews/browserReviewMarks'
import RetainedBrowserTab from '@/features/reviews/components/RetainedBrowserTab.vue'
import type { RetainedPrIdentity } from '@/features/reviews/composables/useRetainedPrData'
import { browserDataSources } from '../../support/browserDataSources'

// The mock answers the requests of the retained data, and the live source receives them in the form of the PR view, so
// every test runs against both sources of the browser.
const getMock = vi.fn()
const sources = browserDataSources(getMock)

vi.mock('@/services/api', () => ({
  createAdminClient: () => ({ GET: (path: string, options: Parameters<typeof sources.dispatch>[1]) => sources.dispatch(path, options) }),
  getApiErrorMessage: (_error: unknown, fallback: string) => fallback,
}))

const identity: RetainedPrIdentity = { clientId: 'client-1', repositoryId: 'repo-a', pullRequestId: 42 }

function okResponse<T>(data: T) {
  return { data, error: undefined, response: { ok: true, status: 200 } }
}

const diffViewerStub = {
  name: 'JobProtocolDiffViewer',
  props: ['fileResultId', 'diff', 'loading', 'diffError', 'onRetry', 'layout', 'wrap'],
  template: '<div data-testid="diff-viewer-stub">{{ diff?.unifiedDiff }}</div>',
}

function arrangeFiles(paths: string[]) {
  getMock.mockImplementation((path: string, options: { params: { query: { filePath?: string } } }) => {
    if (path.endsWith('/threads')) return Promise.resolve(okResponse([]))
    if (path.endsWith('/files')) return Promise.resolve(okResponse(paths.map((filePath) => ({ filePath }))))
    return Promise.resolve(okResponse({ filePath: options.params.query.filePath, unifiedDiff: `diff of ${options.params.query.filePath}` }))
  })
}

function diffRequests(): string[] {
  return getMock.mock.calls
    .filter(([path]) => typeof path === 'string' && path.endsWith('/file-diff'))
    .map(([, options]) => (options as { params: { query: { filePath: string } } }).params.query.filePath)
}

function fakeMarks(reviewed: string[], outdated: string[] = []) {
  const state = reactive({ reviewed: new Set(reviewed) })
  const marks: BrowserReviewMarks = {
    canMark: () => true,
    isReviewed: (path) => state.reviewed.has(path),
    isOutdated: (path) => outdated.includes(path),
    toggle: vi.fn((paths: string[], value: boolean) => {
      paths.forEach((path) => (value ? state.reviewed.add(path) : state.reviewed.delete(path)))
    }),
  }
  return marks
}

function section(wrapper: ReturnType<typeof mount>, path: string) {
  return wrapper.get(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
}

describe.each(sources.all)('RetainedBrowserTab with reviewed marks and the $name', (source) => {
  async function mountWithMarks(marks: BrowserReviewMarks) {
    const retained = source.create(identity)
    await retained.load()
    const wrapper = mount(RetainedBrowserTab, {
      props: { retained, clientId: identity.clientId, marks },
      global: { stubs: { JobProtocolDiffViewer: diffViewerStub } },
      attachTo: document.body,
    })
    await flushPromises()
    return wrapper
  }

  beforeEach(() => {
    vi.clearAllMocks()
    localStorage.clear()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows a reviewed file as its header alone and loads its diff only when the user opens it', async () => {
    arrangeFiles(['src/a.ts', 'src/b.ts', 'src/c.ts'])
    const wrapper = await mountWithMarks(fakeMarks(['src/b.ts']))

    const reviewed = section(wrapper, 'src/b.ts')
    expect(reviewed.attributes('data-collapsed')).toBe('')
    expect(reviewed.find('[data-testid="diff-viewer-stub"]').exists()).toBe(false)
    expect(reviewed.get('[data-testid="diff-file-reviewed"]').text()).toBe('Reviewed')
    expect(diffRequests().sort()).toEqual(['src/a.ts', 'src/c.ts'])
    expect(section(wrapper, 'src/a.ts').find('[data-testid="diff-file-collapse"]').exists()).toBe(false)

    const chevron = reviewed.get('[data-testid="diff-file-collapse"]')
    expect(chevron.attributes('aria-expanded')).toBe('false')
    await chevron.trigger('click')
    await flushPromises()
    expect(section(wrapper, 'src/b.ts').attributes('data-collapsed')).toBeUndefined()
    expect(section(wrapper, 'src/b.ts').get('[data-testid="diff-viewer-stub"]').text()).toBe('diff of src/b.ts')
    expect(section(wrapper, 'src/b.ts').get('[data-testid="diff-file-collapse"]').attributes('aria-expanded')).toBe('true')

    await section(wrapper, 'src/b.ts').get('[data-testid="diff-file-collapse"]').trigger('click')
    expect(section(wrapper, 'src/b.ts').attributes('data-collapsed')).toBe('')
    wrapper.unmount()
  })

  it('closes a file that the user marks in its header and opens it again when the user removes the mark', async () => {
    arrangeFiles(['src/a.ts', 'src/b.ts'])
    const marks = fakeMarks([])
    const wrapper = await mountWithMarks(marks)

    await section(wrapper, 'src/a.ts').get('[data-testid="review-mark-checkbox"]').trigger('change')
    expect(marks.toggle).toHaveBeenCalledWith(['src/a.ts'], true)
    expect(section(wrapper, 'src/a.ts').attributes('data-collapsed')).toBe('')

    await section(wrapper, 'src/a.ts').get('[data-testid="review-mark-checkbox"]').trigger('change')
    expect(marks.toggle).toHaveBeenLastCalledWith(['src/a.ts'], false)
    expect(section(wrapper, 'src/a.ts').attributes('data-collapsed')).toBeUndefined()
    expect(section(wrapper, 'src/a.ts').find('[data-testid="diff-file-reviewed"]').exists()).toBe(false)
    wrapper.unmount()
  })

  // The pane starts 100 pixels below the top of the window and is 500 pixels high. The user reads the diff of the second
  // file, whose header sticks to the top of the pane. Once the file is closed, its header stands where the file begins,
  // 300 pixels above the top of the pane, and the pane scrolls up so that the header stays where it was.
  it('keeps the header of a file that the user marks at its distance from the top of the diff pane', async () => {
    arrangeFiles(['src/a.ts', 'src/b.ts'])
    const marks = fakeMarks([])
    const wrapper = await mountWithMarks(marks)
    const pane = wrapper.get('[data-testid="browser-diff-scroll"]').element as HTMLElement
    const header = section(wrapper, 'src/b.ts').get('[data-testid="browser-diff-section-header"]').element as HTMLElement
    pane.getBoundingClientRect = () => ({ top: 100, height: 500, bottom: 600 }) as DOMRect
    header.getBoundingClientRect = () => ({ top: marks.isReviewed('src/b.ts') ? -200 : 100 }) as DOMRect
    pane.scrollTop = 900

    await section(wrapper, 'src/b.ts').get('[data-testid="review-mark-checkbox"]').trigger('change')
    await nextTick()

    expect(section(wrapper, 'src/b.ts').attributes('data-collapsed')).toBe('')
    expect(pane.scrollTop).toBe(600)
    wrapper.unmount()
  })

  it('opens a reviewed file that the user selects in the tree', async () => {
    arrangeFiles(['src/a.ts', 'src/b.ts'])
    const wrapper = await mountWithMarks(fakeMarks(['src/b.ts']))

    await wrapper.get('[data-testid="retained-file-item"][data-file-path="src/b.ts"]').trigger('click')
    await flushPromises()

    expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(1)
    expect(section(wrapper, 'src/b.ts').attributes('data-collapsed')).toBeUndefined()
    expect(section(wrapper, 'src/b.ts').get('[data-testid="diff-viewer-stub"]').text()).toBe('diff of src/b.ts')
    wrapper.unmount()
  })

  it('shows the files that changed since the review of the user in their headers', async () => {
    arrangeFiles(['src/a.ts', 'src/b.ts'])
    const wrapper = await mountWithMarks(fakeMarks([], ['src/a.ts']))

    expect(section(wrapper, 'src/a.ts').get('[data-testid="diff-file-outdated"]').text()).toBe('Changed since your review')
    expect(section(wrapper, 'src/a.ts').attributes('data-collapsed')).toBeUndefined()
    expect(section(wrapper, 'src/b.ts').find('[data-testid="diff-file-outdated"]').exists()).toBe(false)
    wrapper.unmount()
  })

  // A closed file loads no diff, so a batch of reviewed files does not hold back the next batch.
  it('adds the next batch at once when the rendered files are reviewed', async () => {
    let near = false
    const callbacks = new Set<IntersectionObserverCallback>()
    vi.stubGlobal('IntersectionObserver', class {
      constructor(private readonly callback: IntersectionObserverCallback) { callbacks.add(callback) }
      observe() { queueMicrotask(() => this.callback([{ isIntersecting: near } as IntersectionObserverEntry], {} as IntersectionObserver)) }
      unobserve() {}
      disconnect() { callbacks.delete(this.callback) }
    })
    const paths = Array.from({ length: 25 }, (_, index) => `src/file-${String(index).padStart(2, '0')}.ts`)
    arrangeFiles(paths)
    const wrapper = await mountWithMarks(fakeMarks(paths))
    expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(10)

    near = true
    callbacks.forEach((callback) => callback([{ isIntersecting: true } as IntersectionObserverEntry], {} as IntersectionObserver))
    await flushPromises()

    expect(wrapper.findAll('[data-testid="browser-diff-section"]')).toHaveLength(25)
    expect(diffRequests()).toEqual([])
    wrapper.unmount()
  })
})
