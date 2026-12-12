// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { nextTick, reactive } from 'vue'
import type { BrowserLineComments, BrowserLineComposer } from '@/features/reviews/browserLineComments'
import type { BrowserReviewMarks } from '@/features/reviews/browserReviewMarks'
import RetainedBrowserTab from '@/features/reviews/components/RetainedBrowserTab.vue'
import type { RetainedPrIdentity } from '@/features/reviews/composables/useRetainedPrData'
import { browserDataSources } from '../../support/browserDataSources'

const getMock = vi.fn()
const sources = browserDataSources(getMock)

vi.mock('@/services/api', () => ({
  createAdminClient: () => ({ GET: (path: string, options: Parameters<typeof sources.dispatch>[1]) => sources.dispatch(path, options) }),
  getApiErrorMessage: (_error: unknown, fallback: string) => fallback,
}))

const identity: RetainedPrIdentity = { clientId: 'client-1', repositoryId: 'repo-a', pullRequestId: 42 }
// An added file: every line is an added line, so lines that follow each other form a range in both layouts.
const ADDED = '--- /dev/null\n+++ b/src/discounts.ts\n@@ -0,0 +1,3 @@\n+export const rate = 2\n+export const limit = 10\n+export const label = \'off\''

function okResponse<T>(data: T) {
  return { data, error: undefined, response: { ok: true, status: 200 } }
}

function arrangeFiles(paths: string[]) {
  getMock.mockImplementation((path: string, options: { params: { query: { filePath?: string } } }) => {
    if (path.endsWith('/threads')) return Promise.resolve(okResponse([]))
    if (path.endsWith('/files')) return Promise.resolve(okResponse(paths.map((filePath) => ({ filePath, changeType: 'Added' }))))
    return Promise.resolve(okResponse({ filePath: options.params.query.filePath, unifiedDiff: ADDED, changeType: 'Added' }))
  })
}

function fakeLineComments() {
  const state = reactive<{ draftPath: string; composer: BrowserLineComposer | null }>({ draftPath: '', composer: null })
  const comments: BrowserLineComments = {
    enabled: () => true,
    composer: () => state.composer,
    holdsDraft: (path) => state.draftPath === path,
    open: vi.fn(),
    place: vi.fn(),
    outside: vi.fn(),
    pending: () => [],
  }
  return { comments, state }
}

function fakeMarks() {
  const state = reactive({ reviewed: new Set<string>() })
  const marks: BrowserReviewMarks = {
    canMark: () => true,
    isReviewed: (path) => state.reviewed.has(path),
    isOutdated: () => false,
    toggle: vi.fn((paths: string[], value: boolean) => paths.forEach((path) => (value ? state.reviewed.add(path) : state.reviewed.delete(path)))),
  }
  return marks
}

function section(wrapper: ReturnType<typeof mount>, path: string) {
  return wrapper.get(`[data-testid="browser-diff-section"][data-diff-file-path="${path}"]`)
}

