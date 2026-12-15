<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <article
        class="browser-diff-section"
        :class="{ 'is-collapsed': collapsed }"
        data-testid="browser-diff-section"
        :data-diff-file-path="file.filePath ?? ''"
        :data-collapsed="collapsed ? '' : undefined"
    >
        <header class="browser-diff-section-header" data-testid="browser-diff-section-header">
            <button
                v-if="reviewed"
                type="button"
                class="browser-diff-section-collapse"
                data-testid="diff-file-collapse"
                :aria-expanded="!collapsed"
                :aria-label="`${collapsed ? 'Show' : 'Hide'} the diff of ${file.filePath ?? ''}`"
                :title="`${collapsed ? 'Show' : 'Hide'} the diff of ${file.filePath ?? ''}`"
                @click="emit('toggle-collapsed')"
            >
                <v-icon size="small" icon="mdi-chevron-down" class="browser-diff-section-chevron" :class="{ collapsed }" />
            </button>
            <ChangeKindMark :change-type="file.changeType" class="browser-diff-section-icon" data-testid="diff-file-change-type" />
            <div class="browser-diff-section-title">
                <button
                    type="button"
                    class="browser-diff-section-path"
                    data-testid="diff-file-path"
                    :title="`Show only ${file.filePath ?? ''}`"
                    @click="emit('select-file')"
                >
                    <span v-if="directory" class="browser-diff-section-dir">{{ directory }}/</span><span class="browser-diff-section-name">{{ name }}</span>
                </button>
                <span
                    v-if="originalPath"
                    class="browser-diff-section-from"
                    data-testid="diff-file-original-path"
                    :title="`Renamed from ${originalPath}`"
                >from {{ originalPath }}</span>
            </div>
            <div
                v-if="markdownRenderable && !collapsed"
                class="browser-diff-section-views"
                role="group"
                :aria-label="`View of ${file.filePath ?? ''}`"
                data-testid="markdown-view-switch"
            >
                <button
                    v-for="view in MARKDOWN_VIEWS"
                    :key="view.id"
                    type="button"
                    :class="{ 'is-active': shownView === view.id }"
                    :aria-pressed="shownView === view.id"
                    :title="view.title"
                    :data-testid="`markdown-view-${view.id}`"
                    @click="emit('update:markdown-view', view.id)"
                >{{ view.label }}</button>
            </div>
            <span
                v-if="file.additions != null || file.deletions != null"
                class="browser-diff-section-counts"
                data-testid="diff-file-counts"
                :aria-label="countsLabel"
                :title="countsLabel"
            >
                <span v-if="file.additions != null" class="browser-diff-section-added">+{{ file.additions }}</span>
                <span v-if="file.deletions != null" class="browser-diff-section-deleted">−{{ file.deletions }}</span>
            </span>
            <span
                v-if="findingCount > 0"
                class="browser-diff-section-count browser-diff-section-count--findings"
                :title="countLabel(findingCount, 'finding')"
                data-testid="diff-file-finding-count"
            >
                <v-icon size="x-small" icon="mdi-alert-circle-outline" />{{ findingCount }}
            </span>
            <span
                v-if="commentCount > 0"
                class="browser-diff-section-count browser-diff-section-count--comments"
                :title="`${countLabel(threads.length, 'thread')}, ${countLabel(commentCount, 'comment')}`"
                data-testid="diff-file-comment-count"
            >
                <v-icon size="x-small" icon="mdi-comment-text-outline" />{{ commentCount }}
            </span>
            <span
                v-if="outdated"
                class="chip chip-sm chip-warning browser-diff-section-outdated"
                data-testid="diff-file-outdated"
                title="You marked this file as reviewed, and it changed since then."
            >
                <v-icon size="x-small" icon="mdi-history" />Changed since your review
            </span>
            <a
                v-if="providerUrl"
                :href="providerUrl"
                target="_blank"
                rel="noopener noreferrer"
                class="browser-diff-section-link"
                data-testid="diff-file-provider-link"
                :title="`Open ${file.filePath ?? ''} at the provider`"
                :aria-label="`Open ${file.filePath ?? ''} at the provider`"
            ><v-icon size="small" icon="mdi-open-in-new" /></a>
            <span v-if="reviewed" class="browser-diff-section-reviewed" title="You marked this file as reviewed." data-testid="diff-file-reviewed">
                <v-icon size="x-small" icon="mdi-check" /><span class="browser-diff-section-reviewed-text">Reviewed</span>
            </span>
            <ReviewMarkCheckbox
                v-if="marks && file.filePath"
                :state="reviewed ? 'all' : 'none'"
                :path="file.filePath"
                :disabled="!marks.canMark()"
                @toggle="marks.toggle([file.filePath ?? ''], $event)"
            />
        </header>
        <template v-if="!collapsed">
            <!--
                A line composer stands above the diff while the diff cannot show it at its line: after new commits removed
                the line, until the user chooses a line, or while the shown diff does not hold the line.
            -->
            <div v-if="composerAboveDiff" class="browser-diff-section-composer" data-testid="line-composer-unplaced">
                <p v-if="composer?.placed && showRendered" class="browser-diff-section-composer-note" data-testid="line-composer-rendered">
                    The source diff shows the line of this draft.
                </p>
                <p v-else-if="composer?.placed" class="browser-diff-section-composer-note" data-testid="line-composer-outside-diff">
                    The shown diff does not include the line of this draft.
                </p>
                <slot name="line-composer" :file="file" />
            </div>
            <p v-if="markdownTooLarge" class="browser-diff-section-composer-note" data-testid="markdown-too-large">
                ProPR shows the source diff of this file, because its Markdown diff is too large to render.
            </p>
            <template v-if="showRendered">
                <MarkdownDiffView
                    :hunks="hunks"
                    :mode="shownView === 'result' ? 'result' : 'changes'"
                    :deleted="file.changeType?.toLowerCase() === 'deleted'"
                    :old-context="oldMarkdownContext"
                    :new-context="newMarkdownContext"
                />
                <template v-if="threads.length > 0 || pendingComments.length > 0">
                    <h4 class="browser-diff-section-subhead">Comments on this file</h4>
                    <div v-for="pending in pendingComments" :key="pending.id" class="browser-diff-section-pending" data-testid="rendered-pending-comment">
                        <span class="browser-diff-section-pending-line" data-testid="rendered-pending-line">{{ pendingLines(pending) }}</span>
                        <slot name="pending-line-comment" :id="pending.id" />
                    </div>
                    <RetainedThreadPanel
                        v-if="threads.length > 0"
                        :threads="threads"
                        :client-id="clientId"
                        :findings="findings"
                        :image-base="imageBase"
                        :own-login="ownLogin"
                        :editing-comment="editingComment"
                    >
                        <template v-if="$slots['thread-status']" #status="scope">
                            <slot name="thread-status" v-bind="scope" />
                        </template>
                        <template v-if="$slots['thread-actions']" #actions="scope">
                            <slot name="thread-actions" v-bind="scope" />
                        </template>
                        <template v-if="$slots['comment-actions']" #comment-actions="scope">
                            <slot name="comment-actions" v-bind="scope" />
                        </template>
                        <template v-if="$slots['comment-editor']" #comment-editor="scope">
                            <slot name="comment-editor" v-bind="scope" />
                        </template>
                    </RetainedThreadPanel>
                </template>
            </template>
            <JobProtocolDiffViewer
                v-else
                :file-result-id="file.filePath ?? null"
                :diff="entry?.diff ?? null"
                :loading="!entry || entry.loading"
                :diff-error="entry?.error ?? null"
                :on-retry="() => emit('retry')"
                :inline-threads="inlineThreads"
                :layout="layout"
                :wrap="wrap"
                :loading-text="diffLoadingText"
                :show-file-header="false"
                :line-comments="linesTakeComments"
                scroll-mode="content"
                @update:anchored-ids="onAnchoredIdsChange"
                @comment-line="onCommentLine"
            >
                <template #thread="{ thread }">
                    <template v-if="itemOf(thread.payload).kind === 'composer'">
                        <div class="browser-diff-inline-composer">
                            <slot name="line-composer" :file="file" />
                        </div>
                    </template>
                    <template v-else-if="itemOf(thread.payload).kind === 'pending'">
                        <slot name="pending-line-comment" :id="(itemOf(thread.payload) as PendingItem).id" />
                    </template>
                    <RetainedInlineThread
                        v-else
                        :thread="(itemOf(thread.payload) as ThreadItem).thread"
                        :client-id="clientId"
                        :findings="findings"
                        :image-base="imageBase"
                        :own-login="ownLogin"
                        :editing-comment="editingComment"
                    >
                        <template v-if="$slots['thread-status']" #status="scope">
                            <slot name="thread-status" v-bind="scope" />
                        </template>
                        <template v-if="$slots['thread-actions']" #actions="scope">
                            <slot name="thread-actions" v-bind="scope" />
                        </template>
                        <template v-if="$slots['comment-actions']" #comment-actions="scope">
                            <slot name="comment-actions" v-bind="scope" />
                        </template>
                        <template v-if="$slots['comment-editor']" #comment-editor="scope">
                            <slot name="comment-editor" v-bind="scope" />
                        </template>
                    </RetainedInlineThread>
                </template>
            </JobProtocolDiffViewer>
            <template v-if="!showRendered && settled && (unanchoredThreads.length > 0 || unanchoredPending.length > 0)">
                <h4 class="browser-diff-section-subhead">Unanchored comments</h4>
                <div v-for="pending in unanchoredPending" :key="pending.id" class="browser-diff-section-pending" data-testid="unanchored-pending-comment">
                    <span class="browser-diff-section-pending-line">{{ pendingLines(pending) }}</span>
                    <slot name="pending-line-comment" :id="pending.id" />
                </div>
                <RetainedThreadPanel
                    v-if="unanchoredThreads.length > 0"
                    :threads="unanchoredThreads"
                    :client-id="clientId"
                    :findings="findings"
                    :image-base="imageBase"
                    :own-login="ownLogin"
                    :editing-comment="editingComment"
                >
                    <template v-if="$slots['thread-status']" #status="scope">
                        <slot name="thread-status" v-bind="scope" />
                    </template>
                    <template v-if="$slots['thread-actions']" #actions="scope">
                        <slot name="thread-actions" v-bind="scope" />
                    </template>
                    <template v-if="$slots['comment-actions']" #comment-actions="scope">
                        <slot name="comment-actions" v-bind="scope" />
                    </template>
                    <template v-if="$slots['comment-editor']" #comment-editor="scope">
                        <slot name="comment-editor" v-bind="scope" />
                    </template>
                </RetainedThreadPanel>
            </template>
        </template>
    </article>
