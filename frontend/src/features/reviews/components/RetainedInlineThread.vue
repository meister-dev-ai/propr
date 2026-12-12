<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div
        class="retained-inline-thread"
        data-testid="inline-thread"
        :data-line="thread.line ?? undefined"
        :data-old-line="thread.line == null ? thread.oldLine ?? undefined : undefined"
        :data-thread-id="thread.threadId ?? undefined"
    >
        <div class="retained-inline-thread-header">
            <i class="fi fi-rr-comment-alt" aria-hidden="true"></i>
            <span v-if="lines" class="retained-inline-thread-anchor monospace-value" data-testid="inline-thread-lines">
                {{ lines }}
            </span>
            <!-- The status slot lets the PR view turn the chip into a status control. -->
            <slot name="status" :thread="thread">
                <v-chip
                    v-if="thread.status"
                    size="x-small"
                    variant="tonal"
                    class="retained-inline-thread-status"
                    :class="statusClass(thread.status)"
                    data-testid="inline-thread-status"
                >
                    {{ thread.status }}
                </v-chip>
            </slot>
        </div>

        <ol class="retained-inline-comment-list">
            <li
                v-for="(comment, commentIdx) in thread.comments ?? []"
                :key="comment.commentId ?? commentIdx"
                class="retained-inline-comment"
                :class="comment.isAiAuthored ? 'retained-inline-comment--ai' : 'retained-inline-comment--human'"
                :data-testid="comment.isAiAuthored ? 'inline-comment-ai' : 'inline-comment-human'"
            >
                <div class="retained-inline-comment-meta">
                    <v-icon
                        size="small"
                        class="retained-inline-comment-author-icon"
                        :icon="comment.isAiAuthored ? 'mdi-robot-outline' : 'mdi-account-outline'"
                    />
                    <span class="retained-inline-comment-author" :title="comment.authorIdentity ?? undefined">
                        {{ commentAuthor(comment) }}
                    </span>
                    <v-chip
                        v-if="comment.isAiAuthored"
                        size="x-small"
                        variant="flat"
                        class="retained-inline-comment-ai-chip"
                    >
                        AI
                    </v-chip>
                    <span
                        v-else-if="isOwn(comment)"
                        class="retained-inline-comment-own"
                        title="Written with the account of your personal token"
                        data-testid="retained-comment-own"
                    >You</span>
                    <span v-if="comment.publishedAt" class="retained-inline-comment-time">
                        {{ formatCommentTime(comment.publishedAt) }}
                    </span>
                    <RouterLink
                        v-if="comment.originatingJobId"
                        :to="buildProtocolHref(comment.originatingJobId, clientId)"
                        class="retained-inline-comment-trace-link"
                        data-testid="comment-trace-link"
                        :title="'View the review run that produced this comment'"
                    >
                        <v-icon size="x-small" icon="mdi-radar" />
                        View trace
                    </RouterLink>
                    <!-- The comment-actions slot holds the controls of the PR view for a comment of the user. -->
                    <slot name="comment-actions" :thread="thread" :comment="comment" />
                </div>
                <ProprBadgeChips :badges="badgesBesideFinding(rendered.get(comment)?.badges ?? [], matchedFindings.get(comment) ?? null)" />
                <RetainedFindingBadges :finding="matchedFindings.get(comment) ?? null" />
                <!-- While the user edits the comment, the comment-editor slot takes the place of its text. -->
                <slot v-if="isEdited(comment)" name="comment-editor" :thread="thread" :comment="comment" />
                <PostedCommentBody
                    v-else
                    class="retained-inline-comment-body markdown-content posted-comment-content"
                    :comment="rendered.get(comment)"
                    :file-path="thread.filePath"
                    :line="thread.line"
                    :start-line="thread.startLine"
                />
            </li>
        </ol>
        <!-- The actions slot holds the reply box and the action row of the PR view below the comments. -->
        <slot name="actions" :thread="thread" />
    </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { buildProtocolHref } from '@/features/reviews/composables/useRetainedPrData'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import { commentAuthor, formatCommentTime, renderThreadComments, threadLines, type DisplayComment, type DisplayThread } from '@/features/reviews/threadDisplay'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import PostedCommentBody from './PostedCommentBody.vue'
import ProprBadgeChips from './ProprBadgeChips.vue'
import RetainedFindingBadges from './RetainedFindingBadges.vue'
import { badgesBesideFinding, commentFindings } from './reviewBrowserFindings'

const props = withDefaults(defineProps<{
    thread: DisplayThread
    /** Tenant context used to build the per-comment "View trace" link to the originating review run. */
    clientId: string
    findings?: CodeInsightFinding[]
    /** The provider addresses against which images without a host resolve. */
    imageBase?: CommentImageBase | null
    /** The account of the user at the provider; the comments of this account carry the mark You. */
    ownLogin?: string | null
    /** The comment whose text the user edits; the comment-editor slot stands in place of its text. */
    editingComment?: { threadId: string; commentId: string } | null
}>(), { findings: () => [], imageBase: null, ownLogin: null, editingComment: null })

