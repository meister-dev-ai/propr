<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license information. -->

<template>
    <div class="job-protocol-diff-viewer" :class="{ 'diff-content-scroll': scrollMode === 'content', 'diff-wrap': wrap }" data-testid="job-protocol-diff-viewer">
        <div v-if="!fileResultId" class="diff-fallback diff-fallback--no-file" data-testid="diff-no-file">
            <i class="fi fi-rr-file-slash" aria-hidden="true"></i>
            <div class="diff-fallback-body">
                <p class="diff-fallback-title">No file associated with this protocol pass</p>
                <p class="diff-fallback-detail">Synthesis and other non-file protocol passes do not have a diff to display.</p>
            </div>
        </div>

        <template v-else>
            <header v-if="diff && showFileHeader" class="diff-file-header" data-testid="diff-file-path">
                <i class="fi fi-rr-file-code" aria-hidden="true"></i>
                <span class="diff-file-path">{{ diff.filePath }}</span>
                <span v-if="diff.changeType" class="diff-change-type-chip">{{ diff.changeType }}</span>
                <span v-if="diff.originalPath" class="diff-original-path">from {{ diff.originalPath }}</span>
            </header>

            <div v-if="diffError" class="diff-fallback diff-fallback--error" data-testid="diff-error" role="alert">
                <i class="fi fi-rr-exclamation" aria-hidden="true"></i>
                <div class="diff-fallback-body">
                    <p class="diff-fallback-title">Diff unavailable</p>
                    <p class="diff-fallback-detail">{{ diffErrorMessage }}</p>
                    <button
                        v-if="onRetry"
                        type="button"
                        class="btn-secondary btn-sm diff-fallback-retry"
                        data-testid="diff-error-retry"
                        @click="onRetry"
                    >
                        Retry
                    </button>
                </div>
            </div>

            <div v-else-if="loading" class="diff-fallback diff-fallback--loading" data-testid="diff-loading">
                <ProgressOrb class="waiting-orb" />
                <p>{{ loadingText }}</p>
            </div>

            <div
                v-else-if="diff?.availability === 'Binary'"
                class="diff-fallback diff-fallback--binary"
                data-testid="diff-binary"
            >
                <i class="fi fi-rr-file-binary" aria-hidden="true"></i>
                <div class="diff-fallback-body">
                    <p class="diff-fallback-title">Binary file</p>
                    <p class="diff-fallback-detail">{{ diff.availabilityMessage ?? 'This file is binary and does not have a renderable diff.' }}</p>
                </div>
            </div>

            <div
                v-else-if="diff?.availability === 'NotFound'"
                class="diff-fallback diff-fallback--not-found"
                data-testid="diff-error"
            >
                <i class="fi fi-rr-search" aria-hidden="true"></i>
                <div class="diff-fallback-body">
                    <p class="diff-fallback-title">File not found</p>
                    <p class="diff-fallback-detail">{{ diff.availabilityMessage ?? 'This file was not found in the pull request changed files.' }}</p>
                </div>
            </div>

            <div
                v-else-if="diff?.availability === 'ProviderUnavailable'"
                class="diff-fallback diff-fallback--error"
                data-testid="diff-error"
                role="alert"
            >
                <i class="fi fi-rr-exclamation" aria-hidden="true"></i>
                <div class="diff-fallback-body">
                    <p class="diff-fallback-title">Diff unavailable</p>
                    <p class="diff-fallback-detail">{{ diff.availabilityMessage ?? 'The source control provider could not be reached.' }}</p>
                    <button
                        v-if="onRetry"
                        type="button"
                        class="btn-secondary btn-sm diff-fallback-retry"
                        data-testid="diff-error-retry"
                        @click="onRetry"
                    >
                        Retry
                    </button>
                </div>
            </div>

            <div
                v-else-if="diff?.availability === 'Available' && diff.unifiedDiff"
                class="diff-viewer-mount"
            >
                <div v-if="!layout" class="diff-viewer-toolbar">
                    <div class="diff-viewer-mode-toggle" role="tablist" aria-label="Diff layout">
                        <button
                            type="button"
                            role="tab"
                            :aria-selected="outputFormat === 'side-by-side'"
                            class="diff-viewer-mode-btn"
                            :class="{ 'is-active': outputFormat === 'side-by-side' }"
                            data-testid="diff-mode-side-by-side"
                            @click="setOutputFormat('side-by-side')"
                        >
                            Split
                        </button>
                        <button
                            type="button"
                            role="tab"
                            :aria-selected="outputFormat === 'line-by-line'"
                            class="diff-viewer-mode-btn"
                            :class="{ 'is-active': outputFormat === 'line-by-line' }"
                            data-testid="diff-mode-line-by-line"
                            @click="setOutputFormat('line-by-line')"
                        >
                            Unified
                        </button>
                    </div>
                </div>
                <div
                    ref="diffContainer"
                    class="diff-viewer d2h-dark-color-scheme"
                    data-testid="diff-viewer"
                    @mouseover="onPointerOver"
                    @mouseleave="onPointerLeave"
                ></div>

                <!--
                    The button that starts a comment on a line. One button serves the whole diff: it moves into the
                    line-number cell of the row under the pointer, so a large diff gets no element per row.
                -->
                <Teleport v-if="lineComments" :to="hoverCell" :disabled="!hoverCell">
                    <button
                        v-show="!!hoverCell"
                        type="button"
                        class="diff-line-comment"
                        data-testid="diff-line-comment"
                        :aria-label="hoverLabel"
                        :title="hoverLabel"
                        @mousedown.prevent
                        @click="commentOnHoveredLine"
                    >
                        <i class="fi fi-rr-plus" aria-hidden="true"></i>
                    </button>
                </Teleport>

                <!--
                    Inline comment threads. Each anchored thread is teleported into a placeholder
                    cell injected beneath its diff line (see `applyInlineThreads`). Rendering the
                    bodies here — rather than as raw HTML strings — keeps Vue reactivity and the
                    shared sanitized-markdown rendering owned by the caller's slot. The teleport
                    target is the injected element; until it exists the teleport is disabled so the
                    node simply stays parked in this off-diff host.
                -->
                <div ref="inlineThreadHost" class="diff-inline-thread-host" aria-hidden="true">
                    <template v-for="anchor in anchoredThreads" :key="anchor.thread.id">
                        <Teleport :to="anchor.target" :disabled="!anchor.target">
                            <slot name="thread" :thread="anchor.thread" />
                        </Teleport>
                    </template>
                </div>
            </div>

            <div v-else class="diff-fallback diff-fallback--empty" data-testid="diff-empty">
                <i class="fi fi-rr-document" aria-hidden="true"></i>
                <p class="diff-fallback-title">No diff available</p>
            </div>
        </template>
    </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { Diff2HtmlUI } from 'diff2html/lib/ui/js/diff2html-ui-base.js'
