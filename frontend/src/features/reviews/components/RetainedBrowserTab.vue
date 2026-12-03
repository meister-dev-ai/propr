<!-- Copyright (c) Andreas Rain. -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <section class="retained-archive-section" :class="{ 'is-resizing': resizing }" data-testid="retained-archive-section" aria-label="File browser">
        <p v-if="retained.loading.value" class="retained-notice" data-testid="retained-loading">Loading retained data…</p>
        <p v-else-if="retained.error.value" class="retained-error" data-testid="retained-error">{{ retained.error.value }}</p>
        <p v-else-if="retained.empty.value" class="retained-notice" data-testid="retained-empty">
            No retained data for this pull request. Retention may be disabled for this connection, or the retention window has elapsed.
        </p>
        <template v-else>
            <div class="browser-filter-row" :class="{ 'filters-open': mobileFiltersOpen }" data-testid="browser-filter-row">
                <button
                    type="button"
                    class="browser-icon-button browser-tree-toggle"
                    data-testid="browser-tree-toggle"
                    aria-controls="browser-file-pane"
                    :aria-expanded="!treeCollapsed"
                    :aria-label="treeCollapsed ? 'Show file tree' : 'Hide file tree'"
                    :title="treeCollapsed ? 'Show file tree' : 'Hide file tree'"
                    @click="toggleTree"
                >
                    <v-icon size="small" icon="mdi-page-layout-sidebar-left" />
                </button>
                <button type="button" class="browser-mobile-button" :aria-expanded="mobileFilesOpen" aria-controls="browser-file-pane" @click="mobileFilesOpen = !mobileFilesOpen">
                    <v-icon size="small" icon="mdi-file-tree-outline" /> Files ({{ filteredFiles.length }})
                </button>
                <div class="browser-files-heading">
                    <h3>Changed files</h3>
                    <span data-testid="browser-file-count">{{ filteredFiles.length }} / {{ retained.files.value.length }}</span>
                </div>
                <input v-model="filters.query" class="browser-search" type="search" placeholder="Search files…" aria-label="Search files" />
                <button type="button" class="browser-mobile-button" :aria-expanded="mobileFiltersOpen" aria-controls="browser-filter-fields" @click="mobileFiltersOpen = !mobileFiltersOpen">
                    <v-icon size="small" icon="mdi-filter-variant" /> Filters<template v-if="activeFilterCount > 0"> ({{ activeFilterCount }})</template>
                </button>
                <div id="browser-filter-fields" class="browser-filter-fields">
                    <label class="browser-filter">Findings
                        <select v-model="filters.presence" aria-label="Filter files by findings">
                            <option value="all">All files</option>
                            <option value="findings">With findings</option>
                            <option value="withoutFindings">Without findings</option>
                            <option value="comments">With comments</option>
                        </select>
                    </label>
                    <template v-if="showFindingFilters">
                        <label class="browser-filter">Kind
                            <select v-model="filters.kind" aria-label="Filter finding kinds" :disabled="metadataLoading || !!metadataError">
                                <option value="">All</option>
                                <option v-for="kind in kinds" :key="kind" :value="kind">{{ findingLabel(kind) }}</option>
                            </select>
                        </label>
                        <label class="browser-filter">Classification
                            <select v-model="filters.severity" aria-label="Filter finding severity" :disabled="metadataLoading || !!metadataError">
                                <option value="">All</option>
                                <option value="error">Error</option>
                                <option value="warning">Warning</option>
                                <option value="suggestion">Suggestion</option>
                                <option value="info">Info</option>
                            </select>
                        </label>
                        <label class="browser-filter">Outcome
                            <select v-model="filters.outcome" aria-label="Filter finding outcomes" :disabled="metadataLoading || !!metadataError">
                                <option value="">All</option>
                                <option value="pending">Pending</option>
                                <option value="addressed">Addressed</option>
                                <option value="acknowledged">Acknowledged</option>
                                <option value="dismissed">Dismissed</option>
                                <option value="falsepositive">False positive</option>
                                <option value="discussed">Discussed</option>
                                <option value="duplicate">Duplicate</option>
                            </select>
                        </label>
                        <FindingRiskFilters inline :model-value="filters" :disabled="metadataLoading || !!metadataError" @update:model-value="Object.assign(filters, $event)" />
                    </template>
                    <button v-if="hasFilters" type="button" class="browser-link-button" data-testid="browser-clear-filters" @click="clearFilters">Clear filters</button>
                </div>
                <p v-if="metadataLoading" class="browser-metadata-notice" role="status">
                    {{ findings.length ? 'Refreshing finding details…' : 'Loading finding details…' }}
                </p>
                <p v-if="metadataError" class="browser-metadata-notice" role="status">
                    {{ findings.length ? 'Finding details refresh failed. Showing the last loaded details.' : 'Finding details unavailable.' }} {{ metadataError }}
                    <button v-if="onRetryMetadata" type="button" class="browser-link-button" @click="onRetryMetadata">Retry</button>
                </p>
            </div>
            <div
                ref="grid"
                class="retained-archive-grid"
                :class="{ 'mobile-files-open': mobileFilesOpen, 'tree-collapsed': treeCollapsed }"
                :style="{ '--browser-tree-width': `${treeWidth}px` }"
            >
                <aside v-show="!treeCollapsed || mobileFilesOpen" id="browser-file-pane" class="retained-archive-files" aria-label="Changed files">
                    <div class="browser-file-scroll" data-testid="browser-file-scroll" tabindex="0" role="region" aria-label="Changed file list">
                        <p v-if="filteredFiles.length === 0" class="retained-notice" data-testid="browser-no-matches">No files match these filters.</p>
                        <RetainedFileList
                            v-else
                            :files="filteredFiles"
                            :selected-file-path="scope.kind === 'file' ? scope.path : null"
                            :selected-folder-path="scope.kind === 'folder' ? scope.path : null"
                            :comment-count="retained.commentCountForFile"
                            :thread-count="retained.threadCountForFile"
                            :finding-count="countFindings"
                            :expand-all="hasFilters"
                            @select="onSelectFile"
                            @select-folder="onSelectFolder"
                        />
                    </div>
                </aside>
                <div
                    v-show="!treeCollapsed"
                    class="browser-splitter"
                    data-testid="browser-splitter"
                    role="separator"
                    tabindex="0"
                    aria-orientation="vertical"
                    aria-controls="browser-file-pane"
                    aria-label="Resize file tree"
                    :aria-valuenow="treeWidth"
                    :aria-valuemin="MIN_TREE_WIDTH"
                    :aria-valuemax="maxTreeWidth()"
                    title="Drag to resize the file tree. Double-click to restore the default width."
                    @pointerdown="onSplitterPointerDown"
                    @pointermove="onSplitterPointerMove"
                    @pointerup="onSplitterPointerUp"
                    @pointercancel="onSplitterPointerUp"
                    @dblclick="setTreeWidth(DEFAULT_TREE_WIDTH)"
                    @keydown="onSplitterKeydown"
                ></div>
                <div class="browser-diff-pane">
                    <div class="browser-diff-toolbar">
                        <nav class="browser-scope" aria-label="Shown files" data-testid="browser-scope">
                            <button v-if="scope.kind !== 'all'" type="button" class="browser-link-button" data-testid="browser-show-all" @click="showAllFiles">All files</button>
                            <span v-else class="browser-scope-current">All files</span>
                            <template v-if="scope.kind !== 'all'">
                                <v-icon size="x-small" icon="mdi-chevron-right" class="browser-scope-separator" />
                                <v-icon size="x-small" :icon="scope.kind === 'folder' ? 'mdi-folder-outline' : 'mdi-file-document-outline'" />
                                <span class="browser-scope-current browser-scope-path" data-testid="browser-scope-path" :title="scope.path">{{ scope.path }}</span>
                            </template>
                            <span class="browser-scope-count" data-testid="browser-scope-count">{{ scopedFiles.length }} {{ scopedFiles.length === 1 ? 'file' : 'files' }}</span>
                        </nav>
                        <div class="browser-layout-toggle" role="group" aria-label="Diff layout">
                            <button type="button" :aria-pressed="layout === 'side-by-side'" :class="{ 'is-active': layout === 'side-by-side' }" data-testid="diff-mode-side-by-side" @click="setLayout('side-by-side')">Split</button>
                            <button type="button" :aria-pressed="layout === 'line-by-line'" :class="{ 'is-active': layout === 'line-by-line' }" data-testid="diff-mode-line-by-line" @click="setLayout('line-by-line')">Unified</button>
                        </div>
                    </div>
                    <div ref="diffScroll" class="retained-archive-detail" data-testid="browser-diff-scroll" tabindex="0" role="region" aria-label="Diff and comments">
                        <p v-if="scopedFiles.length === 0" class="retained-notice" data-testid="browser-diff-empty">No files match these filters.</p>
                        <RetainedFileDiffSection
                            v-for="file in renderedFiles"
                            :key="retainedDiffKey(file)"
                            :file="file"
                            :entry="diffCache.get(file) ?? null"
                            :threads="threadsForFile(file.filePath)"
                            :client-id="clientId"
                            :layout="layout"
                            :findings="findings"
                            :finding-count="countFindings(file.filePath ?? '')"
                            :comment-count="file.filePath ? retained.commentCountForFile(file.filePath) : 0"
                            @retry="diffCache.retry(file)"
                            @select-file="onSelectFile(file)"
                        />
                        <div v-if="hasMore" ref="sentinel" class="browser-diff-more" data-testid="browser-diff-more">
                            <span>Showing {{ renderedFiles.length }} of {{ scopedFiles.length }} files.</span>
                            <button type="button" class="browser-link-button" data-testid="browser-show-more" @click="showMore">Show more files</button>
                        </div>
                    </div>
                </div>
            </div>
        </template>
    </section>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import FindingRiskFilters from '@/components/findings/FindingRiskFilters.vue'
