<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div class="retained-file-list" data-testid="retained-file-list">
        <p v-if="files.length === 0" class="retained-file-list-empty" data-testid="retained-file-list-empty">
            No retained changed files for this pull request.
        </p>
        <div v-else class="retained-file-tree">
            <div v-for="row in treeRows" :key="rowKey(row)" class="retained-tree-node">
                <div
                    v-if="row.type === 'folder'"
                    class="retained-folder-header"
                    :class="{
                        'retained-folder--active': isFolderActive(row.path),
                        'retained-folder--selected': row.path === selectedFolderPath,
                    }"
                    :style="{ paddingLeft: `${row.depth * 1.1 + 0.2}rem` }"
                >
                    <button
                        type="button"
                        class="retained-folder-toggle"
                        data-testid="retained-folder-toggle"
                        :aria-expanded="!isCollapsed(row.path)"
                        :aria-label="`${isCollapsed(row.path) ? 'Expand' : 'Collapse'} ${row.name}`"
                        @click="toggleFolder(row.path)"
                    >
                        <v-icon
                            size="x-small"
                            class="retained-folder-chevron"
                            :class="{ collapsed: isCollapsed(row.path) }"
                            icon="mdi-chevron-down"
                        />
                    </button>
                    <button
                        type="button"
                        class="retained-tree-folder-btn"
                        data-testid="retained-file-folder"
                        :data-folder-path="row.path"
                        :aria-pressed="row.path === selectedFolderPath"
                        :title="`Show the diffs of all files in ${row.path}`"
                        @click="selectFolder(row.path)"
                    >
                        <v-icon
                            size="small"
                            class="retained-folder-icon"
                            :icon="isCollapsed(row.path) ? 'mdi-folder-outline' : 'mdi-folder-open-outline'"
                        />
                        <span class="retained-folder-name">{{ row.name }}</span>
                    </button>
                    <ReviewMarkCheckbox
                        v-if="marks"
                        class="retained-folder-mark"
                        :class="{ 'retained-folder-mark--idle': folderState(row.path) === 'none' }"
                        :state="folderState(row.path)"
                        :path="row.path"
                        :disabled="!marks.canMark()"
                        @toggle="marks.toggle(folderFiles.get(row.path) ?? [], $event)"
                    />
                </div>

                <div v-else class="retained-file-row">
                    <button
                        type="button"
                        class="retained-file-item retained-tree-file-btn"
                        :class="{
                            'retained-file-item--active': row.file.filePath === selectedFilePath,
                            'retained-file-item--reviewed': isReviewed(row.file.filePath),
                        }"
                        :style="{ paddingLeft: `${row.depth * 1.1 + 0.5}rem` }"
                        :data-testid="`retained-file-item`"
                        :data-file-path="row.file.filePath ?? ''"
                        :aria-pressed="row.file.filePath === selectedFilePath"
                        @click="emit('select', row.file)"
                    >
                        <ChangeKindMark :change-type="row.file.changeType" data-testid="retained-file-change-type" />
                        <span class="retained-file-name" :title="row.file.filePath ?? ''">
                            {{ row.name }}
                        </span>
                        <span class="retained-file-badges">
                            <span
                                v-if="findingCount && findingCount(row.file.filePath ?? '') > 0"
                                class="retained-file-count retained-file-count--findings"
                                :title="countLabel(findingCount(row.file.filePath ?? ''), 'finding')"
                                data-testid="retained-file-finding-badge"
                            >
                                <v-icon size="x-small" icon="mdi-alert-circle-outline" />{{ findingCount(row.file.filePath ?? '') }}
                            </span>
                            <span
                                v-if="row.file.isBinary"
                                class="retained-file-count"
                                title="Binary file"
                                data-testid="retained-file-binary"
                            >
                                <v-icon size="x-small" icon="mdi-file-cog-outline" aria-label="Binary file" />
                            </span>
                            <v-icon
                                v-if="row.file.filePath && marks?.isOutdated(row.file.filePath)"
                                size="x-small"
                                class="retained-file-outdated"
                                data-testid="retained-file-outdated"
                                icon="mdi-history"
                                aria-label="Changed since your review"
                                title="Changed since your review"
                            />
                            <span
                                v-if="commentCount(row.file.filePath) > 0"
                                class="retained-file-count retained-file-count--comments"
                                data-testid="retained-file-comment-badge"
                                :title="`${countLabel(threadCount(row.file.filePath), 'thread')}, ${countLabel(commentCount(row.file.filePath), 'comment')}`"
                            >
                                <v-icon size="x-small" icon="mdi-comment-text-outline" />{{ commentCount(row.file.filePath) }}
                            </span>
                        </span>
                    </button>
                    <ReviewMarkCheckbox
                        v-if="marks && row.file.filePath"
                        :state="isReviewed(row.file.filePath) ? 'all' : 'none'"
                        :path="row.file.filePath"
                        :disabled="!marks.canMark()"
                        @toggle="marks.toggle([row.file.filePath ?? ''], $event)"
                    />
                </div>
            </div>
        </div>
    </div>
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { reviewedState, type BrowserReviewMarks, type ReviewedState } from '@/features/reviews/browserReviewMarks'
import type { RetainedFile } from '@/features/reviews/composables/useRetainedPrData'
import ChangeKindMark from './ChangeKindMark.vue'
import ReviewMarkCheckbox from './ReviewMarkCheckbox.vue'
import { buildRetainedFileTree, filePathsByFolder, flattenRetainedFileTree, folderPathsForFile, type RetainedTreeRow } from './retainedFileTree'

