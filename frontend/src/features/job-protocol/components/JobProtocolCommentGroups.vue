<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <template v-if="groups.length">
        <div v-for="group in groups" :key="group.directory" class="comment-group">
            <div v-if="showRootHeader || group.directory !== 'Root'" class="comment-group-header">{{ group.directory }}</div>
            <ul class="json-comments-list synthesis-comments">
                <li
                    v-for="(comment, idx) in group.comments"
                    :key="idx"
                    class="json-comment-item synthesis-comment"
                    :class="`severity-${comment.severity}`"
                >
                    <div class="comment-header">
                        <strong class="comment-sev">Classification: {{ (comment.severity ?? 'note').toUpperCase() }}</strong>
                        <span class="monospace-value">{{ comment.filePath ?? comment.file_path }}:L{{ comment.lineNumber ?? comment.line_number }}</span>
                        <button
                            v-if="showDismiss && vm.canDismissFindings"
                            class="dismiss-btn"
                            :disabled="vm.dismissingIds.has(vm.commentKey(comment))"
                            title="Dismiss this finding"
                            @click.stop="vm.dismissComment(comment)"
                        >
                            {{ vm.dismissingIds.has(vm.commentKey(comment)) ? '…' : 'Dismiss' }}
                        </button>
                    </div>
                    <div class="comment-msg-container markdown-content">
                        <div v-html="vm.renderMarkdown(comment.message)"></div>
                    </div>
                    <FindingRiskAssessmentView :assessment="comment.riskAssessment" />
                    <div
                        v-if="
                            (showOrigin &&
                                (vm.commentOriginLabel(comment) ||
                                    vm.commentModelLabel(comment) ||
                                    vm.commentSymbolLabel(comment))) ||
                            comment.changedLineRelation === 'outsideChange'
                        "
                        class="comment-origin-row"
                    >
                        <button
                            v-if="showOrigin && vm.commentOriginLabel(comment)"
                            type="button"
                            class="origin-badge"
                            :aria-label="`Found by ${vm.commentOriginLabel(comment)} on ${comment.filePath ?? comment.file_path ?? 'this PR'}`"
                            data-testid="origin-badge"
                            @click.stop="vm.selectFindingOrigin(comment)"
                        >
                            <span class="origin-badge-lbl">found by</span>
                            {{ vm.commentOriginLabel(comment) }}
                        </button>

                        <!-- Where in the file it sits: the definition its line falls inside, resolved from the
                             file's own syntax. A line number says where; this says what. -->
                        <span
                            v-if="showOrigin && vm.commentSymbolLabel(comment)"
                            class="symbol-badge"
                            data-testid="symbol-badge"
                            :title="`Inside ${comment.originSymbolKind?.toLowerCase() ?? 'definition'} ${vm.commentSymbolLabel(comment)}`"
                        >
                            <span class="origin-badge-lbl">in</span>
                            {{ vm.commentSymbolLabel(comment) }}
                        </span>

                        <!-- Which model produced it. Shown beside the pass because "Pass 2" only answers half of
                             "where did this come from" once passes can run on different models. -->
                        <span
                            v-if="showOrigin && vm.commentModelLabel(comment)"
                            class="model-badge"
                            data-testid="model-badge"
                            :title="vm.commentModelTitle(comment) ?? undefined"
                        >
                            <span class="origin-badge-lbl">model</span>
                            {{ vm.commentModelLabel(comment) }}
                        </span>
                        <span
                            v-if="comment.changedLineRelation === 'outsideChange'"
                            class="scope-badge"
                            data-testid="outside-change-badge"
                            title="This finding is in pre-existing code, outside the lines this pull request changed."
                        >
                            Outside your changes
                        </span>
                    </div>

                    <!-- Collected finding type, level, and qualifier. Classification is post-hoc, so a
                         just-finished review legitimately has none yet: "not yet" is shown distinctly from
                         "the model could not place this", and neither looks like a missing feature. -->
                    <div
                        v-if="comment.codeInsights"
                        class="insight-row"
                        data-testid="insight-row"
                    >
                        <template v-if="comment.codeInsights.status === 'classified'">
                            <span
                                v-for="tag in comment.codeInsights.coreTags"
                                :key="`core-${tag}`"
                                class="insight-badge insight-badge--core"
                                data-testid="insight-core-tag"
                            >{{ tag }}</span>
                            <span
                                v-for="tag in comment.codeInsights.customTags"
                                :key="`custom-${tag}`"
                                class="insight-badge insight-badge--custom"
                                data-testid="insight-custom-tag"
                                title="A type this client defined, not part of the comparable core set."
                            >{{ tag }}</span>
                            <span v-if="insightShape(comment.codeInsights)" class="insight-shape">
                                {{ insightShape(comment.codeInsights) }}
                            </span>
                        </template>
                        <span
                            v-else-if="comment.codeInsights.status === 'pending'"
                            class="insight-pending"
                            data-testid="insight-pending"
                            title="Findings are classified after the review finishes; this one has not been classified yet."
                        >
                            classifying…
                        </span>
                        <span
                            v-else
                            class="insight-pending"
                            data-testid="insight-unclassifiable"
                            title="Classification was attempted and did not produce a usable type for this finding."
                        >
                            not classified
                        </span>
                    </div>
                </li>
            </ul>
        </div>
    </template>
    <p v-else class="comments-empty-state">{{ emptyMessage }}</p>
