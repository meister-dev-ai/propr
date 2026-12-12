// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { nextTick, onBeforeUnmount, onMounted, ref, watch, type Ref, type WatchSource } from 'vue'

/** The number of characters of the title that the header of the PR view keeps before the tabs move below the title. */
export const READABLE_TITLE_CHARACTERS = 40

/** The character that the browser shows at the end of a shortened title. */
const ELLIPSIS = '…'

/** The rendered width in pixels of a text in the font of an element. */
export type TextWidth = (element: HTMLElement, text: string) => number

/** The widths in pixels that decide whether the tabs stand in the row of the title. */
export interface HeaderWidths {
    /** The width of the header row. */
    row: number
    back: number
    /** The width of the number, the state and the badges beside the title, with the gaps of the title row. */
    titleExtras: number
    /** The width that the title keeps beside the tabs, as readableTitleWidth computes it. */
    title: number
    tabs: number
    controls: number
    /** The gap between the back link, the title row, the tabs and the controls. */
    gap: number
}

/**
 * The title as the browser shows it on one line: every run of spaces, tabs and line breaks becomes one space, and the
 * spaces at the start and the end disappear. A non-breaking space stays, because CSS does not collapse it.
 */
export function visibleTitle(text: string): string {
    return text.replace(/[ \t\n\r\f]+/g, ' ').replace(/^ | $/g, '')
}

/**
 * The width that the title keeps beside the tabs. A title of at most READABLE_TITLE_CHARACTERS characters keeps its full
 * width. A longer title keeps the width of its first READABLE_TITLE_CHARACTERS characters followed by the ellipsis,
 * because the browser shows a shortened title that way, or its full width when the full title is narrower.
 */
export function readableTitleWidth(text: string, width: (text: string) => number): number {
    const characters = Array.from(text)
    const full = width(text)
    if (characters.length <= READABLE_TITLE_CHARACTERS) return full
    return Math.min(full, width(characters.slice(0, READABLE_TITLE_CHARACTERS).join('') + ELLIPSIS))
}

/** Whether the back link, the title row with the readable width of the title, the tabs and the controls fit into one row. */
export function tabsFitBesideTitle(widths: HeaderWidths): boolean {
    const needed = widths.back + widths.titleExtras + widths.title + widths.tabs + widths.controls + 3 * widths.gap
    return needed <= widths.row
}

/**
 * The rendered width of a text in the font of an element. A hidden span at the end of the page holds the text with the
 * font properties of the element, so the measurement changes nothing inside the header.
 */
export function renderedTextWidth(element: HTMLElement, text: string): number {
    const style = getComputedStyle(element)
    const span = document.createElement('span')
    span.setAttribute('aria-hidden', 'true')
    span.textContent = text
    Object.assign(span.style, {
        position: 'absolute',
        left: '-10000px',
        top: '0',
        visibility: 'hidden',
        whiteSpace: 'nowrap',
        fontFamily: style.fontFamily,
        fontSize: style.fontSize,
        fontWeight: style.fontWeight,
        fontStyle: style.fontStyle,
        fontVariant: style.fontVariant,
        fontStretch: style.fontStretch,
        fontFeatureSettings: style.fontFeatureSettings,
        fontVariationSettings: style.fontVariationSettings,
        fontKerning: style.fontKerning,
        letterSpacing: style.letterSpacing,
        wordSpacing: style.wordSpacing,
        textTransform: style.textTransform,
    })
    document.body.appendChild(span)
    const width = span.getBoundingClientRect().width
    span.remove()
    return width
}

export interface PullRequestHeaderParts {
    row: Ref<HTMLElement | undefined>
    back: Ref<HTMLElement | undefined>
    titleRow: Ref<HTMLElement | undefined>
    title: Ref<HTMLElement | undefined>
    tabs: Ref<HTMLElement | undefined>
    controls: Ref<HTMLElement | undefined>
}