import type { DiffLayout } from '@/features/job-protocol/components/JobProtocolDiffViewer.vue'
import RetainedFileDiffSection from './RetainedFileDiffSection.vue'
import RetainedFileList from './RetainedFileList.vue'
import { isFileInFolder, orderedRetainedFiles } from './retainedFileTree'
import { filterBrowserFiles, findingCountForFile, findingLabel, normalizeFilePath, type BrowserFileFilters } from './reviewBrowserFindings'
import { retainedDiffKey, useRetainedDiffCache } from '@/features/reviews/composables/useRetainedDiffCache'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import type { RetainedFile, RetainedThread, UseRetainedPrData } from '@/features/reviews/composables/useRetainedPrData'

const props = withDefaults(defineProps<{
    retained: UseRetainedPrData
    clientId: string
    findings?: CodeInsightFinding[]
    showFindingFilters?: boolean
    metadataLoading?: boolean
    metadataError?: string | null
    onRetryMetadata?: () => void
}>(), { findings: () => [], showFindingFilters: false, metadataLoading: false, metadataError: null })

/** The files the diff pane shows: all files that match the filters, the files in one folder, or one file. */
type DiffScope = { kind: 'all' } | { kind: 'folder'; path: string } | { kind: 'file'; path: string }

/** Number of file diffs added to the diff pane each time the reader scrolls near its end. */
const DIFF_BATCH_SIZE = 10
const MIN_TREE_WIDTH = 180
const DEFAULT_TREE_WIDTH = 320
const TREE_WIDTH_STEP = 16
const STORAGE_KEYS = {
    treeWidth: 'propr.prReviewBrowser.fileTreeWidth',
    treeCollapsed: 'propr.prReviewBrowser.fileTreeCollapsed',
    layout: 'propr.prReviewBrowser.diffLayout',
} as const