import 'diff2html/bundles/css/diff2html.min.css'
import type { components } from '@/types'
import ProgressOrb from '@/components/ProgressOrb.vue'
import { highlightDiff } from './diffHighlighting'
import { lineNumberCell, rowLineTarget, type DiffLineTarget, type DiffSide } from './diffLineAnchor'

type FileDiffDto = components['schemas']['FileDiffDto']

/** The two diff2html layouts: Split shows old and new side by side, Unified shows one column. */
export type DiffLayout = 'side-by-side' | 'line-by-line'

/**
 * A comment thread anchored at a diff line. Provider-neutral fields keep the shared viewer independent of caller domain
 * types. The caller renders the thread body through the slot, and `T` preserves its richer thread shape.
 */
export interface InlineDiffThread<T = unknown> {
    /** Stable identity for keying and anchored/unanchored bookkeeping. */
    id: string
    /** The line number the thread anchors to on its side; null/0 is treated as unanchored. */
    line?: number | null
    /** The side of the line: `new` (the default) for the file at the head, `old` for the file at the base. */
    side?: DiffSide
    /** When set, the thread anchors only at a line with this text, for example after new commits changed the diff. */
    text?: string | null
    /**
     * When set, the texts of the lines of a range from its first line to the line of the thread: the thread anchors only
     * where every line of the range on its side holds its text.
     */
    rangeTexts?: readonly string[] | null
    /** Opaque payload handed back to the `thread` slot for rendering. */
    payload: T
}

interface AnchoredThread {
    thread: InlineDiffThread
    target: HTMLElement
}