</template>

<script setup lang="ts">
import FindingRiskAssessmentView from '@/components/findings/FindingRiskAssessmentView.vue'
import type { CodeInsightFindingClassification } from '@/services/codeInsightFindingsService'
import type { JobProtocolViewModel } from '@/features/job-protocol/composables/useJobProtocolViewModel'
import type { CommentGroupComment } from '../types'

/** Prose for the level and qualifier axes, which are single-valued and read better together than as pills. */
const LEVEL_LABELS: Record<string, string> = {
    statement: 'statement',
    member: 'method',
    type: 'class',
    file: 'file',
    crossFile: 'cross-file',
}

/**
 * Renders the level and qualifier as one short phrase, e.g. "missing, method-level". Both are optional:
 * an older record classified before either axis existed simply shows nothing here.
 */
function insightShape(insight: CodeInsightFindingClassification): string {
    const parts: string[] = []
    if (insight.qualifier) {
        parts.push(insight.qualifier)
    }
    if (insight.level) {
        parts.push(`${LEVEL_LABELS[insight.level] ?? insight.level}-level`)
    }
    return parts.join(', ')
}

defineProps<{
    vm: JobProtocolViewModel
    groups: Array<{ directory: string; comments: CommentGroupComment[] }>
    emptyMessage: string
    showDismiss?: boolean
    showRootHeader?: boolean
    showOrigin?: boolean
}>()
</script>

<style scoped>
.insight-row {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.35rem;
    margin-top: 0.4rem;
}

.insight-badge {
    display: inline-flex;
    align-items: center;
    font-size: 0.68rem;
    padding: 0.1rem 0.45rem;
    border-radius: var(--radius-pill);
    border: 1px solid var(--color-border);
    color: var(--color-text-muted);
}

/* Core types are the cross-client comparable vocabulary; custom ones are this client's own. The
   distinction is worth seeing, because only the core set means the same thing everywhere. */
.insight-badge--core {
    border-style: solid;
}

.insight-badge--custom {
    border-style: dashed;
}

.insight-shape {
    font-size: 0.68rem;
    color: var(--color-text-muted);
    font-style: italic;
}

.insight-pending {
    font-size: 0.68rem;
    color: var(--color-text-muted);
    font-style: italic;
}

.comments-empty-state {
    text-align: center;
    color: var(--color-text-muted);
    font-style: italic;
    padding: 2rem 0;
}

.comment-group-header {
    font-size: 0.8rem;
    font-weight: 700;
    color: var(--color-text-muted);
    text-transform: uppercase;
    letter-spacing: 0.1em;
    margin: 2.5rem 0 1rem 0;
    padding-bottom: 0.5rem;
    border-bottom: 1px solid rgba(255, 255, 255, 0.08);
}

