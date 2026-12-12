<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div class="retained-thread-panel" data-testid="retained-thread-panel">
        <p v-if="threads.length === 0" class="retained-thread-empty" data-testid="retained-thread-empty">
            {{ emptyMessage }}
        </p>

        <ul v-else class="retained-thread-list">
            <li
                v-for="(thread, threadIdx) in threads"
                :key="thread.threadId ?? threadIdx"
                class="retained-thread"
                :class="{ 'retained-thread--highlighted': !!highlightedThreadId && thread.threadId === highlightedThreadId }"
                :data-thread-id="thread.threadId ?? undefined"
                data-testid="retained-thread"
            >
                <div class="retained-thread-header">
                    <button
                        v-if="locatable && thread.filePath"
                        type="button"
                        class="retained-thread-location monospace-value"
                        data-testid="thread-location"
                        :title="threadLines(thread) ? 'Show the change at this line' : 'Show the changes of this file'"
                        @click="emit('locate', thread)"
                    >
                        <v-icon size="x-small" icon="mdi-file-document-outline" />
                        {{ threadLocation(thread) }}
                    </button>
                    <template v-else>
                        <span
                            v-if="showFilePath && thread.filePath"
                            class="retained-thread-file monospace-value"
                            :title="thread.filePath"
                            data-testid="retained-thread-file"
                        >
                            {{ thread.filePath }}
                        </span>
                        <span v-if="threadLines(thread)" class="retained-thread-anchor monospace-value" data-testid="thread-lines">
                            {{ threadLines(thread) }}
                        </span>
                        <span v-else-if="!thread.filePath" class="retained-thread-anchor retained-thread-anchor--pr">
                            Pull request
                        </span>
                        <span v-else-if="!showFilePath" class="retained-thread-anchor">File-level</span>
                    </template>
                    <span v-if="thread.kind === 'reviewSummary'" class="retained-thread-review" data-testid="thread-review-state">
                        Review{{ reviewStateLabel(thread.reviewState) ? ': ' + reviewStateLabel(thread.reviewState) : '' }}
                    </span>
                    <!-- The status slot lets the PR view turn the chip into a status control. -->
                    <slot name="status" :thread="thread">
                        <ThreadStatusChip v-if="thread.status" :status="thread.status" />
                    </slot>
                </div>

                <ol class="retained-comment-list">
                    <li
                        v-for="(comment, commentIdx) in thread.comments ?? []"
                        :key="comment.commentId ?? commentIdx"
                        class="retained-comment"
                        :class="comment.isAiAuthored ? 'retained-comment--ai' : 'retained-comment--human'"
                        :data-testid="comment.isAiAuthored ? 'retained-comment-ai' : 'retained-comment-human'"
                    >
                        <div class="retained-comment-meta">
                            <v-icon
                                size="small"
                                class="retained-comment-author-icon"
                                :icon="comment.isAiAuthored ? 'mdi-robot-outline' : 'mdi-account-outline'"
                            />
                            <span class="retained-comment-author" :title="comment.authorIdentity ?? undefined">
                                {{ commentAuthor(comment) }}
                            </span>
                            <v-chip
                                v-if="comment.isAiAuthored"
                                size="x-small"
                                variant="flat"
                                class="retained-comment-ai-chip"
                            >
                                AI
                            </v-chip>
                            <span
                                v-else-if="isOwn(comment)"
                                class="retained-comment-own"
                                title="Written with the account of your personal token"
                                data-testid="retained-comment-own"
                            >You</span>
                            <span v-if="comment.editedAt" class="retained-comment-edited" :title="'Edited ' + formatCommentTime(comment.editedAt)">edited</span>
                            <span v-if="comment.publishedAt" class="retained-comment-time">
                                {{ formatCommentTime(comment.publishedAt) }}
                            </span>
                            <RouterLink
                                v-if="comment.originatingJobId"
                                :to="buildProtocolHref(comment.originatingJobId, clientId)"
                                class="retained-comment-trace-link"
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
                        <slot v-if="isEdited(thread, comment)" name="comment-editor" :thread="thread" :comment="comment" />
                        <PostedCommentBody
                            v-else
                            class="retained-comment-body markdown-content posted-comment-content"
                            :comment="rendered.get(comment)"
                            :file-path="thread.filePath"
                            :line="thread.line"
                            :start-line="thread.startLine"
                        />
                    </li>
                </ol>
                <!-- The actions slot holds the reply box and the action row of the PR view below the comments. -->
                <slot name="actions" :thread="thread" />
            </li>
        </ul>
    </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { buildProtocolHref } from '@/features/reviews/composables/useRetainedPrData'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import {
    commentAuthor,
    formatCommentTime,
    renderThreadComments,
    reviewStateLabel,
    threadLines,
    threadLocation,
    type DisplayComment,
    type DisplayThread,
} from '@/features/reviews/threadDisplay'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import PostedCommentBody from './PostedCommentBody.vue'
import ProprBadgeChips from './ProprBadgeChips.vue'
import RetainedFindingBadges from './RetainedFindingBadges.vue'
import ThreadStatusChip from './ThreadStatusChip.vue'
import { badgesBesideFinding, commentFindings } from './reviewBrowserFindings'