function readStored(key: string): string | null {
    try {
        return localStorage.getItem(key)
    } catch {
        return null
    }
}
function writeStored(key: string, value: string): void {
    try {
        localStorage.setItem(key, value)
    } catch {
        // Without storage the layout choices last until the page is left.
    }
}

const emptyFilters: BrowserFileFilters = { query: '', presence: 'all', kind: '', severity: '', outcome: '', impact: '', likelihood: '', riskSeverity: '', confidence: '' }
const filters = reactive<BrowserFileFilters>({ ...emptyFilters })
const mobileFilesOpen = ref(false)
const mobileFiltersOpen = ref(false)
const scope = ref<DiffScope>({ kind: 'all' })
const storedWidth = Number.parseInt(readStored(STORAGE_KEYS.treeWidth) ?? '', 10)
const treeWidth = ref(Number.isFinite(storedWidth) ? Math.max(storedWidth, MIN_TREE_WIDTH) : DEFAULT_TREE_WIDTH)
const treeCollapsed = ref(readStored(STORAGE_KEYS.treeCollapsed) === 'true')
const layout = ref<DiffLayout>(readStored(STORAGE_KEYS.layout) === 'side-by-side' ? 'side-by-side' : 'line-by-line')
const renderLimit = ref(DIFF_BATCH_SIZE)
const grid = ref<HTMLElement | null>(null)
const diffScroll = ref<HTMLElement | null>(null)
const sentinel = ref<HTMLElement | null>(null)
const sentinelNear = ref(false)
const resizing = ref(false)
const diffCache = useRetainedDiffCache(() => props.retained.loadFileDiff)