const props = withDefaults(
    defineProps<{
        fileResultId?: string | null
        diff?: FileDiffDto | null
        loading?: boolean
        diffError?: string | null
        onRetry?: (() => void) | null
        /**
         * Optional comment threads to render inline at their NEW-side line. Empty (the default)
         * means no DOM post-processing runs at all, so callers that don't pass threads — e.g. the
         * job-protocol view — get exactly the original behavior.
         */
        inlineThreads?: InlineDiffThread[]
        /** Use the containing pane for scrolling instead of the viewer's fixed-height scroll area. */
        scrollMode?: 'viewport' | 'content'
        /**
         * Diff layout chosen by the caller. When set, the viewer uses it and hides its own Split and Unified
         * switch, so that a page showing several diffs can offer one switch for all of them.
         */
        layout?: DiffLayout | null
        /** Shows the file path header. A caller that renders its own header for the file turns it off. */
        showFileHeader?: boolean
        /** Wraps long lines at the width of the diff, so the diff needs no horizontal scrolling. */
        wrap?: boolean
        /** The text of the loading state. */
        loadingText?: string
        /** Shows a button at the line number of the row under the pointer that starts a comment on the line. */
        lineComments?: boolean
    }>(),
    {
        fileResultId: null,
        diff: null,
        loading: false,
        diffError: null,
        onRetry: null,
        inlineThreads: () => [],
        scrollMode: 'viewport',
        layout: null,
        showFileHeader: true,
        wrap: false,
        loadingText: 'Loading reviewed diff…',
        lineComments: false,
    },
)

const emit = defineEmits<{
    /** Reports which inline-thread ids were successfully anchored in the rendered diff. */
    (event: 'update:anchoredIds', ids: string[]): void
    /** The button at a line number was chosen: the user starts a comment on that line. */
    (event: 'comment-line', target: DiffLineTarget): void
}>()

const ownOutputFormat = ref<DiffLayout>('line-by-line')
const outputFormat = computed<DiffLayout>(() => props.layout ?? ownOutputFormat.value)
const diffContainer = ref<HTMLElement | null>(null)
const inlineThreadHost = ref<HTMLElement | null>(null)
const anchoredThreads = ref<AnchoredThread[]>([])
let threadResizeObserver: ResizeObserver | null = null
let wrapResizeObserver: ResizeObserver | null = null
let wrapWidth = 0
let stopHighlighting: (() => void) | null = null
const hoverRow = ref<HTMLTableRowElement | null>(null)
const hoverCell = computed(() => (hoverRow.value ? lineNumberCell(hoverRow.value) : null))
const hoverTarget = computed(() => (hoverRow.value ? rowLineTarget(hoverRow.value) : null))
const hoverLabel = computed(() => {
    const target = hoverTarget.value
    if (!target) return 'Comment on this line'
    return target.side === 'old' ? `Comment on old line ${target.line}` : `Comment on line ${target.line}`
})

const diffErrorMessage = computed(() => {
    if (props.diffError) return props.diffError
    return props.diff?.availabilityMessage ?? 'The diff could not be loaded.'
})

function setOutputFormat(value: DiffLayout) {
    ownOutputFormat.value = value
}

interface InlineRow {
    row: HTMLTableRowElement
    cell: HTMLTableCellElement
    /** The element that holds the widget; its height is the height of the content, which the pair of rows follows. */
    target: HTMLElement
}

/** An injected row that spans the line-number and the code column, for a widget or as the spacer beside one. */
function createInlineRow(spacer: boolean): InlineRow {
    const row = document.createElement('tr')
    row.className = spacer ? 'd2h-inline-thread-row d2h-inline-thread-spacer' : 'd2h-inline-thread-row'
    if (spacer) row.setAttribute('aria-hidden', 'true')
    const cell = document.createElement('td')
    cell.colSpan = 2
    cell.className = 'd2h-inline-thread-cell'
    const target = document.createElement('div')
    target.className = 'd2h-inline-thread-target'
    cell.appendChild(target)
    row.appendChild(cell)
    return { row, cell, target }
}

function clearInlineThreads() {
    threadResizeObserver?.disconnect()
    threadResizeObserver = null
    // Drop the teleport targets first so Vue moves the rendered widgets back into the
    // off-diff host before the injected rows are removed, then strip the injected rows.
    anchoredThreads.value = []
    if (diffContainer.value) {
        diffContainer.value
            .querySelectorAll('.d2h-inline-thread-row')
            .forEach(row => row.remove())
    }
}