interface Props {
    threads: DisplayThread[]
    /** Tenant context used to build the per-comment "View trace" link to the originating review run. */
    clientId: string
    emptyMessage?: string
    /** When true, each thread header surfaces its anchored file path (used in the combined conversation view). */
    showFilePath?: boolean
    findings?: CodeInsightFinding[]
    /** When true, the location of a file thread is a button that opens the changes of the file at the line. */
    locatable?: boolean
    /** The provider addresses against which images without a host resolve. */
    imageBase?: CommentImageBase | null
    /** The account of the user at the provider; the comments of this account carry the mark You. */
    ownLogin?: string | null
    /** The thread that the PR view highlights after a write. */
    highlightedThreadId?: string | null
    /** The comment whose text the user edits; the comment-editor slot stands in place of its text. */
    editingComment?: { threadId: string; commentId: string } | null
}

const props = withDefaults(defineProps<Props>(), {
    emptyMessage: 'No comment threads retained for this selection.',
    showFilePath: false,
    findings: () => [],
    locatable: false,
    imageBase: null,
    ownLogin: null,
    highlightedThreadId: null,
    editingComment: null,
})

const emit = defineEmits<{ locate: [thread: DisplayThread] }>()

const rendered = computed(() => renderThreadComments(props.threads, props.imageBase))
const matchedFindings = computed(() => commentFindings(props.threads, props.findings))

function isOwn(comment: DisplayComment): boolean {
    const own = props.ownLogin?.trim().toLowerCase()
    return !!own && comment.authorIdentity?.trim().toLowerCase() === own
}

function isEdited(thread: DisplayThread, comment: DisplayComment): boolean {
    const editing = props.editingComment
    return !!editing && !!thread.threadId && thread.threadId === editing.threadId && comment.commentId === editing.commentId
}
</script>

<style scoped>
.retained-thread-panel {
    width: 100%;
    min-width: 0;
}

.retained-thread-empty {
    color: var(--color-text-muted);
    font-style: italic;
    padding: 1rem 0;
}

.retained-thread-list {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 1rem;
}

.retained-thread {
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-bg);
    padding: 1rem;
    transition: border-color 0.4s ease, box-shadow 0.4s ease;
}

.retained-thread--highlighted {
    border-color: var(--color-accent);
    box-shadow: 0 0 0 2px var(--color-accent-soft);
}

.retained-thread-header {
    display: flex;
    align-items: center;
    gap: 0.6rem;
    margin-bottom: 0.75rem;
}

.retained-thread-anchor {
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.retained-thread-file {
    font-size: 0.78rem;
    color: var(--color-text);
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 100%;
}

.retained-thread-anchor--pr {
    text-transform: uppercase;
    letter-spacing: 0.05em;
    font-weight: 600;
}

.retained-thread-location {
    display: inline-flex;
    align-items: center;
    gap: 0.3rem;
    min-width: 0;
    max-width: 100%;
    padding: 0.1rem 0.4rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: var(--color-surface);
    color: var(--color-text);
    font-size: 0.78rem;
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    cursor: pointer;
}

.retained-thread-location:hover {
    border-color: var(--color-accent);
    color: var(--color-accent);
}

.retained-thread-review {
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.retained-comment-edited {
    font-size: 0.72rem;
    color: var(--color-text-muted);
    font-style: italic;
}

.retained-comment-list {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
}

.retained-comment {
    padding: 0.5rem 0;
}

.retained-comment-meta {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.5rem;
    margin-bottom: 0.3rem;
    font-size: 0.78rem;
}

.retained-comment-author-icon {
    color: var(--color-text-muted);
}

.retained-comment--ai .retained-comment-author-icon {
    color: var(--color-accent);
}

.retained-comment-author {
    font-weight: 600;
    color: var(--color-text);
}

.retained-comment-own {
    padding: 0 0.4rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    font-size: 0.7rem;
    font-weight: 600;
    color: var(--color-text-muted);
}

.retained-comment-ai-chip {
    background: rgba(34, 211, 238, 0.18);
    color: var(--color-accent);
    font-weight: 700;
}

.retained-comment-time {
    margin-left: auto;
    font-family: monospace;
    color: var(--color-text-muted);
}

.retained-comment-trace-link {
    display: inline-flex;
    align-items: center;
    gap: 0.2rem;
    color: var(--color-text-muted);
    text-decoration: none;
    font-size: 0.72rem;
    white-space: nowrap;
}

/* When no timestamp pushed the row, the link still hugs the right edge. */
.retained-comment-time + .retained-comment-trace-link {
    margin-left: 0.5rem;
}

.retained-comment-trace-link:not(.retained-comment-time + .retained-comment-trace-link) {
    margin-left: auto;
}

.retained-comment-trace-link:hover {
    color: var(--color-accent);
    text-decoration: underline;
}

.retained-comment-body {
    margin: 0;
    font-size: 0.88rem;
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
    margin-bottom: 0.75rem;
    line-height: 1.6;
}

.markdown-content :deep(ul),
.markdown-content :deep(ol) {
    margin-bottom: 0.75rem;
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
    padding: 1rem;
    border-radius: var(--radius-md);
    overflow-x: auto;
    margin-bottom: 1rem;
}

/* A code block, such as the quote of a comment on lines, has the background of its box, not one per line. */
.markdown-content :deep(pre code) {
    background: none;
    padding: 0;
}
</style>
