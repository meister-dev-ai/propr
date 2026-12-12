<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div ref="root" class="markdown-diff" data-testid="markdown-diff" :data-mode="mode" @click="followFragmentLink">
        <p v-if="!wholeFile" class="markdown-diff-note" data-testid="markdown-diff-partial">
            <v-icon size="x-small" icon="mdi-information-outline" />
            ProPR renders each changed part of the file on its own. Markdown that begins before a part, such as a list or a
            code block, can render differently in the whole file.
        </p>
        <p v-if="mode === 'result' && deleted" class="markdown-diff-message" data-testid="markdown-diff-deleted">
            The pull request deletes this file.
        </p>
        <template v-else>
            <section v-for="(part, index) in shownParts" :key="index" class="markdown-diff-part" data-testid="markdown-diff-part">
                <p v-if="!wholeFile" class="markdown-diff-lines" data-testid="markdown-diff-lines">{{ part.caption }}</p>
                <p v-if="part.message" class="markdown-diff-message" data-testid="markdown-diff-message">{{ part.message }}</p>
                <div v-else class="markdown-diff-body" data-testid="markdown-diff-body" v-html="part.html"></div>
            </section>
        </template>
    </div>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue'
import { compareRenderedMarkdown, holdsWholeFile, markdownParts, type MarkdownPart, type MarkdownView } from '@/features/reviews/markdownDiff'
import { renderMarkdownDocument, type PostedCommentContext } from '@/features/reviews/postedCommentMarkdown'
import type { DiffHunk } from '@/features/reviews/unifiedDiff'

const props = withDefaults(defineProps<{
    hunks: DiffHunk[]
    /** The changes marked in the rendered text, or the rendered text after the change. */
    mode?: Exclude<MarkdownView, 'source'>
    /** True for a file that the pull request deletes. */
    deleted?: boolean
    /** The context of the rendering of each side, with the resolution of relative links and images. */
    oldContext?: PostedCommentContext | null
    newContext?: PostedCommentContext | null
}>(), { mode: 'changes', deleted: false, oldContext: null, newContext: null })

interface ShownPart {
    caption: string
    html: string
    /** A text in place of the rendering, or an empty string. */
    message: string
}

const wholeFile = computed(() => holdsWholeFile(props.hunks))
const parts = computed(() => markdownParts(props.hunks))

function caption(part: MarkdownPart): string {
    const range = part.newLines ?? part.oldLines
    if (!range) return ''
    const name = part.newLines ? 'Line' : 'Old line'
    return range.first === range.last ? `${name} ${range.first}` : `${name}s ${range.first}–${range.last}`
}

// Both sides keep their relative addresses for the comparison, so an unchanged image compares as unchanged although the
// two sides resolve it at different commits. The comparison resolves them afterwards, each at the commit of its side.
const keepAddress = (address: string) => address
const resolvesAddresses = computed(() => !!props.oldContext?.relativeAddress || !!props.newContext?.relativeAddress)
function resolveAddress(side: 'old' | 'new', address: string, kind: 'link' | 'image'): string | null {
    return (side === 'old' ? props.oldContext : props.newContext)?.relativeAddress?.(address, kind) ?? null
}

function changesOf(part: MarkdownPart): ShownPart {
    const keep = resolvesAddresses.value ? keepAddress : null
    const comparison = compareRenderedMarkdown(
        renderMarkdownDocument(part.before, { ...props.oldContext, relativeAddress: keep }),
        renderMarkdownDocument(part.after, { ...props.newContext, relativeAddress: keep }),
        keep ? resolveAddress : undefined,
    )
    return {
        caption: caption(part),
        html: comparison.html,
        message: comparison.changed ? '' : 'The change does not alter the rendered Markdown of this part.',
    }
}

// A part without lines on the new side holds removed lines only. A part with lines can still render empty, such as a
// part that holds an HTML comment.
function resultOf(part: MarkdownPart): ShownPart {
    const html = renderMarkdownDocument(part.after, props.newContext ?? undefined)
    const empty = part.newLines ? 'This part has no rendered Markdown.' : 'The change removes this part.'
    return { caption: caption(part), html, message: html.trim() ? '' : empty }
}

const shownParts = computed(() => parts.value.map(part => (props.mode === 'result' ? resultOf(part) : changesOf(part))))

const root = ref<HTMLElement | null>(null)

function fragmentOf(link: Element): string {
    const fragment = link.getAttribute('href')?.slice(1) ?? ''
    try {
        return decodeURIComponent(fragment)
    } catch {
        return fragment
    }
}

// A fragment link of the file, such as an entry of its table of contents, scrolls to the heading with that id in this
// file. The page can show several Markdown files and comments with headings of the same name, so the heading is looked
// up in this file only, and the address of the page does not change. A heading outside the shown parts is not found,
// and the link then does nothing.
function followFragmentLink(event: MouseEvent): void {
    const link = event.target instanceof Element ? event.target.closest('a[href^="#"]') : null
    if (!link || !root.value?.contains(link)) return
    event.preventDefault()
    const id = fragmentOf(link)
    const heading = [...root.value.querySelectorAll('[id]')].find(element => element.id === id)
    heading?.scrollIntoView?.({ block: 'start' })
}
</script>