function onPointerOver(event: MouseEvent) {
    if (!props.lineComments) return
    const element = event.target instanceof Element ? event.target : null
    if (element?.closest('.d2h-inline-thread-row')) {
        hoverRow.value = null
        return
    }
    const row = element?.closest('tr')
    if (row && row === hoverRow.value) return
    hoverRow.value = row && diffContainer.value?.contains(row) && rowLineTarget(row) ? row : null
}

function onPointerLeave() {
    hoverRow.value = null
}

function commentOnHoveredLine() {
    const target = hoverTarget.value
    if (target) emit('comment-line', target)
}

function clearContainer() {
    hoverRow.value = null
    stopHighlighting?.()
    stopHighlighting = null
    clearInlineThreads()
    if (diffContainer.value) {
        diffContainer.value.innerHTML = ''
    }
}

/**
 * Injects a placeholder row beneath the diff line of each thread, then records that placeholder as a teleport target so
 * the thread widget renders inside it. A thread on the side `new` stands below the row with that new line number, and a
 * thread on the side `old` below the row with that old line number.
 *
 * Split mode places a thread in the table of its side. The threads of both sides below the same pair of rows share one
 * pair of injected rows, a side without a thread there holds a spacer, and both rows follow the height of the taller
 * content, also when the content changes its height.
 */
function applyInlineThreads() {
    // Moving the widgets into new rows takes the focus from a widget, such as the text of a composer, so it returns
    // to the same element once the widgets stand in their new rows.
    const active = document.activeElement
    const focused = active instanceof HTMLElement && diffContainer.value?.contains(active) ? active : null
    clearInlineThreads()

    if (props.inlineThreads.length === 0) {
        emit('update:anchoredIds', [])
        return
    }
    if (!diffContainer.value) {
        emit('update:anchoredIds', [])
        return
    }

    // Map each line number of each side to its diff row (first occurrence wins).
    const split = outputFormat.value === 'side-by-side'
    const splitTables = diffContainer.value.querySelectorAll<HTMLTableElement>('.d2h-file-side-diff .d2h-diff-table')
    const rowsOf = (table: Element | null | undefined) => [...(table?.querySelectorAll<HTMLTableRowElement>('tr') ?? [])]
    const oldRows = split ? rowsOf(splitTables[0]) : []
    const newRows = split ? rowsOf(splitTables[1]) : rowsOf(diffContainer.value)
    const rowByLine: Record<DiffSide, Map<number, HTMLTableRowElement>> = { new: new Map(), old: new Map() }
    const record = (side: DiffSide, row: HTMLTableRowElement, cell: Element | null) => {
        const lineNumber = Number.parseInt(cell?.textContent?.trim() ?? '', 10)
        if (!Number.isNaN(lineNumber) && !rowByLine[side].has(lineNumber)) rowByLine[side].set(lineNumber, row)
    }
    if (split) {
        oldRows.forEach(row => record('old', row, row.querySelector('.d2h-code-side-linenumber')))
        newRows.forEach(row => record('new', row, row.querySelector('.d2h-code-side-linenumber')))
    } else {
        newRows.forEach(row => {
            record('old', row, row.querySelector('.line-num1'))
            record('new', row, row.querySelector('.line-num2'))
        })
    }

    const anchored: AnchoredThread[] = []
    const anchoredIds: string[] = []
    const lastInserted = new Map<HTMLTableRowElement, HTMLTableRowElement>()
    // Each injected row follows the rows injected before it below the same diff row.
    const insertBelow = (row: HTMLTableRowElement, inserted: HTMLTableRowElement) => {
        const previous = lastInserted.get(row) ?? row
        row.parentElement!.insertBefore(inserted, previous.nextSibling)
        lastInserted.set(row, inserted)
    }
    const place = (thread: InlineDiffThread, row: HTMLTableRowElement) => {
        const inserted = createInlineRow(false)
        insertBelow(row, inserted.row)
        anchored.push({ thread, target: inserted.target })
        return inserted
    }

    // A thread anchors at the row of its line on its side, and with a text only where the line still holds that text.
    // With the texts of a range, every line of the range has to hold its text.
    const holds = (row: HTMLTableRowElement | undefined, text: string) => !!row && (row.querySelector('.d2h-code-line-ctn')?.textContent ?? '') === text
    const placed = props.inlineThreads.flatMap(thread => {
        const side = thread.side ?? 'new'
        const line = thread.line ?? 0
        const row = line > 0 ? rowByLine[side].get(line) : undefined
        if (!row?.parentElement) return []
        if (thread.text != null && !holds(row, thread.text)) return []
        const range = thread.rangeTexts ?? []
        const first = line - range.length + 1
        if (!range.every((text, index) => holds(rowByLine[side].get(first + index), text))) return []
        anchoredIds.push(thread.id)
        return [{ thread, side, row }]
    })

    if (!split) {
        placed.forEach(({ thread, row }) => place(thread, row))
    } else {
        // The two tables pair their rows by index. The threads of both sides below the same pair stand side by side
        // in one pair of injected rows, and a side without a thread there holds a spacer. Both rows of a pair take the
        // height of the taller content.
        const slots = new Map<number, Record<DiffSide, InlineDiffThread[]>>()
        placed.forEach(({ thread, side, row }) => {
            const index = (side === 'old' ? oldRows : newRows).indexOf(row)
            const slot = slots.get(index) ?? { old: [], new: [] }
            slot[side].push(thread)
            slots.set(index, slot)
        })
        const pairs: [InlineRow, InlineRow][] = []
        slots.forEach((slot, index) => {
            const oldRow = oldRows[index]
            const newRow = newRows[index]
            const count = Math.max(slot.old.length, slot.new.length)
            for (let position = 0; position < count; position += 1) {
                const oldThread = slot.old[position]
                const newThread = slot.new[position]
                const left = oldThread ? place(oldThread, oldRow!) : oldRow?.parentElement ? createInlineRow(true) : null
                const right = newThread ? place(newThread, newRow!) : newRow?.parentElement ? createInlineRow(true) : null
                if (left && !oldThread) insertBelow(oldRow!, left.row)
                if (right && !newThread) insertBelow(newRow!, right.row)
                if (left && right) pairs.push([left, right])
            }
        })
        if (pairs.length > 0) {
            const evenOut = ([left, right]: [InlineRow, InlineRow]) => {
                const height = `${Math.max(left.target.getBoundingClientRect().height, right.target.getBoundingClientRect().height)}px`
                left.cell.style.height = height
                right.cell.style.height = height
            }
            const pairOf = new Map(pairs.flatMap(pair => [[pair[0].target, pair], [pair[1].target, pair]] as const))
            threadResizeObserver = new ResizeObserver(entries => {
                new Set(entries.map(entry => pairOf.get(entry.target as HTMLElement)!)).forEach(evenOut)
            })
            pairOf.forEach((_, target) => threadResizeObserver!.observe(target))
        }
    }

    anchoredThreads.value = anchored
    if (focused) void nextTick(() => { if (focused.isConnected && document.activeElement !== focused) focused.focus({ preventScroll: true }) })
    emit('update:anchoredIds', anchoredIds)
}