const filteredFiles = computed(() => filterBrowserFiles(props.retained.files.value, props.retained.threads.value, props.findings, filters))
const kinds = computed(() => [...new Set(props.findings.flatMap(finding => finding.coreTags))].sort())
const activeFilterCount = computed(() => [filters.kind, filters.severity, filters.outcome, filters.impact, filters.likelihood, filters.riskSeverity, filters.confidence]
    .filter(Boolean).length + (filters.presence !== 'all' ? 1 : 0))
const hasFilters = computed(() => !!filters.query.trim() || activeFilterCount.value > 0)

// The diff pane lists files in the order of the file tree.
const orderedFiles = computed(() => orderedRetainedFiles(filteredFiles.value))
const scopedFiles = computed<RetainedFile[]>(() => {
    const current = scope.value
    if (current.kind === 'folder') return orderedFiles.value.filter(file => isFileInFolder(file.filePath, current.path))
    if (current.kind === 'file') {
        const path = normalizeFilePath(current.path)
        return orderedFiles.value.filter(file => normalizeFilePath(file.filePath) === path)
    }
    return orderedFiles.value
})
const scopedKeys = computed(() => scopedFiles.value.map(retainedDiffKey).join('\n'))
const renderedFiles = computed(() => scopedFiles.value.slice(0, renderLimit.value))
const hasMore = computed(() => renderLimit.value < scopedFiles.value.length)
const renderedPending = computed(() => renderedFiles.value.some(file => !!file.filePath && (diffCache.get(file)?.loading ?? true)))

const threadsByFile = computed(() => {
    const byFile = new Map<string, RetainedThread[]>()
    for (const thread of props.retained.threads.value) {
        if (!thread.filePath) continue
        const path = normalizeFilePath(thread.filePath)
        byFile.set(path, [...(byFile.get(path) ?? []), thread])
    }
    return byFile
})
function threadsForFile(filePath: string | null | undefined): RetainedThread[] {
    return threadsByFile.value.get(normalizeFilePath(filePath)) ?? []
}
function countFindings(path: string): number {
    return findingCountForFile(path, props.retained.threads.value, props.findings)
}
function clearFilters(): void {
    Object.assign(filters, emptyFilters)
}

function onSelectFile(file: RetainedFile): void {
    if (!file.filePath) return
    scope.value = { kind: 'file', path: file.filePath }
    mobileFilesOpen.value = false
}
function onSelectFolder(path: string): void {
    scope.value = { kind: 'folder', path }
    mobileFilesOpen.value = false
}
function showAllFiles(): void {
    scope.value = { kind: 'all' }
}

