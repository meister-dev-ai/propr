<!-- Copyright (c) Andreas Rain. -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <article class="browser-diff-section" data-testid="browser-diff-section" :data-diff-file-path="file.filePath ?? ''">
        <header class="browser-diff-section-header">
            <v-icon size="small" class="browser-diff-section-icon" :icon="iconForChangeType(file.changeType)" />
            <button
                type="button"
                class="browser-diff-section-path"
                data-testid="diff-file-path"
                :title="`Show only ${file.filePath ?? ''}`"
                @click="emit('select-file')"
            >
                <span v-if="directory" class="browser-diff-section-dir">{{ directory }}/</span><span class="browser-diff-section-name">{{ name }}</span>
            </button>
            <span v-if="file.changeType" class="chip chip-sm chip-accent browser-diff-section-change">{{ file.changeType }}</span>
            <span v-if="findingCount > 0" class="chip chip-sm chip-warning" :title="`${findingCount} finding(s)`">
                <v-icon size="x-small" icon="mdi-alert-circle-outline" />{{ findingCount }}
            </span>
            <span v-if="commentCount > 0" class="chip chip-sm chip-suggestion" :title="`${threads.length} thread(s), ${commentCount} comment(s)`">
                <v-icon size="x-small" icon="mdi-comment-text-outline" />{{ commentCount }}
            </span>
        </header>
        <JobProtocolDiffViewer
            :file-result-id="file.filePath ?? null"
            :diff="entry?.diff ?? null"
            :loading="!entry || entry.loading"
            :diff-error="entry?.error ?? null"
            :on-retry="() => emit('retry')"
            :inline-threads="inlineThreads"
            :layout="layout"
            :show-file-header="false"
            scroll-mode="content"
            @update:anchored-ids="onAnchoredIdsChange"
        >
            <template #thread="{ thread }">
                <RetainedInlineThread :thread="(thread.payload as RetainedThread)" :client-id="clientId" :findings="findings" />
            </template>
        </JobProtocolDiffViewer>
        <template v-if="settled && unanchoredThreads.length > 0">
            <h4 class="browser-diff-section-subhead">Unanchored comments</h4>
            <RetainedThreadPanel :threads="unanchoredThreads" :client-id="clientId" :findings="findings" />
        </template>
    </article>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue'
import JobProtocolDiffViewer, { type DiffLayout, type InlineDiffThread } from '@/features/job-protocol/components/JobProtocolDiffViewer.vue'
import type { RetainedDiffEntry } from '@/features/reviews/composables/useRetainedDiffCache'
import type { RetainedFile, RetainedThread } from '@/features/reviews/composables/useRetainedPrData'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import RetainedInlineThread from './RetainedInlineThread.vue'
import RetainedThreadPanel from './RetainedThreadPanel.vue'

const props = withDefaults(defineProps<{
    file: RetainedFile
    entry?: RetainedDiffEntry | null
    /** The retained threads anchored to this file. */
    threads: RetainedThread[]
    clientId: string
    layout: DiffLayout
    findings?: CodeInsightFinding[]
    findingCount?: number
    commentCount?: number
}>(), { entry: null, findings: () => [], findingCount: 0, commentCount: 0 })

const emit = defineEmits<{
    (event: 'retry'): void
    (event: 'select-file'): void
}>()

const anchoredThreadIds = ref<Set<string>>(new Set())

const segments = computed(() => (props.file.filePath ?? '').replaceAll('\\', '/').split('/').filter(Boolean))
const name = computed(() => segments.value[segments.value.length - 1] ?? props.file.filePath ?? '')
const directory = computed(() => segments.value.slice(0, -1).join('/'))

// Until the diff request has finished, no thread can be anchored, so the fallback list stays hidden while loading.
const settled = computed(() => !!props.entry && !props.entry.loading)

function threadKey(thread: RetainedThread, index: number): string { return thread.threadId ?? 'thread-' + index }
const inlineThreads = computed<InlineDiffThread<RetainedThread>[]>(() =>
    props.threads.map((thread, index) => ({ id: threadKey(thread, index), line: thread.line, payload: thread })))
const unanchoredThreads = computed(() =>
    props.threads.filter((thread, index) => !anchoredThreadIds.value.has(threadKey(thread, index))))
function onAnchoredIdsChange(ids: string[]): void { anchoredThreadIds.value = new Set(ids) }

function iconForChangeType(changeType: string | null | undefined): string {
    switch ((changeType ?? '').toLowerCase()) {
        case 'added':
            return 'mdi-file-plus-outline'
        case 'deleted':
            return 'mdi-file-remove-outline'
        case 'renamed':
            return 'mdi-file-move-outline'
        case 'copied':
            return 'mdi-file-multiple-outline'
        default:
            return 'mdi-file-document-outline'
    }
}
</script>

<style scoped>
.browser-diff-section {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    min-width: 0;
}

.browser-diff-section + .browser-diff-section {
    margin-top: 1rem;
}

/* The header stays at the top of the scrolling diff pane while the file's diff passes beneath it. */
.browser-diff-section-header {
    position: sticky;
    top: 0;
    z-index: 3;
    display: flex;
    align-items: center;
    gap: 0.45rem;
    min-width: 0;
    padding: 0.4rem 0.6rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}

.browser-diff-section-icon {
    flex: 0 0 auto;
    color: var(--color-accent);
}

.browser-diff-section-path {
    appearance: none;
    flex: 1 1 auto;
    min-width: 0;
    padding: 0;
    border: 0;
    background: transparent;
    color: var(--color-text);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.8rem;
    text-align: left;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    cursor: pointer;
}

.browser-diff-section-path:hover .browser-diff-section-name {
    text-decoration: underline;
}

.browser-diff-section-path:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: 2px;
}

.browser-diff-section-dir {
    color: var(--color-text-muted);
}

.browser-diff-section-name {
    font-weight: 600;
}

.browser-diff-section-change {
    text-transform: uppercase;
    letter-spacing: 0.04em;
}

.browser-diff-section .chip {
    flex: 0 0 auto;
    gap: 0.2rem;
}

.browser-diff-section-subhead {
    margin: 0.5rem 0 0.25rem;
    font-size: 0.8rem;
    color: var(--color-text-muted);
}

.browser-diff-section :deep(.retained-inline-thread) {
    max-width: calc(100cqi - 1.5rem);
}
</style>
