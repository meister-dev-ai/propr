// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h, ref } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import {
  readableTitleWidth,
  tabsFitBesideTitle,
  usePullRequestHeaderLayout,
  visibleTitle,
  type HeaderWidths,
} from '@/features/pull-requests/usePullRequestHeaderLayout'

// A W is 20 px wide, the ellipsis 10 px and every other character 5 px.
const glyphs = (text: string) => Array.from(text).reduce((width, character) => width + (character === 'W' ? 20 : character === '…' ? 10 : 5), 0)

describe('visibleTitle', () => {
  it('collapses every run of spaces, tabs and line breaks into one space and drops the spaces at both ends', () => {
    expect(visibleTitle('  Fix\tthe \n\n  login\r\n  form  ')).toBe('Fix the login form')
  })

  it('keeps non-breaking spaces, which the browser does not collapse', () => {
    expect(visibleTitle('\u00a0Fix\u00a0\u00a0the login ')).toBe('\u00a0Fix\u00a0\u00a0the login')
  })
})

describe('readableTitleWidth', () => {
  it('keeps the full width of a title of at most 40 characters', () => {
    expect(readableTitleWidth('W'.repeat(40), glyphs)).toBe(800)
  })

  it('measures the first 40 characters of a longer title together with the ellipsis', () => {
    // The average character of this title is 7.5 px wide, but its first 40 characters need 350 px and the ellipsis 10.
    expect(readableTitleWidth('W'.repeat(10) + 'i'.repeat(50), glyphs)).toBe(360)
  })

  it('keeps the full width of a longer title that is narrower than its first 40 characters with the ellipsis', () => {
    expect(readableTitleWidth('i'.repeat(41), glyphs)).toBe(205)
  })
})

describe('tabsFitBesideTitle', () => {
  const widths = (overrides: Partial<HeaderWidths> = {}): HeaderWidths => ({
    row: 1570, back: 100, titleExtras: 50, title: 320, tabs: 600, controls: 500, gap: 0, ...overrides,
  })

  it('keeps the tabs beside the title while the row holds every part', () => {
    expect(tabsFitBesideTitle(widths())).toBe(true)
    expect(tabsFitBesideTitle(widths({ row: 1569 }))).toBe(false)
  })

  it('counts the gaps between the back link, the title row, the tabs and the controls', () => {
    expect(tabsFitBesideTitle(widths({ gap: 16, row: 1570 + 48 }))).toBe(true)
    expect(tabsFitBesideTitle(widths({ gap: 16, row: 1570 + 47 }))).toBe(false)
  })
})

// Records the elements that the composable observes and delivers a notification on request.
class FakeResizeObserver {
  static last: FakeResizeObserver | null = null
  readonly observed: Element[] = []

  constructor(private readonly callback: ResizeObserverCallback) {
    FakeResizeObserver.last = this
  }

  observe(element: Element) {
    this.observed.push(element)
  }

  unobserve() {}

  disconnect() {}

  notify() {
    this.callback([], this as unknown as ResizeObserver)
  }
}