</template>

<script setup lang="ts">
import { computed, provide, ref, shallowRef, watch } from 'vue'
import JobProtocolDiffViewer, { type DiffLayout, type InlineDiffThread } from '@/features/job-protocol/components/JobProtocolDiffViewer.vue'
import { isMarkdownPath, MAXIMUM_RENDERED_DIFF, type MarkdownAddressResolver, type MarkdownView } from '@/features/reviews/markdownDiff'
import { DIFF_LINES } from '@/features/reviews/suggestedChange'
import { diffHunks, newSideLines } from '@/features/reviews/unifiedDiff'
import type { DiffLineTarget } from '@/features/job-protocol/components/diffLineAnchor'
import type { BrowserLineComments, BrowserPendingLineComment } from '@/features/reviews/browserLineComments'
import { threadLines, type DisplayThread } from '@/features/reviews/threadDisplay'
import { normalizeFilePath } from './reviewBrowserFindings'
import type { RetainedDiffEntry } from '@/features/reviews/composables/useRetainedDiffCache'
import type { BrowserFile, RetainedThread } from '@/features/reviews/composables/useRetainedPrData'
import type { CommentImageBase, PostedCommentContext } from '@/features/reviews/postedCommentMarkdown'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import type { BrowserReviewMarks } from '@/features/reviews/browserReviewMarks'
import MarkdownDiffView from './MarkdownDiffView.vue'
import RetainedInlineThread from './RetainedInlineThread.vue'
import RetainedThreadPanel from './RetainedThreadPanel.vue'
import ChangeKindMark from './ChangeKindMark.vue'
import ReviewMarkCheckbox from './ReviewMarkCheckbox.vue'