// The width of the children of a flex container in one row: the widths of the shown children and the column gaps between
// them. The controls can wrap into several rows, so the width does not depend on the rows that hold the children, and the
// decision does not change when it moves the tabs.
function oneRowWidth(element: HTMLElement): number {
    const children = Array.from(element.children).filter((child) => getComputedStyle(child).display !== 'none')
    if (children.length === 0) return 0
    const gap = parseFloat(getComputedStyle(element).columnGap) || 0
    return children.reduce((width, child) => width + child.getBoundingClientRect().width, 0) + gap * (children.length - 1)
}

/**
 * Sets `tabsBelow` while the tabs do not fit beside a title of READABLE_TITLE_CHARACTERS characters, so the header
 * moves the tabs as one block into a second row below the title, the state and the controls. The widths are measured
 * again when the size of the header row, the tabs or the controls changes, when the content of the title row changes,
 * such as a badge or the state, after the fonts have loaded, and after a change of `sources`, such as the title.
 */
export function usePullRequestHeaderLayout(
    parts: PullRequestHeaderParts,
    sources: WatchSource[],
    textWidth: TextWidth = renderedTextWidth,
) {
    const tabsBelow = ref(false)

    function measure() {
        const row = parts.row.value
        const titleRow = parts.titleRow.value
        const title = parts.title.value
        const tabs = parts.tabs.value
        const controls = parts.controls.value
        if (!row || !titleRow || !title || !tabs || !controls) {
            tabsBelow.value = false
            return
        }
        const tabsStyle = getComputedStyle(tabs)
        tabsBelow.value = !tabsFitBesideTitle({
            row: row.clientWidth,
            back: parts.back.value?.getBoundingClientRect().width ?? 0,
            titleExtras: Math.max(0, oneRowWidth(titleRow) - title.getBoundingClientRect().width),
            // Rounded up, because the widths of the boxes carry fractions that the width of the row does not.
            title: Math.ceil(readableTitleWidth(visibleTitle(title.textContent ?? ''), (text) => textWidth(title, text))),
            tabs: oneRowWidth(tabs) + (parseFloat(tabsStyle.paddingLeft) || 0) + (parseFloat(tabsStyle.paddingRight) || 0),
            controls: oneRowWidth(controls),
            gap: parseFloat(getComputedStyle(row).columnGap) || 0,
        })
    }

    // The measurement runs in the next frame, so a change of the layout does not happen while the observer delivers
    // its notifications. Several notifications before that frame lead to one measurement.
    let pending = false
    let frame: number | null = null
    function schedule() {
        if (pending) return
        pending = true
        frame = requestAnimationFrame(() => {
            pending = false
            frame = null
            measure()
        })
    }

    let observer: ResizeObserver | null = null
    const observed = new Set<HTMLElement>()
    function observe(element: HTMLElement | undefined) {
        if (!observer || !element || observed.has(element)) return
        observer.observe(element)
        observed.add(element)
    }

    // A badge or a state that appears in the title row changes the width of the title row only when the title has its
    // full width, so the content of the title row is watched apart from the sizes.
    let mutations: MutationObserver | null = null
    function observeTitleRow(element: HTMLElement | undefined) {
        mutations?.disconnect()
        mutations = null
        if (typeof MutationObserver === 'undefined' || !element) return
        mutations = new MutationObserver(schedule)
        mutations.observe(element, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ['class'] })
    }

    onMounted(() => {
        if (typeof ResizeObserver !== 'undefined') {
            observer = new ResizeObserver(schedule)
            observe(parts.row.value)
            observe(parts.tabs.value)
            observe(parts.controls.value)
        }
        observeTitleRow(parts.titleRow.value)
        void document.fonts?.ready.then(schedule)
        measure()
    })

    watch([parts.tabs, parts.controls], ([tabs, controls]) => {
        observe(tabs)
        observe(controls)
    })
    watch(parts.titleRow, observeTitleRow)
    watch(sources, () => {
        void nextTick(schedule)
    })

    onBeforeUnmount(() => {
        observer?.disconnect()
        mutations?.disconnect()
        if (pending && frame != null) cancelAnimationFrame(frame)
    })

    return { tabsBelow }
}