.synthesis-comments {
    list-style: none;
    padding: 0;
    margin: 0;
    display: flex;
    flex-direction: column;
    gap: 1rem;
}

.synthesis-comment {
    background: var(--color-bg);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    padding: 1.5rem;
    display: flex;
    flex-direction: column;
    overflow: hidden;
}

.comment-header {
    display: flex;
    align-items: center;
    gap: 1rem;
    margin-bottom: 0.75rem;
    font-size: 0.85rem;
}

.comment-sev {
    font-weight: 700;
}

.comment-msg-container {
    width: 100%;
    overflow: hidden;
}

.comment-origin-row {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    margin-top: 0.75rem;
}

.origin-badge {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    font-size: 0.72rem;
    color: var(--color-text);
    background: rgba(255, 255, 255, 0.06);
    border: 1px solid var(--color-border);
    padding: 0.15rem 0.5rem;
    border-radius: var(--radius-xs);
    cursor: pointer;
    font-family: inherit;
    transition: border-color 0.15s;
}

.origin-badge:hover {
    border-color: var(--color-accent);
}

.origin-badge-lbl {
    color: var(--color-text-muted);
}

/* Same shape as the model badge: provenance, not navigation. */
.symbol-badge {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    font-size: 0.72rem;
    color: var(--color-text);
    background: rgba(255, 255, 255, 0.04);
    border: 1px solid var(--color-border);
    padding: 0.15rem 0.5rem;
    border-radius: var(--radius-xs);
    font-family: var(--font-mono, inherit);
}

/* Not a button: the pass badge navigates to its trace, and a model has no trace of its own to open. */
.model-badge {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    font-size: 0.72rem;
    color: var(--color-text);
    background: rgba(255, 255, 255, 0.04);
    border: 1px solid var(--color-border);
    padding: 0.15rem 0.5rem;
    border-radius: var(--radius-xs);
    font-family: var(--font-mono, inherit);
}

.scope-badge {
    display: inline-flex;
    align-items: center;
    font-size: 0.72rem;
    color: var(--color-text-muted);
    background: rgba(255, 255, 255, 0.04);
    border: 1px dashed var(--color-border);
    padding: 0.15rem 0.5rem;
    border-radius: var(--radius-xs);
}

.json-comments-list {
    margin: 0;
    padding: 0 0 0 1.25rem;
    color: var(--color-text);
    display: flex;
    flex-direction: column;
    gap: 0.5rem;
}

.json-comment-item.severity-error {
    border-left: 2px solid var(--color-danger);
    padding-left: 0.5rem;
    list-style-type: none;
    margin-left: -1.25rem;
}

.json-comment-item.severity-warning {
    border-left: 2px solid var(--color-warning);
    padding-left: 0.5rem;
    list-style-type: none;
    margin-left: -1.25rem;
}

.json-comment-item.severity-suggestion {
    border-left: 2px solid var(--color-accent);
    padding-left: 0.5rem;
    list-style-type: none;
    margin-left: -1.25rem;
}

.json-comment-item.severity-info,
.json-comment-item.severity-note {
    border-left: 2px solid var(--color-info);
    padding-left: 0.5rem;
    list-style-type: none;
    margin-left: -1.25rem;
}

.dismiss-btn {
    margin-left: auto;
    padding: 0.15rem 0.6rem;
    font-size: 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: rgba(255, 255, 255, 0.05);
    color: var(--color-text-muted);
    cursor: pointer;
    white-space: nowrap;
    flex-shrink: 0;
    transition: background 0.15s ease, color 0.15s ease;
}

.dismiss-btn:hover:not(:disabled) {
    background: rgba(255, 255, 255, 0.1);
    color: var(--color-text);
}

.dismiss-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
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

.markdown-content :deep(h1),
.markdown-content :deep(h2),
.markdown-content :deep(h3) {
    margin: 1rem 0 0.5rem 0;
}
</style>