describe.each(sources.all)('RetainedBrowserTab with comments on lines and the $name', (source) => {
  async function mountTab(lineComments: BrowserLineComments, marks: BrowserReviewMarks | null = null, slots: Record<string, string> = {}) {
    const retained = source.create(identity)
    await retained.load()
    const wrapper = mount(RetainedBrowserTab, {
      props: { retained, clientId: identity.clientId, marks, lineComments },
      slots,
      global: { stubs: { ProgressOrb: true } },
      attachTo: document.body,
    })
    await flushPromises()
    await nextTick()
    await nextTick()
    return wrapper
  }

  beforeEach(() => {
    vi.clearAllMocks()
    localStorage.clear()
    // jsdom draws no layout, so a range has no rectangles of its own.
    Range.prototype.getClientRects = () => [] as unknown as DOMRectList
    Range.prototype.getBoundingClientRect = () => new DOMRect(40, 60, 0, 16)
  })

  afterEach(() => {
    document.getSelection()?.removeAllRanges()
    document.body.innerHTML = ''
  })

  it('keeps a reviewed file open while its line composer holds text', async () => {
    arrangeFiles(['src/discounts.ts'])
    const { comments, state } = fakeLineComments()
    const marks = fakeMarks()
    const wrapper = await mountTab(comments, marks)

    state.draftPath = 'src/discounts.ts'
    await section(wrapper, 'src/discounts.ts').get('[data-testid="review-mark-checkbox"]').trigger('change')
    expect(marks.toggle).toHaveBeenCalledWith(['src/discounts.ts'], true)
    expect(section(wrapper, 'src/discounts.ts').attributes('data-collapsed')).toBeUndefined()

    state.draftPath = ''
    await nextTick()
    expect(section(wrapper, 'src/discounts.ts').attributes('data-collapsed')).toBe('')
    wrapper.unmount()
  })

  it('opens the menu of a selection from the keyboard and comments on the selected range with a quote', async () => {
    arrangeFiles(['src/discounts.ts'])
    const { comments } = fakeLineComments()
    const wrapper = await mountTab(comments)
    const code = section(wrapper, 'src/discounts.ts').findAll('.d2h-code-line-ctn').map((element) => element.element)
    const range = document.createRange()
    range.setStart(code[0]!, 0)
    range.setEnd(code[1]!, code[1]!.childNodes.length)
    document.getSelection()!.removeAllRanges()
    document.getSelection()!.addRange(range)

    await wrapper.get('[data-testid="browser-diff-scroll"]').trigger('keydown', { key: 'F10', shiftKey: true })
    await nextTick()
    const menu = document.querySelector('[data-testid="diff-selection-menu"]')!
    expect([...menu.querySelectorAll('[role="menuitem"]')].map((item) => item.textContent?.trim())).toEqual(['Copy', 'Add inline comment'])
    expect(document.activeElement?.textContent?.trim()).toBe('Copy')

    ;(menu.querySelector('[data-testid="diff-selection-add-comment"]') as HTMLElement).click()
    await nextTick()

    expect(comments.open).toHaveBeenCalledWith(expect.objectContaining({ filePath: 'src/discounts.ts' }), {
      side: 'new', line: 2, oldLine: null, text: 'export const limit = 10', startLine: 1, startColumn: 1, endColumn: 24,
      quote: 'export const rate = 2\nexport const limit = 10', quoteNote: null, selectedLines: 2,
      rangeTexts: ['export const rate = 2', 'export const limit = 10'],
    })
    expect(document.querySelector('[data-testid="diff-selection-menu"]')).toBeNull()
    wrapper.unmount()
  })

  it('opens the menu for a right click inside the selection and leaves a right click elsewhere to the browser', async () => {
    arrangeFiles(['src/discounts.ts'])
    const { comments } = fakeLineComments()
    const wrapper = await mountTab(comments)
    const code = section(wrapper, 'src/discounts.ts').findAll('.d2h-code-line-ctn').map((element) => element.element)
    const range = document.createRange()
    range.setStart(code[0]!, 0)
    range.setEnd(code[1]!, code[1]!.childNodes.length)
    document.getSelection()!.removeAllRanges()
    document.getSelection()!.addRange(range)
    // The selected text covers the two lines between 40 and 240 pixels from the left and 50 and 82 pixels from the top.
    Range.prototype.getClientRects = () => [new DOMRect(40, 50, 200, 16), new DOMRect(40, 66, 200, 16)] as unknown as DOMRectList

    const outside = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 400, clientY: 200 })
    code[2]!.dispatchEvent(outside)
    await nextTick()
    expect(outside.defaultPrevented).toBe(false)
    expect(document.querySelector('[data-testid="diff-selection-menu"]')).toBeNull()

    const inside = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 60, clientY: 70 })
    code[1]!.dispatchEvent(inside)
    await nextTick()
    expect(inside.defaultPrevented).toBe(true)
    expect(document.querySelector('[data-testid="diff-selection-menu"]')).not.toBeNull()

    // The context menu that follows the ContextMenu key acts on the selection wherever the browser places it. The event
    // follows the key in the same task, before the menu takes the focus.
    document.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))
    await nextTick()
    wrapper.get('[data-testid="browser-diff-scroll"]').element.dispatchEvent(new KeyboardEvent('keydown', { key: 'ContextMenu', bubbles: true, cancelable: true }))
    const fromKey = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 400, clientY: 200 })
    code[2]!.dispatchEvent(fromKey)
    await nextTick()
    expect(fromKey.defaultPrevented).toBe(true)
    expect(document.querySelector('[data-testid="diff-selection-menu"]')).not.toBeNull()
    wrapper.unmount()
  })

  it('loads the diff of a file again on request of its line composer', async () => {
    arrangeFiles(['src/discounts.ts'])
    const { comments, state } = fakeLineComments()
    const retained = source.create(identity)
    await retained.load()
    const revisionKey = retained.files.value[0]!.revisionKey ?? 'none'
    state.composer = { path: 'src/discounts.ts', side: 'new', line: 2, text: 'export const limit = 10', revisionKey, placed: true }
    const wrapper = await mountTab(comments, null, {
      'line-composer': '<template #line-composer="{ reloadDiff }"><button type="button" class="reload-stub" @click="reloadDiff(\'src/discounts.ts\')">Reload</button></template>',
    })
    const diffRequests = () => getMock.mock.calls.filter(([path]) => String(path).endsWith('/file-diff')).length
    const before = diffRequests()

    await section(wrapper, 'src/discounts.ts').get('.reload-stub').trigger('click')
    await flushPromises()

    expect(diffRequests()).toBe(before + 1)
    wrapper.unmount()
  })

  it('shows a line composer whose file is not among the files above the file list', async () => {
    arrangeFiles(['src/discounts.ts'])
    const { comments, state } = fakeLineComments()
    state.composer = { path: 'src/removed.ts', side: 'new', line: 4, text: 'const removed = true', revisionKey: 'rev-1', placed: false }
    const wrapper = await mountTab(comments, null, { 'line-composer': '<div class="composer-stub">composer</div>' })

    const above = wrapper.get('[data-testid="line-composer-outside-files"]')
    expect(above.get('[data-testid="line-composer-outside-files-path"]').text()).toBe('src/removed.ts is not part of the shown changes.')
    expect(above.find('.composer-stub').exists()).toBe(true)
    expect(comments.outside).toHaveBeenCalledWith(true)

    state.composer = { ...state.composer, path: 'src/discounts.ts' }
    await nextTick()
    expect(wrapper.find('[data-testid="line-composer-outside-files"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('leaves the context menu to the browser for a selection outside the diff', async () => {
    arrangeFiles(['src/discounts.ts'])
    const { comments } = fakeLineComments()
    const wrapper = await mountTab(comments)
    const title = section(wrapper, 'src/discounts.ts').get('[data-testid="diff-file-path"]').element
    const range = document.createRange()
    range.selectNodeContents(title)
    document.getSelection()!.removeAllRanges()
    document.getSelection()!.addRange(range)

    const event = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 20, clientY: 20 })
    title.dispatchEvent(event)
    await nextTick()

    expect(event.defaultPrevented).toBe(false)
    expect(document.querySelector('[data-testid="diff-selection-menu"]')).toBeNull()
    wrapper.unmount()
  })
})