const rendered = computed(() => renderThreadComments([props.thread], props.imageBase))
const matchedFindings = computed(() => commentFindings([props.thread], props.findings))
const lines = computed(() => threadLines(props.thread))

function isOwn(comment: DisplayComment): boolean {
    const own = props.ownLogin?.trim().toLowerCase()
    return !!own && comment.authorIdentity?.trim().toLowerCase() === own
}

function isEdited(comment: DisplayComment): boolean {
    const editing = props.editingComment
    return !!editing && !!props.thread.threadId && props.thread.threadId === editing.threadId && comment.commentId === editing.commentId
}

function statusClass(status: string | null | undefined): string {
    switch ((status ?? '').toLowerCase()) {
        case 'active':
            return 'retained-inline-thread-status--active'
        case 'fixed':
            return 'retained-inline-thread-status--fixed'
        case 'closed':
            return 'retained-inline-thread-status--closed'
        case 'wontfix':
        case 'won\'t fix':
            return 'retained-inline-thread-status--wontfix'
        case 'bydesign':
        case 'by design':
            return 'retained-inline-thread-status--bydesign'
        default:
            return 'retained-inline-thread-status--default'
    }
}

</script>

<style scoped>
.retained-inline-thread {
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    padding: 0.65rem 0.85rem;
    margin: 0.35rem 0.75rem 0.55rem;
    /* Inline threads sit inside the diff's monospaced table; restore proportional text. */
    font-family: 'Inter', sans-serif;
    white-space: normal;
}

.retained-inline-thread-header {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    margin-bottom: 0.5rem;
}

.retained-inline-thread-header i {
    color: var(--color-accent);
    flex: 0 0 auto;
}

.retained-inline-thread-anchor {
    font-size: 0.75rem;
    color: var(--color-text-muted);
}

.retained-inline-thread-status {
    text-transform: uppercase;
    letter-spacing: 0.04em;
    font-weight: 700;
}

.retained-inline-thread-status--active {
    color: var(--color-info);
}

.retained-inline-thread-status--fixed {
    color: var(--color-success);
}

.retained-inline-thread-status--wontfix,
.retained-inline-thread-status--closed {
    color: var(--color-warning);
}

.retained-inline-comment-list {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 0.5rem;
}

.retained-inline-comment {
    padding: 0.35rem 0;
}

.retained-inline-comment-meta {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.45rem;
    margin-bottom: 0.25rem;
    font-size: 0.75rem;
}

.retained-inline-comment-author-icon {
    color: var(--color-text-muted);
}

.retained-inline-comment--ai .retained-inline-comment-author-icon {
    color: var(--color-accent);
}

.retained-inline-comment-author {
    font-weight: 600;
    color: var(--color-text);
}

.retained-inline-comment-ai-chip {
    background: rgba(34, 211, 238, 0.18);
    color: var(--color-accent);
    font-weight: 700;
}

.retained-inline-comment-own {
    padding: 0 0.4rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    font-size: 0.7rem;
    font-weight: 600;
    color: var(--color-text-muted);
}

.retained-inline-comment-time {
    margin-left: auto;
    font-family: monospace;
    color: var(--color-text-muted);
}

.retained-inline-comment-trace-link {
    display: inline-flex;
    align-items: center;
    gap: 0.2rem;
    color: var(--color-text-muted);
    text-decoration: none;
    font-size: 0.7rem;
    white-space: nowrap;
}

.retained-inline-comment-time + .retained-inline-comment-trace-link {
    margin-left: 0.5rem;
}

.retained-inline-comment-trace-link:not(.retained-inline-comment-time + .retained-inline-comment-trace-link) {
    margin-left: auto;
}

.retained-inline-comment-trace-link:hover {
    color: var(--color-accent);
    text-decoration: underline;
}

.retained-inline-comment-body {
    margin: 0;
    font-size: 0.85rem;
    line-height: 1.5;
    color: var(--color-text);
    overflow-wrap: anywhere;
    overflow: hidden;
}

.markdown-content :deep(:first-child) {
    margin-top: 0;
}

.markdown-content :deep(:last-child) {
    margin-bottom: 0;
}

.markdown-content :deep(p) {
    margin-bottom: 0.5rem;
    line-height: 1.55;
}

.markdown-content :deep(ul),
.markdown-content :deep(ol) {
    margin-bottom: 0.5rem;
    padding-left: 1.5rem;
}

.markdown-content :deep(code) {
    background: rgba(255, 255, 255, 0.1);
    padding: 0.1rem 0.3rem;
    border-radius: var(--radius-xs);
    font-family: monospace;
}

.markdown-content :deep(pre) {
    background: var(--color-bg);
    border: 1px solid var(--color-border);
    padding: 0.75rem;
    border-radius: var(--radius-md);
    overflow-x: auto;
    margin-bottom: 0.75rem;
}

/* A code block, such as the quote of a comment on lines, has the background of its box, not one per line. */
.markdown-content :deep(pre code) {
    background: none;
    padding: 0;
}
</style>
