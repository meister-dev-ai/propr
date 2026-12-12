<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="entry" class="pending-line-comment" data-testid="pending-comment">
        <span class="pending-line-comment-meta">
            <i class="fi fi-rr-clock" aria-hidden="true"></i>
            Waiting for {{ providerLabel(entry.provider) }} to list the comment
        </span>
        <PostedCommentBody
            class="markdown-content posted-comment-content pending-line-comment-body"
            :comment="rendered"
            :file-path="entry.anchor?.path ?? null"
        />
    </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import type { PendingComment } from '@/features/pull-requests/usePullRequestComments'
import { renderComment, type CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import PostedCommentBody from '@/features/reviews/components/PostedCommentBody.vue'

const props = withDefaults(defineProps<{
    entry: PendingComment | null
    imageBase?: CommentImageBase | null
}>(), {
    imageBase: null,
})

// A suggested change in the comment stands in a box, as in the comment that the provider lists later. The entry does
// not hold the first line of a selected range, so the box shows the suggested code without the replaced lines.
const rendered = computed(() => (props.entry ? renderComment(props.entry.text, { images: props.imageBase }) : null))
</script>

<style scoped>
.pending-line-comment {
    margin: 0.35rem 0.75rem 0.55rem;
    padding: 0.55rem 0.85rem;
    border: 1px dashed var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    font-family: 'Inter', sans-serif;
    white-space: normal;
    opacity: 0.8;
}

.pending-line-comment-meta {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    margin-bottom: 0.3rem;
    font-size: 0.75rem;
    font-style: italic;
    color: var(--color-text-muted);
}

.pending-line-comment-body {
    font-size: 0.88rem;
    line-height: 1.5;
    overflow-wrap: anywhere;
}
</style>