interface Props {
    files: RetainedFile[]
    selectedFilePath?: string | null
    commentCount: (filePath: string) => number
    threadCount: (filePath: string) => number
    findingCount?: (filePath: string) => number
    expandAll?: boolean
    /** The folder whose files the diff pane shows, highlighted in the tree. */
    selectedFolderPath?: string | null
    /** The reviewed marks of the user. Without them the tree shows no checkboxes. */
    marks?: BrowserReviewMarks | null
}

const props = withDefaults(defineProps<Props>(), {
    selectedFilePath: null,
    selectedFolderPath: null,
    marks: null,
})

const emit = defineEmits<{
    (event: 'select', file: RetainedFile): void
    (event: 'select-folder', folderPath: string): void
}>()

// Folders are expanded by default; this set tracks the ones the user has collapsed.
// Keeping the default expanded means every leaf — and its `data-file-path` — stays in
// the DOM, so selectors and the diff-on-select flow can reach any file without a toggle.
const collapsedFolders = ref<Set<string>>(new Set())

const tree = computed(() => buildRetainedFileTree(props.files))

const treeRows = computed<RetainedTreeRow[]>(() =>
    flattenRetainedFileTree(tree.value, collapsedFolders.value),
)

const folderFiles = computed(() => filePathsByFolder(tree.value))

function isReviewed(filePath: string | null | undefined): boolean {
    return !!filePath && !!props.marks?.isReviewed(filePath)
}

function folderState(path: string): ReviewedState {
    return props.marks ? reviewedState(props.marks, folderFiles.value.get(path) ?? []) : 'none'
}

function isCollapsed(path: string): boolean {
    return collapsedFolders.value.has(path)
}

watch([() => props.files, () => props.expandAll], () => {
    if (props.expandAll) collapsedFolders.value = new Set()
})

function toggleFolder(path: string): void {
    const next = new Set(collapsedFolders.value)
    if (next.has(path)) {
        next.delete(path)
    } else {
        next.add(path)
    }
    collapsedFolders.value = next
}

// Selecting a collapsed folder also expands it, so that the tree lists the files the diff pane now shows.
function selectFolder(path: string): void {
    if (collapsedFolders.value.has(path)) {
        const next = new Set(collapsedFolders.value)
        next.delete(path)
        collapsedFolders.value = next
    }
    emit('select-folder', path)
}

function isFolderActive(path: string): boolean {
    const selected = props.selectedFilePath
    if (!selected) return false
    return selected === path || selected.startsWith(`${path}/`)
}

function rowKey(row: RetainedTreeRow): string {
    return row.type === 'folder' ? `folder:${row.path}` : `file:${row.file.filePath ?? row.name}`
}

// If the selection changes to a file inside a collapsed folder, re-expand the path to it
// so its leaf is reachable.
watch(
    () => props.selectedFilePath,
    selected => {
        if (!selected) return
        const onPath = folderPathsForFile(selected)
        if (onPath.some(path => collapsedFolders.value.has(path))) {
            const next = new Set(collapsedFolders.value)
            for (const path of onPath) next.delete(path)
            collapsedFolders.value = next
        }
    },
)

function commentCount(filePath: string | null | undefined): number {
    if (!filePath) return 0
    return props.commentCount(filePath)
}

function threadCount(filePath: string | null | undefined): number {
    if (!filePath) return 0
    return props.threadCount(filePath)
}