/**
 * In the Split layout, the old and the new side are two tables. A wrapped line makes its row taller than the row beside
 * it, so each pair of rows takes the height of the taller one. The rows of the inline threads are left out, because
 * their pairs already follow the height of the taller content.
 */
function alignWrappedRows() {
    const tables = diffContainer.value?.querySelectorAll<HTMLTableElement>('.d2h-file-side-diff .d2h-diff-table')
    if (!tables || tables.length < 2) return
    const rowsOf = (table: HTMLTableElement) => [...table.querySelectorAll<HTMLTableRowElement>('tr')]
        .filter(row => !row.classList.contains('d2h-inline-thread-row'))
    const oldRows = rowsOf(tables[0]!)
    const newRows = rowsOf(tables[1]!)
    for (const row of [...oldRows, ...newRows]) row.style.height = ''
    if (!props.wrap || outputFormat.value !== 'side-by-side') return
    const heights = oldRows.map((row, index) => Math.max(row.getBoundingClientRect().height, newRows[index]?.getBoundingClientRect().height ?? 0))
    oldRows.forEach((row, index) => { row.style.height = `${heights[index]}px` })
    newRows.forEach((row, index) => { if (heights[index] !== undefined) row.style.height = `${heights[index]}px` })
}

// A change of the width wraps the lines anew, so the rows are aligned again. A change of the height alone does not.
function observeWrapWidth() {
    wrapResizeObserver?.disconnect()
    wrapResizeObserver = null
    if (!props.wrap || outputFormat.value !== 'side-by-side' || !diffContainer.value || typeof ResizeObserver === 'undefined') return
    wrapWidth = diffContainer.value.clientWidth
    wrapResizeObserver = new ResizeObserver(entries => {
        const width = entries.at(-1)?.contentRect.width ?? 0
        if (Math.round(width) === Math.round(wrapWidth)) return
        wrapWidth = width
        alignWrappedRows()
    })
    wrapResizeObserver.observe(diffContainer.value)
}