const props = withDefaults(defineProps<{
    file: BrowserFile
    entry?: RetainedDiffEntry | null
    /** The retained threads anchored to this file. */
    threads: RetainedThread[]
    clientId: string
    layout: DiffLayout
    /** Wraps long lines at the width of the diff. */
    wrap?: boolean
    /** The address of the file on the provider, or null when there is none. */
    providerUrl?: string | null
    /** The text of the loading state of the diff. */
    diffLoadingText?: string
    findings?: CodeInsightFinding[]
    findingCount?: number
    commentCount?: number
    /** The provider addresses against which images without a host resolve. */
    imageBase?: CommentImageBase | null
    /** The reviewed marks of the user. Without them the header shows no checkbox. */
    marks?: BrowserReviewMarks | null
    /** True when the section shows its header alone, without the diff. */
    collapsed?: boolean
    /** The comments of the user on lines. Without them the diff offers no comments on lines. */
    lineComments?: BrowserLineComments | null
    /** The account of the user at the provider; the comments of this account carry the mark You. */
    ownLogin?: string | null
    /** The comment whose text the user edits; the comment-editor slot stands in place of its text. */
    editingComment?: { threadId: string; commentId: string } | null
    /** The view of a Markdown file: its changes in the rendered text, the rendered text after the change, or the source diff. */
    markdownView?: MarkdownView
    /** Resolves the relative links and images of a Markdown file; without it they show as text. */
    markdownAddress?: MarkdownAddressResolver | null
}>(), {
    entry: null,
    wrap: false,
    providerUrl: null,
    diffLoadingText: 'Loading reviewed diff…',
    findings: () => [],
    findingCount: 0,
    commentCount: 0,
    imageBase: null,
    marks: null,
    collapsed: false,
    lineComments: null,
    ownLogin: null,
    editingComment: null,
    markdownView: 'changes',
    markdownAddress: null,
})

