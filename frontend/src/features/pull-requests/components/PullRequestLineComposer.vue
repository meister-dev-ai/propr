<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="target" class="line-composer" data-testid="line-composer" :data-side="target.side" :data-line="target.line">
        <p class="line-composer-lines" data-testid="line-composer-lines">
            <i class="fi fi-rr-comment-alt" aria-hidden="true"></i>
            <span>{{ heading }}</span>
        </p>
        <figure v-if="target.quote" class="line-composer-quote" data-testid="line-composer-quote">
            <figcaption>The comment quotes the selection.</figcaption>
            <pre>{{ target.quote }}</pre>
            <p v-if="target.quoteNote" class="line-composer-quote-note" data-testid="line-composer-quote-note">{{ target.quoteNote }}</p>
        </figure>
        <PullRequestCommentComposer
            :model-value="comments.draft.value"
            :label="`Comment on ${label}`"
            submit-label="Post comment"
            :note="note"
            :busy="comments.writing.value?.action === 'line'"
            :blocked="!!comments.writing.value || comments.throttled.value || !comments.canComment.value || !target.placed"
            :notice="comments.composerNotice.value"
            :image-base="imageBase"
            :reserved="comments.quoteLength.value"
            :posted="posted"
            :review="comments.review.value"
            @update:model-value="comments.setDraft"
            @submit="comments.submit()"
            @review="comments.addToReview()"
            @cancel="comments.cancel()"
        >
            <template #notice="{ notice }">
                <button
                    v-if="notice.code === 'revision_changed'"
                    type="button"
                    class="line-composer-action"
                    data-testid="line-composer-load-new-commits"
                    :disabled="changes.reading.value"
                    @click="changes.loadNewCommits()"
                >{{ changes.reading.value ? 'Loading the new commits…' : 'Load the new commits' }}</button>
                <button
                    v-else-if="notice.code === 'line_outside_diff' || notice.code === 'anchor_refused'"
                    type="button"
                    class="line-composer-action"
                    data-testid="line-composer-reload"
                    :disabled="changes.reading.value"
                    @click="loadAgain"
                >{{ changes.reading.value ? 'Loading the changes…' : 'Load the changes again' }}</button>
            </template>
        </PullRequestCommentComposer>
    </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'
import { lineCommentBody, lineCommentLabel, lineCommentNote } from '@/features/pull-requests/pullRequestCommentRules'
import type { UsePullRequestChanges } from '@/features/pull-requests/usePullRequestChanges'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'

const props = withDefaults(defineProps<{
    comments: UsePullRequestComments
    changes: UsePullRequestChanges
    imageBase?: CommentImageBase | null
    /** Loads the diff of a file again, so that it shows the current lines of the file. */
    reloadDiff?: ((path: string) => void) | null
}>(), {
    imageBase: null,
    reloadDiff: null,
})

const target = computed(() => props.comments.composer.value?.line ?? null)
const label = computed(() => (target.value ? lineCommentLabel(target.value) : ''))
const heading = computed(() => {
    const lines = label.value.charAt(0).toUpperCase() + label.value.slice(1)
    return target.value?.placed === false ? `${lines} of the earlier revision` : lines
})
const note = computed(() => (target.value ? lineCommentNote(props.comments.provider.value, target.value) : null))
// The preview shows the comment as ProPR posts it, with the selection quoted below the text.
const posted = computed(() => {
    const quote = target.value?.quote ?? null
    return quote ? (text: string) => lineCommentBody(text, quote) : null
})

// After the provider refused the line, the file list and the diff of the file are read again, so the user chooses from
// the current lines. Without the second read, a file whose revision stays the same keeps the diff loaded before.
async function loadAgain(): Promise<void> {
    const path = target.value?.path
    await props.changes.load()
    if (path) props.reloadDiff?.(path)
}
</script>

<style scoped>
.line-composer {
    display: flex;
    flex-direction: column;
    gap: 0.45rem;
}

.line-composer-lines {
    display: flex;
    align-items: center;
    gap: 0.45rem;
    margin: 0;
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.line-composer-lines i {
    color: var(--color-accent);
}

.line-composer-quote {
    margin: 0;
    padding: 0.45rem 0.65rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: var(--color-bg);
}

.line-composer-quote figcaption {
    margin-bottom: 0.3rem;
    font-size: 0.72rem;
    color: var(--color-text-muted);
}

.line-composer-quote pre {
    max-height: 9rem;
    margin: 0;
    overflow: auto;
    font-size: 0.78rem;
    white-space: pre;
}

.line-composer-quote-note {
    margin: 0.3rem 0 0;
    font-size: 0.72rem;
    color: var(--color-warning);
}

.line-composer-action {
    padding: 0;
    border: 0;
    background: none;
    color: var(--color-accent);
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
}

.line-composer-action:disabled {
    cursor: default;
    opacity: 0.6;
}
</style>