function renderDiff() {
    if (!diffContainer.value || !props.diff?.unifiedDiff) {
        clearContainer()
        return
    }

    clearContainer()
    let diffContent = props.diff.unifiedDiff
    if (!diffContent.startsWith('---') && !diffContent.startsWith('diff --git')) {
        const filePath = props.diff.filePath ?? 'file'
        const lines = diffContent.split('\n').filter(line => line.length > 0)
        let oldLineCount = 0
        let newLineCount = 0
        for (const line of lines) {
            if (line.startsWith('- ')) oldLineCount++
            else if (line.startsWith('+ ')) newLineCount++
            else if (line.startsWith('  ')) { oldLineCount++; newLineCount++ }
        }
        const hunkHeader = `@@ -1,${oldLineCount} +1,${newLineCount} @@`
        diffContent = `--- a/${filePath}\n+++ b/${filePath}\n${hunkHeader}\n${diffContent}`
    }
    const ui = new Diff2HtmlUI(diffContainer.value, diffContent, {
        outputFormat: outputFormat.value,
        drawFileList: false,
        matching: 'lines',
        // The highlighting of diff2html colours each line apart, so a block comment over several lines loses its
        // colour after the first line. highlightDiff colours the consecutive lines of each side together.
        highlight: false,
        synchronisedScroll: true,
        stickyFileHeaders: true,
        diffMaxChanges: 5000,
        diffMaxLineLength: 1000,
    })
    ui.draw()
    applyInlineThreads()
    alignWrappedRows()
    observeWrapWidth()
    stopHighlighting = highlightDiff(diffContainer.value, props.diff.filePath)
}

// Re-render (and re-anchor) when the diff text or layout mode changes.
watch(
    () => [props.diff?.unifiedDiff, outputFormat.value],
    () => {
        void nextTick(renderDiff)
    },
    { immediate: true },
)

// Wrapping changes the height of the rows only, so the diff stays and its rows are aligned again.
watch(
    () => props.wrap,
    () => {
        void nextTick(() => {
            alignWrappedRows()
            observeWrapWidth()
        })
    },
)

// Re-anchor without a full re-render when only the threads change (the diff DOM is untouched).
watch(
    () => props.inlineThreads,
    () => {
        void nextTick(applyInlineThreads)
    },
)

onBeforeUnmount(() => {
    wrapResizeObserver?.disconnect()
    clearContainer()
})
</script>

<style scoped>
.job-protocol-diff-viewer {
    position: relative;
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
    width: 100%;
    min-width: 0;
}

.diff-content-scroll .diff-viewer-mount {
    overflow: visible;
}
.diff-content-scroll .diff-viewer {
    height: auto;
    overflow: visible;
}
.diff-content-scroll .diff-file-header {
    padding-right: 11rem;
    min-height: 2.75rem;
}
.diff-content-scroll .diff-viewer-toolbar {
    position: absolute;
    top: 0.45rem;
    right: 0.5rem;
}
.diff-content-scroll .diff-viewer :deep(.d2h-wrapper) {
    height: auto;
}
.diff-content-scroll .diff-viewer :deep(.d2h-file-diff),
.diff-content-scroll .diff-viewer :deep(.d2h-file-side-diff) {
    container-type: inline-size;
}
/*
 * A long code line widens the table beyond the visible pane. A thread, a draft or a composer below a line keeps the
 * width of the pane and stays at its left edge, so its buttons are visible without horizontal scrolling.
 */
.diff-content-scroll .diff-viewer :deep(.d2h-inline-thread-target) {
    position: sticky;
    left: 0;
    width: 100cqi;
}

@media (max-width: 700px) {
    .diff-content-scroll .diff-file-header {
        padding-right: 0.9rem;
    }
    .diff-content-scroll .diff-viewer-toolbar {
        position: static;
    }
}