const emit = defineEmits<{
    (event: 'retry'): void
    (event: 'select-file'): void
    (event: 'toggle-collapsed'): void
    (event: 'update:markdown-view', view: MarkdownView): void
}>()

const MARKDOWN_VIEWS: { id: MarkdownView; label: string; title: string }[] = [
    { id: 'changes', label: 'Changes', title: 'Show the rendered Markdown with the changed words marked' },
    { id: 'result', label: 'Result', title: 'Show the rendered Markdown after the change' },
    { id: 'source', label: 'Source', title: 'Show the diff of the Markdown source' },
]

const reviewed = computed(() => !!props.file.filePath && !!props.marks?.isReviewed(props.file.filePath))
const outdated = computed(() => !!props.file.filePath && !!props.marks?.isOutdated(props.file.filePath))

const anchoredThreadIds = ref<Set<string>>(new Set())

const segments = computed(() => (props.file.filePath ?? '').replaceAll('\\', '/').split('/').filter(Boolean))
const name = computed(() => segments.value[segments.value.length - 1] ?? props.file.filePath ?? '')
const directory = computed(() => segments.value.slice(0, -1).join('/'))
const originalPath = computed(() => props.file.originalPath && props.file.originalPath !== props.file.filePath ? props.file.originalPath : null)

function lines(count: number, verb: string): string {
    return `${count} ${count === 1 ? 'line' : 'lines'} ${verb}`
}
const countsLabel = computed(() => [
    props.file.additions != null ? lines(props.file.additions, 'added') : null,
    props.file.deletions != null ? lines(props.file.deletions, 'removed') : null,
].filter(Boolean).join(', '))