<style scoped>
.markdown-diff {
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
    min-width: 0;
}

.markdown-diff-note {
    display: flex;
    align-items: baseline;
    gap: 0.35rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.78rem;
}

.markdown-diff-part {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    min-width: 0;
}

.markdown-diff-lines {
    margin: 0;
    color: var(--color-text-muted);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.72rem;
}

.markdown-diff-message {
    margin: 0;
    padding: 0.6rem 0.9rem;
    border: 1px dashed var(--color-border);
    border-radius: var(--radius-lg);
    color: var(--color-text-muted);
    font-size: 0.85rem;
}

/* The rendered text stands in a frame like the source diff. Wide tables, code blocks and images scroll or shrink inside it. */
.markdown-diff-body {
    min-width: 0;
    padding: 0.85rem 1.1rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    background: var(--color-bg);
    color: var(--color-text);
    font-size: 0.9rem;
    line-height: 1.6;
    overflow-wrap: anywhere;
}

.markdown-diff-body :deep(> :first-child) {
    margin-top: 0;
}

.markdown-diff-body :deep(> :last-child) {
    margin-bottom: 0;
}

.markdown-diff-body :deep(p),
.markdown-diff-body :deep(ul),
.markdown-diff-body :deep(ol),
.markdown-diff-body :deep(blockquote),
.markdown-diff-body :deep(pre),
.markdown-diff-body :deep(table) {
    margin: 0 0 0.75rem;
}

.markdown-diff-body :deep(ul),
.markdown-diff-body :deep(ol) {
    padding-left: 1.5rem;
}

.markdown-diff-body :deep(:is(h1, h2, h3, h4, h5, h6)) {
    margin: 1rem 0 0.5rem;
    font-weight: 700;
    line-height: 1.3;
}

.markdown-diff-body :deep(h1) {
    font-size: 1.45em;
}

/* A heading that a fragment link scrolls to stands below the sticky header of its file, which is about 2.5rem high. */
.markdown-diff-body :deep([id]) {
    scroll-margin-top: 3.5rem;
}

.markdown-diff-body :deep(h2) {
    font-size: 1.25em;
}

.markdown-diff-body :deep(h3) {
    font-size: 1.1em;
}

.markdown-diff-body :deep(:is(h4, h5, h6)) {
    font-size: 1em;
}

.markdown-diff-body :deep(code) {
    padding: 0.1rem 0.3rem;
    border-radius: var(--radius-xs);
    background: var(--color-muted-soft);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.85em;
}

.markdown-diff-body :deep(pre) {
    padding: 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    overflow-x: auto;
}

.markdown-diff-body :deep(pre code) {
    padding: 0;
    background: none;
    white-space: pre;
}

.markdown-diff-body :deep(blockquote) {
    padding: 0.4rem 0.75rem;
    border-radius: var(--radius-sm);
    background: var(--color-muted-soft);
    color: var(--color-text-muted);
}

.markdown-diff-body :deep(table) {
    display: block;
    width: max-content;
    max-width: 100%;
    overflow-x: auto;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    font-size: 0.85rem;
}

/* The global table rules (base.css) are sized for data tables, with capitalised headers. A table of a document keeps
   its header as written. */
.markdown-diff-body :deep(:is(th, td)) {
    padding: 0.3rem 0.6rem;
    vertical-align: top;
    background: transparent;
}

.markdown-diff-body :deep(th) {
    color: var(--color-text);
    font-size: inherit;
    font-weight: 600;
    letter-spacing: normal;
    text-transform: none;
}

.markdown-diff-body :deep(tr:last-child td) {
    border-bottom: none;
}

.markdown-diff-body :deep(img) {
    max-width: 100%;
}

.markdown-diff-body :deep(a) {
    color: var(--color-accent);
}

/* The blocks that the change leaves as they were stand back behind the changed blocks. */
.markdown-diff-body :deep(.md-diff-unchanged) {
    color: var(--color-text-muted);
}

.markdown-diff-body :deep(ins.md-diff-added),
.markdown-diff-body :deep(del.md-diff-removed) {
    border-radius: var(--radius-xs);
    color: var(--color-text);
}

.markdown-diff-body :deep(ins.md-diff-added) {
    background: var(--diff-added-mark);
    text-decoration: none;
}

/* The marked text of a link keeps the colour of the link, so a link in added text, such as an entry of a table of
   contents in an added file, reads as a link. */
.markdown-diff-body :deep(a ins.md-diff-added),
.markdown-diff-body :deep(a del.md-diff-removed) {
    color: inherit;
}

.markdown-diff-body :deep(del.md-diff-removed) {
    background: var(--diff-removed-mark);
    text-decoration: line-through;
}

/* An added or removed image, rule or line break has no text to mark, so a frame shows its change. */
.markdown-diff-body :deep(img.md-diff-added),
.markdown-diff-body :deep(hr.md-diff-added) {
    outline: 2px solid var(--color-success);
    outline-offset: 2px;
}

.markdown-diff-body :deep(img.md-diff-removed),
.markdown-diff-body :deep(hr.md-diff-removed) {
    outline: 2px solid var(--color-danger);
    outline-offset: 2px;
    opacity: 0.6;
}
</style>