function setLayout(value: DiffLayout): void {
    layout.value = value
    writeStored(STORAGE_KEYS.layout, value)
}

// Infinite scrolling: the diff pane renders a batch of file diffs and adds the next batch when its end comes near
// and every rendered diff has finished loading. Waiting for the loads keeps placeholders from pulling in batch
// after batch before the diffs take their height.
function showMore(): void {
    renderLimit.value = Math.min(renderLimit.value + DIFF_BATCH_SIZE, scopedFiles.value.length)
}
function growWhenNearEnd(): void {
    if (sentinelNear.value && hasMore.value && !renderedPending.value) showMore()
}
let sentinelObserver: IntersectionObserver | null = null
watch(sentinel, (element, _previous, onCleanup) => {
    sentinelNear.value = false
    if (!element || typeof IntersectionObserver === 'undefined') return
    const observer = new IntersectionObserver(entries => {
        sentinelNear.value = entries.at(-1)?.isIntersecting ?? false
        growWhenNearEnd()
    }, { root: diffScroll.value, rootMargin: '0px 0px 1200px 0px' })
    observer.observe(element)
    sentinelObserver = observer
    onCleanup(() => {
        observer.disconnect()
        if (sentinelObserver === observer) sentinelObserver = null
    })
})
// The observer reports a change of the intersection only. After the rendered diffs have taken their height, the end
// of the pane can still be near without a change, for example after a batch of diffs that were loaded before. When a
// sentinel is observed again, the observer reports its current state once.
function measureSentinel(): void {
    const element = sentinel.value
    if (!sentinelObserver || !element || renderedPending.value) return
    sentinelObserver.unobserve(element)
    sentinelObserver.observe(element)
}
watch([renderLimit, renderedPending], () => {
    void nextTick(measureSentinel)
})
watch(renderedFiles, files => files.forEach(file => diffCache.ensure(file)), { immediate: true })
// A new selection or a changed list of files starts the diff pane at its top, also when a selected folder contains
// the same files as the list before.
watch([scope, scopedKeys], () => {
    renderLimit.value = DIFF_BATCH_SIZE
    if (diffScroll.value) diffScroll.value.scrollTop = 0
})
// A folder or file that no longer has a file matching the filters returns the diff pane to all files.
watch(scopedFiles, files => {
    if (files.length === 0 && scope.value.kind !== 'all') scope.value = { kind: 'all' }
})

// File tree width and visibility.
function maxTreeWidth(): number {
    const available = grid.value?.clientWidth ?? 0
    return available > 0 ? Math.max(MIN_TREE_WIDTH, Math.floor(available * 0.6)) : 900
}
// The grid shows the tree at no more than 60 % of its width, so a stored width can be wider than the tree on the
// screen. Resizing starts from the width on the screen.
function shownTreeWidth(): number {
    return Math.min(treeWidth.value, maxTreeWidth())
}
function setTreeWidth(width: number): void {
    treeWidth.value = Math.round(Math.min(Math.max(width, MIN_TREE_WIDTH), maxTreeWidth()))
    writeStored(STORAGE_KEYS.treeWidth, String(treeWidth.value))
}
function toggleTree(): void {
    mobileFilesOpen.value = false
    treeCollapsed.value = !treeCollapsed.value
    writeStored(STORAGE_KEYS.treeCollapsed, String(treeCollapsed.value))
}
let drag: { pointerId: number; startX: number; startWidth: number } | null = null
function onSplitterPointerDown(event: PointerEvent): void {
    if (event.button !== 0) return
    drag = { pointerId: event.pointerId, startX: event.clientX, startWidth: shownTreeWidth() }
    ;(event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId)
    resizing.value = true
    event.preventDefault()
}
function onSplitterPointerMove(event: PointerEvent): void {
    if (!drag || event.pointerId !== drag.pointerId) return
    treeWidth.value = Math.round(Math.min(Math.max(drag.startWidth + event.clientX - drag.startX, MIN_TREE_WIDTH), maxTreeWidth()))
}
function onSplitterPointerUp(event: PointerEvent): void {
    if (!drag || event.pointerId !== drag.pointerId) return
    drag = null
    resizing.value = false
    setTreeWidth(treeWidth.value)
}
function onSplitterKeydown(event: KeyboardEvent): void {
    const step = event.shiftKey ? TREE_WIDTH_STEP * 4 : TREE_WIDTH_STEP
    const widths: Record<string, number> = {
        ArrowLeft: shownTreeWidth() - step,
        ArrowRight: shownTreeWidth() + step,
        Home: MIN_TREE_WIDTH,
        End: maxTreeWidth(),
    }
    const width = widths[event.key]
    if (width === undefined) return
    event.preventDefault()
    setTreeWidth(width)
}