// Until the diff request has finished, no thread can be anchored, so the fallback list stays hidden while loading.
const settled = computed(() => !!props.entry && !props.entry.loading)

// The diff holds three kinds of inline items: the threads of the file, the line composer and the comments on lines that
// the conversation does not list yet.
interface ThreadItem { kind: 'thread'; thread: RetainedThread }
interface ComposerItem { kind: 'composer' }
interface PendingItem { kind: 'pending'; id: number | string }
type InlineItem = ThreadItem | ComposerItem | PendingItem
const COMPOSER_ID = 'line-composer'

function itemOf(payload: unknown): InlineItem { return payload as InlineItem }
function threadKey(thread: RetainedThread, index: number): string { return thread.threadId ?? 'thread-' + index }

function pendingKey(id: number | string): string { return `pending-${id}` }

const linesTakeComments = computed(() => !!props.lineComments?.enabled(props.file))
const composer = computed(() => {
    const open = props.lineComments?.composer()
    return open && normalizeFilePath(open.path) === normalizeFilePath(props.file.filePath) ? open : null
})
// A composer of an earlier revision is placed only at a line with the text that the user chose.
const revisionChanged = computed(() => !!composer.value && !!props.file.revisionKey && composer.value.revisionKey !== props.file.revisionKey)

// The composer as an inline item. After new commits it anchors only where its lines hold the text that the user chose.
const composerItem = computed<InlineDiffThread<InlineItem> | null>(() => {
    const open = composer.value
    if (!open?.placed) return null
    const checked = revisionChanged.value
    return {
        id: COMPOSER_ID,
        line: open.line,
        side: open.side,
        text: checked ? open.text : null,
        rangeTexts: checked ? open.rangeTexts ?? null : null,
        payload: { kind: 'composer' },
    }
})
// The place at which the viewer anchors the composer. A report of the viewer applies to the composer while the place
// stays the same.
const composerPlace = computed(() => {
    const item = composerItem.value
    return item ? JSON.stringify([item.side, item.line, item.text, item.rangeTexts]) : null
})

const inlineThreads = computed<InlineDiffThread<InlineItem>[]>(() => {
    const items: InlineDiffThread<InlineItem>[] = props.threads.map((thread, index) => {
        const shown = thread as DisplayThread
        const old = shown.line == null && shown.oldLine != null
        return { id: threadKey(thread, index), line: old ? shown.oldLine : shown.line, side: old ? 'old' : 'new', payload: { kind: 'thread', thread } }
    })
    for (const entry of props.lineComments?.pending(props.file.filePath ?? '') ?? []) {
        items.push({ id: pendingKey(entry.id), line: entry.line, side: entry.side, payload: { kind: 'pending', id: entry.id } })
    }
    if (composerItem.value) items.push(composerItem.value)
    return items
})
// The viewer reports anchored items only for a diff that it shows, so after a failed reload no item stands at a line.
const isAnchored = (id: string) => diffShown.value && anchoredThreadIds.value.has(id)
const unanchoredThreads = computed(() => props.threads.filter((thread, index) => !isAnchored(threadKey(thread, index))))
const unanchoredPending = computed(() =>
    (props.lineComments?.pending(props.file.filePath ?? '') ?? []).filter((pending) => !isAnchored(pendingKey(pending.id))))
const diffShown = computed(() => settled.value && !props.entry?.error && props.entry?.diff?.availability === 'Available' && !!props.entry.diff.unifiedDiff)
const hunks = computed(() => (diffShown.value ? diffHunks(props.entry?.diff?.unifiedDiff) : []))
// A suggested change in a thread of the file shows the lines that it replaces, when the shown diff holds them.
provide(DIFF_LINES, computed(() => newSideLines(hunks.value)))