describe('usePullRequestHeaderLayout', () => {
  let rowWidth = 0

  beforeEach(() => {
    rowWidth = 0
    FakeResizeObserver.last = null
    vi.stubGlobal('ResizeObserver', FakeResizeObserver)
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => {
      callback(0)
      return 1
    })
    // The test DOM lays out nothing, so every element takes its box from its data-box attribute: the left edge and the width.
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
      const [left, width] = (this.getAttribute('data-box') ?? '0,0').split(',').map(Number) as [number, number]
      return { left, width, right: left + width, top: 0, bottom: 20, height: 20, x: left, y: 0, toJSON: () => ({}) }
    })
    vi.spyOn(Element.prototype, 'clientWidth', 'get').mockImplementation(function (this: Element) {
      return this.hasAttribute('data-row') ? rowWidth : 0
    })
    // Every element takes its column gap from its data-gap attribute.
    vi.spyOn(window, 'getComputedStyle').mockImplementation((element: Element) =>
      ({ display: 'block', columnGap: `${element.getAttribute('data-gap') ?? 0}px`, paddingLeft: '0px', paddingRight: '0px' }) as CSSStyleDeclaration)
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  const LONG_TITLE = 'A long title that the header shortens with an ellipsis beside the tabs'

  // The back link takes 100 px, the title keeps 41 characters of 8 px (328 px), its number 50 px with the gap, the tabs
  // 600 px and the controls 500 px, so the parts need 1578 px. A Blocked badge adds 110 px. Wrapped controls stand in two
  // rows: Vote with 300 px above Merge with 200 px, and 8 px of column gap between them in one row.
  function mountHeader(options: { title?: string; wrappedControls?: boolean } = {}) {
    const blocked = ref(false)
    const Header = defineComponent({
      setup() {
        const row = ref<HTMLElement>()
        const back = ref<HTMLElement>()
        const titleRow = ref<HTMLElement>()
        const heading = ref<HTMLElement>()
        const tabs = ref<HTMLElement>()
        const controls = ref<HTMLElement>()
        const { tabsBelow } = usePullRequestHeaderLayout(
          { row, back, titleRow, title: heading, tabs, controls },
          [],
          (_element, text) => 8 * Array.from(text).length,
        )
        return () => h('div', { ref: row, 'data-row': '', class: { 'tabs-below': tabsBelow.value } }, [
          h('a', { ref: back, 'data-box': '0,100' }, 'Back'),
          h('div', { ref: titleRow, 'data-gap': '10' }, [
            h('h2', { ref: heading, 'data-box': '120,300' }, options.title ?? LONG_TITLE),
            h('span', { 'data-box': '430,40' }, '#42'),
            blocked.value ? h('span', { 'data-box': '480,100' }, 'Blocked') : null,
          ]),
          h('div', { ref: tabs }, [h('button', { 'data-box': '500,300' }, 'Conversation'), h('button', { 'data-box': '800,300' }, 'Changes')]),
          options.wrappedControls
            ? h('div', { ref: controls, 'data-gap': '8' }, [h('button', { 'data-box': '1200,300' }, 'Vote'), h('button', { 'data-box': '1200,200' }, 'Merge')])
            : h('div', { ref: controls }, [h('button', { 'data-box': '1200,500' }, 'Merge')]),
        ])
      },
    })
    return { wrapper: mount(Header, { attachTo: document.body }), blocked }
  }

  it('moves the tabs below the title after a resize notification for a row narrower than the parts', async () => {
    rowWidth = 1578
    const { wrapper } = mountHeader()
    await flushPromises()
    expect(wrapper.classes()).not.toContain('tabs-below')
    expect(FakeResizeObserver.last!.observed).toContain(wrapper.element)

    rowWidth = 1577
    FakeResizeObserver.last!.notify()
    await flushPromises()
    expect(wrapper.classes()).toContain('tabs-below')

    rowWidth = 1578
    FakeResizeObserver.last!.notify()
    await flushPromises()
    expect(wrapper.classes()).not.toContain('tabs-below')
    wrapper.unmount()
  })

  it('measures wrapped controls with their width in one row', async () => {
    // In one row the controls need 508 px, so the parts need 1586 px. From the left edge of Vote to the right edge of
    // Merge the two rows span only 200 px.
    rowWidth = 1580
    const { wrapper } = mountHeader({ wrappedControls: true })
    await flushPromises()
    expect(wrapper.classes()).toContain('tabs-below')
    wrapper.unmount()
  })

  it('measures the title as the browser shows it, with the runs of white space collapsed', async () => {
    // The title shows 28 characters (224 px), so the parts need 1474 px. Its text holds 49 characters with the white space.
    rowWidth = 1500
    const { wrapper } = mountHeader({ title: '  Check   the\n      totals   of\n\n    the   cart  ' })
    await flushPromises()
    expect(wrapper.classes()).not.toContain('tabs-below')
    wrapper.unmount()
  })

  it('moves the tabs below the title when a badge appears in the title row', async () => {
    rowWidth = 1600
    const { wrapper, blocked } = mountHeader()
    await flushPromises()
    expect(wrapper.classes()).not.toContain('tabs-below')

    blocked.value = true
    await flushPromises()
    await flushPromises()
    expect(wrapper.classes()).toContain('tabs-below')
    wrapper.unmount()
  })
})
