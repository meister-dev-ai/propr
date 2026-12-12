<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <!-- An open composer stays when the user loses the right to comment, so the text can be copied. -->
    <PullRequestCommentComposer
        class="own-comment-editor"
        :model-value="comments.draft.value"
        label="Edit your comment"
        submit-label="Save"
        busy-label="Saving…"
        placeholder="Write in Markdown. Ctrl+Enter saves, Escape cancels."
        :busy="comments.writing.value?.action === 'edit'"
        :blocked="!!comments.writing.value || comments.throttled.value || !comments.canComment.value"
        :notice="comments.composerNotice.value"
        :image-base="imageBase"
        @update:model-value="comments.setDraft"
        @submit="comments.submit()"
        @cancel="comments.cancel()"
    />
</template>

<script setup lang="ts">
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'

withDefaults(defineProps<{
    comments: UsePullRequestComments
    imageBase?: CommentImageBase | null
}>(), {
    imageBase: null,
})
</script>

<style scoped>
.own-comment-editor {
    margin-top: 0.3rem;
}
</style>