// A Markdown file shows its diff rendered, unless the user chose the source diff or the diff is too large to render.
const markdown = computed(() => isMarkdownPath(props.file.filePath))
const markdownTooLarge = computed(() => markdown.value && diffShown.value && (props.entry?.diff?.unifiedDiff?.length ?? 0) > MAXIMUM_RENDERED_DIFF)
const markdownRenderable = computed(() => markdown.value && !markdownTooLarge.value && hunks.value.length > 0)
const shownView = computed(() => (markdownRenderable.value ? props.markdownView : 'source'))
const showRendered = computed(() => shownView.value !== 'source')
const pendingComments = computed(() => (showRendered.value ? props.lineComments?.pending(props.file.filePath ?? '') ?? [] : []))
// The rendered Markdown has no lines, so a pending comment in the list below it shows its line, as the threads do.
function pendingLines(pending: BrowserPendingLineComment): string | null {
    return threadLines(pending.side === 'old' ? { line: null, oldLine: pending.line } : { line: pending.line })
}
// The rendering of each side resolves the relative links and images of the file at the commit of that side. The
// contexts are computed, so the rendered Markdown renders again only when the file, its diff or the resolver changes.
function markdownContext(side: 'old' | 'new'): PostedCommentContext {
    const resolve = props.markdownAddress
    const file = props.file
    return {
        images: props.imageBase,
        relativeAddress: (address, kind) => resolve?.(file, side, address, kind) ?? null,
    }
}
const oldMarkdownContext = computed(() => markdownContext('old'))
const newMarkdownContext = computed(() => markdownContext('new'))
// The place of the composer and the diff for which the viewer last reported the anchored items. A composer counts as
// outside its line only once the viewer has drawn the shown diff with the composer at its current place, so it does not
// leave its line while the viewer draws.
const anchoredFor = shallowRef<{ place: string | null; diff: unknown } | null>(null)
// A composer whose line the shown diff does not hold, for example in a comparison with an earlier commit, stands above
// the diff, so its draft stays readable and can be cancelled.
const composerOutsideDiff = computed(() => {
    if (!composer.value?.placed || !settled.value) return false
    if (!diffShown.value) return true
    const report = anchoredFor.value
    return !!report && report.place === composerPlace.value && report.diff === (props.entry?.diff ?? null) && !anchoredThreadIds.value.has(COMPOSER_ID)
})
// The rendered Markdown has no lines, so a composer of a Markdown file stands above it.
const composerAboveDiff = computed(() => !!composer.value && (!composer.value.placed || composerOutsideDiff.value || showRendered.value))
// The section reports to the comments whether the composer of its file stands above the diff, so the next line that the
// user chooses takes the draft without the question whether to discard it.
watch(() => (composer.value ? composerAboveDiff.value : null), (outside) => {
    if (outside !== null) props.lineComments?.outside(outside)
}, { immediate: true })

// After new commits the composer of an earlier revision is checked against the new diff: it keeps its line when the
// line still holds the same text, and otherwise it stands above the diff until the user chooses a line.
function placeComposer(found: boolean): void {
    if (revisionChanged.value && props.file.revisionKey) props.lineComments?.place(props.file.revisionKey, found)
}
function onAnchoredIdsChange(ids: string[]): void {
    anchoredThreadIds.value = new Set(ids)
    anchoredFor.value = { place: composerPlace.value, diff: props.entry?.diff ?? null }
    if (diffShown.value) placeComposer(anchoredThreadIds.value.has(COMPOSER_ID))
}
watch(() => settled.value && !diffShown.value && revisionChanged.value, (unavailable) => {
    if (unavailable) placeComposer(false)
}, { immediate: true })
// The diff viewer checks the line of the composer against the diff of new commits, and the rendered Markdown has no
// lines. When new commits arrive while the composer of a Markdown file stands at a line of an earlier revision, the
// file therefore shows its source diff, where the viewer checks the line.
watch(() => !!composer.value?.placed && revisionChanged.value && showRendered.value, (unchecked) => {
    if (unchecked) emit('update:markdown-view', 'source')
}, { immediate: true })

function onCommentLine(target: DiffLineTarget): void {
    props.lineComments?.open(props.file, { ...target, startLine: null, startColumn: null, endColumn: null, quote: null, quoteNote: null, selectedLines: 0 })
}

function countLabel(count: number, noun: string): string {
    return `${count} ${noun}${count === 1 ? '' : 's'}`
}
</script>