.diff-file-header {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    padding: 0.65rem 0.9rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    background: rgba(255, 255, 255, 0.03);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.85rem;
    color: var(--color-text);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
}

.diff-file-header i {
    color: var(--color-accent);
    flex: 0 0 auto;
}

.diff-file-path {
    flex: 1 1 auto;
    overflow: hidden;
    text-overflow: ellipsis;
}

.diff-change-type-chip,
.diff-original-path {
    display: inline-flex;
    align-items: center;
    padding: 0.1rem 0.55rem;
    border-radius: var(--radius-pill);
    background: rgba(34, 211, 238, 0.12);
    color: var(--color-accent);
    font-family: 'Inter', sans-serif;
    font-size: 0.7rem;
    font-weight: 700;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    flex: 0 0 auto;
}

.diff-original-path {
    background: rgba(168, 85, 247, 0.14);
    color: var(--color-suggestion);
    text-transform: none;
    letter-spacing: 0;
    font-weight: 500;
}

.diff-fallback {
    display: flex;
    align-items: flex-start;
    gap: 0.85rem;
    padding: 1.1rem 1.25rem;
    border: 1px dashed var(--color-border);
    border-radius: var(--radius-lg);
    background: rgba(255, 255, 255, 0.02);
    color: var(--color-text-muted);
}

.diff-fallback--binary {
    border-color: rgba(34, 211, 238, 0.35);
    background: rgba(34, 211, 238, 0.05);
}

.diff-fallback--error,
.diff-fallback--not-found {
    border-color: rgba(239, 68, 68, 0.4);
    background: rgba(239, 68, 68, 0.06);
}

.diff-fallback--loading {
    align-items: center;
    justify-content: center;
    gap: 0.5rem;
}

.diff-fallback i {
    color: var(--color-accent);
    font-size: 1.5rem;
    flex: 0 0 auto;
}

.diff-fallback--error i,
.diff-fallback--not-found i {
    color: var(--color-danger);
}

.diff-fallback--binary i {
    color: var(--color-accent);
}

.diff-fallback-body {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    min-width: 0;
}

.diff-fallback-title {
    margin: 0;
    font-size: 0.95rem;
    font-weight: 600;
    color: var(--color-text);
}

.diff-fallback-detail {
    margin: 0;
    font-size: 0.85rem;
    line-height: 1.4;
    color: var(--color-text-muted);
    overflow-wrap: anywhere;
}

.diff-fallback-retry {
    align-self: flex-start;
    margin-top: 0.3rem;
}

.diff-viewer-mount {
    display: flex;
    flex-direction: column;
    gap: 0.5rem;
    overflow: hidden;
    min-width: 0;
    width: 100%;
}

.diff-viewer-toolbar {
    display: flex;
    justify-content: flex-end;
    gap: 0.4rem;
}

.diff-viewer-mode-toggle {
    display: inline-flex;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    padding: 2px;
    background: rgba(255, 255, 255, 0.03);
}

.diff-viewer-mode-btn {
    appearance: none;
    background: transparent;
    border: none;
    color: var(--color-text-muted);
    padding: 0.25rem 0.75rem;
    font: inherit;
    font-size: 0.75rem;
    font-weight: 600;
    border-radius: var(--radius-pill);
    cursor: pointer;
    transition: background 0.15s, color 0.15s;
}

.diff-viewer-mode-btn.is-active {
    background: rgba(34, 211, 238, 0.16);
    color: var(--color-accent);
}

.diff-viewer {
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    background: var(--color-bg);
    overflow: auto;
    height: 70vh;
    width: 100%;
    min-width: 0;
    position: relative;
}

.diff-viewer :deep(.d2h-wrapper) {
    width: 100%;
    height: 100%;
}

.diff-viewer :deep(.d2h-file-wrapper) {
    border: none;
    margin: 0;
}

/*
 * diff2html's `generic-file-path` template renders its own file header
 * (file name + change-type tag + "Viewed" checkbox) inside every file wrapper.
 * The custom `diff-file-header` above already shows the file name and change
 * type, so the duplicated diff2html header is hidden. Hiding `.d2h-file-header`
 * also drops the unused "Viewed" checkbox in the same pass.
 */
.diff-viewer :deep(.d2h-file-header) {
    display: none;
}

.diff-viewer :deep(.d2h-diff-table) {
    table-layout: auto;
    width: 100%;
}