function countLabel(count: number, noun: string): string {
    return `${count} ${noun}${count === 1 ? '' : 's'}`
}
</script>

<style scoped>
.retained-file-list {
    width: 100%;
    min-width: 0;
}

.retained-file-list-empty {
    color: var(--color-text-muted);
    font-style: italic;
    padding: 1rem 0;
}

.retained-file-tree {
    display: flex;
    flex-direction: column;
    gap: 1px;
    width: 100%;
}

.retained-tree-node {
    display: flex;
    flex-direction: column;
    width: 100%;
    min-width: 0;
}

.retained-folder-header {
    display: flex;
    align-items: center;
    gap: 0.1rem;
    width: 100%;
    border-radius: var(--radius-md);
    transition: background 0.1s ease;
}

.retained-folder-header:hover {
    background: rgba(255, 255, 255, 0.06);
}

.retained-folder--active {
    background: rgba(255, 255, 255, 0.03);
}

.retained-folder--selected {
    background: var(--color-accent-soft);
}

.retained-folder-toggle,
.retained-tree-folder-btn {
    appearance: none;
    display: flex;
    align-items: center;
    border: none;
    background: transparent;
    color: var(--color-accent);
    cursor: pointer;
    border-radius: var(--radius-sm);
}

.retained-folder-toggle {
    flex: 0 0 auto;
    justify-content: center;
    width: 1.3rem;
    height: 1.6rem;
    padding: 0;
}

.retained-tree-folder-btn {
    flex: 1 1 auto;
    min-width: 0;
    gap: 0.3rem;
    padding: 0.3rem 0.4rem 0.3rem 0.1rem;
    font-size: 0.78rem;
    font-weight: 700;
    text-align: left;
}

.retained-folder-toggle:focus-visible,
.retained-tree-folder-btn:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: -2px;
}

.retained-folder-chevron {
    opacity: 0.6;
    transition: transform 0.15s ease;
}

.retained-folder-chevron.collapsed {
    transform: rotate(-90deg);
}

.retained-folder-icon {
    color: var(--color-accent);
    opacity: 0.9;
}

.retained-folder-name {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.retained-file-row {
    display: flex;
    align-items: center;
    width: 100%;
    min-width: 0;
}

/* The button shrinks in a narrow file pane, so the review checkbox beside it stays visible: the file name truncates to a
   few characters, and badges that still do not fit are clipped at the edge of the button. */
.retained-file-item {
    appearance: none;
    display: flex;
    flex: 1 1 auto;
    align-items: center;
    gap: 0.5rem;
    width: 100%;
    min-width: 0;
    overflow: hidden;
    padding: 0.3rem 0.5rem;
    border: none;
    background: transparent;
    color: var(--color-text);
    text-align: left;
    cursor: pointer;
    border-radius: var(--radius-md);
    transition: background 0.1s ease;
}

.retained-file-item:hover {
    background: rgba(255, 255, 255, 0.04);
}

.retained-file-item--active {
    background: rgba(34, 211, 238, 0.12);
}

.retained-file-name {
    flex: 1;
    min-width: 2.5rem;
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.82rem;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.retained-file-badges {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    flex: 0 0 auto;
}

.retained-file-item--reviewed .retained-file-name,
.retained-file-item--reviewed .change-kind-mark {
    opacity: 0.55;
}

.retained-file-outdated {
    padding: 0.15rem;
    border-radius: var(--radius-sm);
    background: var(--color-warning-soft);
    color: var(--color-warning);
}

.retained-file-count {
    display: inline-flex;
    align-items: center;
    gap: 0.15rem;
    color: var(--color-text-muted);
    font-size: 0.72rem;
    font-weight: 600;
    font-variant-numeric: tabular-nums;
}

.retained-file-count--findings {
    color: var(--color-warning);
}

.retained-file-count--comments {
    color: var(--color-suggestion, var(--color-accent));
}

/* A folder checkbox marks every file of the folder. With a pointer that can hover, the box of a folder without a
   reviewed file shows while the pointer is over the row or the box has the focus, so the tree shows one box per file.
   The hidden box takes no pointer input, so a tap on a device with touch and a hovering pointer does not mark the
   folder through a box that the user cannot see. The keyboard still reaches it. */
@media (hover: hover) {
    .retained-folder-mark--idle {
        opacity: 0;
        pointer-events: none;
    }

    .retained-folder-header:hover .retained-folder-mark--idle,
    .retained-folder-mark--idle:focus-visible {
        opacity: 1;
        pointer-events: auto;
    }
}
</style>