<style scoped>
.browser-diff-section {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    min-width: 0;
}

.browser-diff-section-pending {
    display: flex;
    flex-direction: column;
    gap: 0.25rem;
    min-width: 0;
}

.browser-diff-section-pending-line {
    align-self: flex-start;
    color: var(--color-text-muted);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.75rem;
}

.browser-diff-section-composer {
    padding: 0 0.25rem;
}

.browser-diff-section-composer-note {
    margin: 0 0 0.35rem;
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.browser-diff-inline-composer {
    margin: 0.35rem 0.75rem 0.55rem;
    font-family: 'Inter', sans-serif;
    white-space: normal;
}

.browser-diff-section + .browser-diff-section {
    margin-top: 1rem;
}

/* A reviewed file without its diff shows the header alone, with a quieter title. */
.browser-diff-section.is-collapsed .browser-diff-section-title,
.browser-diff-section.is-collapsed .browser-diff-section-icon {
    opacity: 0.65;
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

.browser-diff-section-count {
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    gap: 0.15rem;
    font-size: 0.75rem;
    font-weight: 600;
    font-variant-numeric: tabular-nums;
}

.browser-diff-section-count--findings {
    color: var(--color-warning);
}

.browser-diff-section-count--comments {
    color: var(--color-suggestion, var(--color-accent));
}

.browser-diff-section-collapse {
    appearance: none;
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    justify-content: center;
    width: 1.4rem;
    height: 1.4rem;
    padding: 0;
    border: 0;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text-muted);
    cursor: pointer;
}

.browser-diff-section-collapse:hover {
    background: rgba(255, 255, 255, 0.06);
}

.browser-diff-section-collapse:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: 1px;
}

.browser-diff-section-chevron {
    transition: transform 0.15s ease;
}

.browser-diff-section-chevron.collapsed {
    transform: rotate(-90deg);
}

.browser-diff-section-outdated {
    flex: 0 0 auto;
    white-space: nowrap;
}

/* The checkbox beside it shows the mark as well, so the header shows only the check and keeps the word for screen
   readers. */
.browser-diff-section-reviewed {
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    color: var(--color-success);
}

.browser-diff-section-reviewed-text {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
}

.browser-diff-section-title {
    display: flex;
    flex: 1 1 auto;
    align-items: baseline;
    gap: 0.5rem;
    min-width: 0;
}

.browser-diff-section-path {
    appearance: none;
    flex: 0 1 auto;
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

.browser-diff-section-from {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    color: var(--color-text-muted);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.75rem;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.browser-diff-section-counts {
    display: inline-flex;
    flex: 0 0 auto;
    gap: 0.35rem;
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.75rem;
    font-weight: 600;
}

.browser-diff-section-added {
    color: var(--color-success);
}

.browser-diff-section-deleted {
    color: var(--color-danger);
}

.browser-diff-section-link {
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    justify-content: center;
    width: 1.5rem;
    height: 1.5rem;
    border-radius: var(--radius-sm);
    color: var(--color-text-muted);
    text-decoration: none;
}

.browser-diff-section-link:hover,
.browser-diff-section-link:focus-visible {
    background: rgba(255, 255, 255, 0.06);
    color: var(--color-accent);
}

/* The views of a Markdown file. The header keeps its height, so the control is as small as the chips beside it. */
.browser-diff-section-views {
    display: inline-flex;
    flex: 0 0 auto;
    padding: 1px;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    background: var(--color-muted-soft);
}

.browser-diff-section-views button {
    padding: 0.05rem 0.55rem;
    border: none;
    border-radius: var(--radius-pill);
    background: transparent;
    color: var(--color-text-muted);
    font: inherit;
    font-size: 0.72rem;
    font-weight: 600;
    cursor: pointer;
}

.browser-diff-section-views button.is-active {
    background: var(--color-accent-soft);
    color: var(--color-accent);
}

.browser-diff-section-views button:focus-visible {
    outline: 2px solid var(--color-accent);
    outline-offset: 1px;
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
</style>