/*
 * The app's global `td { padding: 1rem; border-bottom: … }` (base.css) bleeds
 * into every diff cell, inflating each code row to ~50px and crushing the diff to
 * a handful of visible lines. Neutralise it so diff2html's own compact layout wins. The reset covers the
 * diff's own rows, so that a table inside an inline comment keeps its cell padding.
 */
.diff-viewer :deep(.d2h-diff-tbody > tr > td),
.diff-viewer :deep(.d2h-diff-tbody > tr > th) {
    padding: 0;
    border-bottom: none;
}

.diff-viewer :deep(.d2h-code-wrapper) {
    overflow: visible;
    width: 100%;
}

.diff-viewer :deep(.d2h-code-side-line),
.diff-viewer :deep(.d2h-code-line) {
    overflow: visible;
    /*
     * Must stay `nowrap` (diff2html's default), NOT `pre`: this wrapper holds
     * the prefix/content spans separated by newlines + indentation from
     * diff2html's HTML template. `white-space: pre` would render those template
     * newlines as real line breaks, inflating every row to ~4 lines tall. Actual
     * code indentation is preserved by the inner `.d2h-code-line-ctn` span, which
     * sets its own `white-space: pre`.
     */
    white-space: nowrap;
    line-height: 1.4;
    /*
     * Do NOT override horizontal padding here. diff2html gives this wrapper a
     * large left padding (4.5em side-by-side / 8em line-by-line) to reserve space
     * for the absolutely-positioned line-number column. Shrinking it makes the
     * line numbers overlap and clip the first characters of each code line.
     */
}

.diff-viewer :deep(.d2h-info) {
    overflow: visible;
}

.diff-viewer :deep(.d2h-sticky-header) {
    position: relative !important;
}

.diff-viewer :deep(.d2h-files-diff) {
    overflow: visible;
}

.diff-viewer :deep(.d2h-code-side-linenumber),
.diff-viewer :deep(.d2h-code-linenumber) {
    font-size: 0.8rem;
}

.diff-viewer :deep(.d2h-code-line-ctn) {
    font-size: 0.85rem;
}

/* Wrapped lines break at the width of their side and anywhere in a long word, so no line needs horizontal scrolling. */
.diff-wrap .diff-viewer :deep(.d2h-code-line-ctn) {
    white-space: pre-wrap;
    overflow-wrap: anywhere;
}

/*
 * Off-diff parking host for inline-thread widgets. Each widget is teleported out of here into an
 * injected diff row. Unanchored threads must not be visible or take layout space here.
 */
.diff-inline-thread-host {
    display: none;
}

/*
 * The injected inline-thread row reuses the diff table's cell, so it inherits the `padding: 0`
 * reset above (which already neutralises the global `td` bleed). Give the cell a normal block
 * context for the teleported widget and let it break out of the monospaced code styling.
 */
.diff-viewer :deep(.d2h-inline-thread-row) {
    background: transparent;
}

/* The global hover colour of table rows (base.css) would grey the free part of a cell beside a shorter thread. */
.diff-viewer :deep(.d2h-inline-thread-row:hover > td) {
    background: transparent;
}

.diff-viewer :deep(.d2h-inline-thread-cell) {
    white-space: normal;
    vertical-align: top;
}

/* The target contains the margins of the widget, so its height is the height that the pair of rows follows. */
.diff-viewer :deep(.d2h-inline-thread-target) {
    display: flow-root;
}

/*
 * The button that starts a comment on a line stands at the left edge of the line-number cell of the row under the
 * pointer. diff2html positions that cell absolutely, so the button takes its place within the cell.
 */
.diff-line-comment {
    position: absolute;
    top: 50%;
    left: 0.15rem;
    z-index: 2;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 1.1rem;
    height: 1.1rem;
    padding: 0;
    border: 0;
    border-radius: var(--radius-xs);
    background: var(--color-accent);
    color: var(--color-primary-text);
    font-size: 0.65rem;
    line-height: 1;
    cursor: pointer;
    transform: translateY(-50%);
}

.diff-line-comment:disabled {
    opacity: 0.6;
    cursor: not-allowed;
}

.diff-line-comment:focus-visible {
    outline: 2px solid var(--color-text);
    outline-offset: 1px;
}

.diff-line-comment i {
    display: inline-flex;
}
</style>