watch(() => props.showFindingFilters, available => {
    if (!available) Object.assign(filters, { kind: '', severity: '', outcome: '', impact: '', likelihood: '', riskSeverity: '', confidence: '' })
})
// The watcher that requests the rendered diffs can run before this one and find the entries of the earlier pull
// request, so the diffs are requested again after the reset.
watch(() => props.retained, () => {
    diffCache.reset()
    showAllFiles()
    clearFilters()
    renderLimit.value = DIFF_BATCH_SIZE
    renderedFiles.value.forEach(file => diffCache.ensure(file))
})
onBeforeUnmount(() => diffCache.reset())
</script>

<style scoped>
.retained-archive-section {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    height: 100%;
    min-height: 0;
    overflow: hidden;
}
.retained-archive-section.is-resizing {
    cursor: col-resize;
    user-select: none;
}

/* Filter row. The filter fields share the first line with the search and wrap below it when the line is full. */
.browser-filter-row {
    display: flex;
    flex: 0 0 auto;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.4rem 0.6rem;
    padding: 0.4rem 0.6rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}
.browser-files-heading {
    display: flex;
    align-items: baseline;
    gap: 0.4rem;
    white-space: nowrap;
}
.browser-files-heading h3 {
    margin: 0;
    font-size: 0.85rem;
}
.browser-files-heading span {
    color: var(--color-text-muted);
    font-size: 0.75rem;
}
.browser-search {
    flex: 0 1 13rem;
    min-width: 9rem;
    margin: 0;
    padding: 0.3rem 0.5rem;
    font-size: 0.8rem;
}
.browser-filter-fields {
    display: flex;
    flex: 1 1 0;
    min-width: min(100%, 24rem);
    flex-wrap: wrap;
    align-items: center;
    gap: 0.4rem 0.6rem;
}
.browser-filter {
    display: flex;
    align-items: center;
    gap: 0.35rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.72rem;
    white-space: nowrap;
}
.browser-filter select {
    width: auto;
    min-height: 1.85rem;
    padding: 0.2rem 1.5rem 0.2rem 0.45rem;
    border-radius: var(--radius-xs);
    background-position: right 0.4rem center;
    font-size: 0.78rem;
}
.browser-icon-button {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 1.9rem;
    height: 1.9rem;
    padding: 0;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text-muted);
    cursor: pointer;
}
.browser-icon-button:hover,
.browser-icon-button[aria-expanded="true"] {
    color: var(--color-accent);
}
.browser-link-button {
    padding: 0.2rem 0;
    border: 0;
    background: transparent;
    color: var(--color-accent);
    font: inherit;
    font-size: 0.75rem;
    cursor: pointer;
    white-space: nowrap;
}
.browser-link-button:hover {
    text-decoration: underline;
}
.browser-metadata-notice {
    flex: 1 1 100%;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.75rem;
    overflow-wrap: anywhere;
}
.browser-mobile-button {
    display: none;
    gap: 0.4rem;
    align-items: center;
    color: var(--color-text);
    font: inherit;
    font-size: 0.8rem;
    padding: 0.3rem 0.5rem;
}

/* Panes */
.retained-archive-grid {
    display: grid;
    grid-template-columns: min(var(--browser-tree-width), 60%) auto minmax(0, 1fr);
    flex: 1;
    min-height: 0;
    position: relative;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    overflow: hidden;
}
.retained-archive-grid.tree-collapsed {
    grid-template-columns: minmax(0, 1fr);
}
.retained-archive-files {
    display: flex;
    flex-direction: column;
    min-height: 0;
    min-width: 0;
    background: var(--color-surface);
}
.browser-file-scroll {
    flex: 1;
    min-height: 0;
    overflow: auto;
    padding: 0.5rem;
    overscroll-behavior: contain;
}
.browser-splitter {
    width: 6px;
    cursor: col-resize;
    background: var(--color-border);
    background-clip: content-box;
    padding: 0 2px;
    touch-action: none;
}
.browser-splitter:hover,
.browser-splitter:focus-visible,
.is-resizing .browser-splitter {
    background-color: var(--color-accent);
    outline: none;
}
.browser-diff-pane {
    display: flex;
    flex-direction: column;
    min-width: 0;
    min-height: 0;
    background: var(--color-bg);
}
.browser-diff-toolbar {
    display: flex;
    flex: 0 0 auto;
    align-items: center;
    justify-content: space-between;
    gap: 0.75rem;
    padding: 0.35rem 0.6rem;
    border-bottom: 1px solid var(--color-border);
}
.browser-scope {
    display: flex;
    align-items: center;
    gap: 0.35rem;
    min-width: 0;
    font-size: 0.8rem;
    color: var(--color-text-muted);
}
.browser-scope .browser-link-button {
    font-size: 0.8rem;
}
.browser-scope-current {
    color: var(--color-text);
    font-weight: 600;
}
.browser-scope-path {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
}
.browser-scope-count {
    flex: 0 0 auto;
    margin-left: 0.4rem;
    font-size: 0.75rem;
}
.browser-layout-toggle {
    display: inline-flex;
    flex: 0 0 auto;
    padding: 2px;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    background: var(--color-muted-soft);
}
.browser-layout-toggle button {
    padding: 0.2rem 0.7rem;
    border: none;
    border-radius: var(--radius-pill);
    background: transparent;
    color: var(--color-text-muted);
    font: inherit;
    font-size: 0.75rem;
    font-weight: 600;
    cursor: pointer;
}
.browser-layout-toggle button.is-active {
    background: var(--color-accent-soft);
    color: var(--color-accent);
}
.retained-archive-detail {
    flex: 1;
    min-width: 0;
    min-height: 0;
    overflow: auto;
    padding: 0 0.6rem 0.6rem;
    overscroll-behavior: contain;
}
.browser-diff-more {
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 0.75rem;
    padding: 1rem;
    color: var(--color-text-muted);
    font-size: 0.8rem;
}
.retained-notice {
    padding: 1rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.85rem;
}
.retained-error {
    color: var(--color-danger);
}
.browser-file-scroll:focus-visible, .retained-archive-detail:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: -2px;
}
@media (max-width: 700px) {
    .browser-tree-toggle,
    .browser-files-heading,
    .browser-splitter {
        display: none !important;
    }
    .browser-mobile-button {
        display: inline-flex;
    }
    .browser-search {
        flex: 1 1 8rem;
    }
    .browser-filter-fields {
        display: none;
        flex-basis: 100%;
    }
    .filters-open .browser-filter-fields {
        display: flex;
    }
    .retained-archive-grid,
    .retained-archive-grid.tree-collapsed {
        grid-template-columns: minmax(0, 1fr);
    }
    .retained-archive-files {
        display: none;
    }
    .mobile-files-open .retained-archive-files {
        display: flex;
        position: absolute;
        inset: 0 auto 0 0;
        width: min(22rem, 100%);
        z-index: 5;
        box-shadow: 4px 0 12px rgb(0 0 0 / 25%);
    }
}
</style>
