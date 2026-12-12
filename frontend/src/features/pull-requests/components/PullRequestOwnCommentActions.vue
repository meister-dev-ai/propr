<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <span v-if="change?.action === 'edit'" class="own-comment-pending" data-testid="own-comment-pending">
        <i class="fi fi-rr-clock" aria-hidden="true"></i>
        Saved, waiting for {{ providerLabel(change.provider) }}
    </span>
    <span v-else-if="shown" class="own-comment-actions" data-testid="own-comment-actions">
        <button
            v-if="actions.edit"
            type="button"
            class="own-comment-action"
            aria-label="Edit your comment"
            :disabled="blocked"
            data-testid="own-comment-edit"
            @click="edit"
        >
            <i class="fi fi-rr-pencil" aria-hidden="true"></i>
            Edit
        </button>
        <button
            v-if="actions.delete"
            type="button"
            class="own-comment-action own-comment-action--delete"
            aria-label="Delete your comment"
            :disabled="blocked"
            :aria-busy="deleting"
            data-testid="own-comment-delete"
            @click="comments.askDelete(thread.threadId!, comment.commentId!)"
        >
            <i class="fi fi-rr-trash" aria-hidden="true"></i>
            {{ deleting ? 'Deleting…' : 'Delete' }}
        </button>
    </span>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { ownCommentActions } from '@/features/pull-requests/pullRequestCommentRules'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { DisplayComment, DisplayThread } from '@/features/reviews/threadDisplay'

const props = defineProps<{
    thread: DisplayThread
    comment: DisplayComment
    comments: UsePullRequestComments
}>()

// Edit and Delete appear on a comment of the account of the user's token, in the kinds of thread for which the comment
// access lists the action. The edited comment shows its composer, so its controls stay hidden while the user edits it.
const actions = computed(() => ownCommentActions(props.comments.access.value, props.thread, props.comment))
const editing = computed(() => {
    const edited = props.comments.editingComment.value
    return !!edited && edited.threadId === props.thread.threadId && edited.commentId === props.comment.commentId
})
const shown = computed(() => (actions.value.edit || actions.value.delete) && !editing.value)
const change = computed(() => props.comments.pendingChangeOf(props.thread.threadId, props.comment.commentId))
const blocked = computed(() => !!props.comments.writing.value || props.comments.throttled.value)
const deleting = computed(() => {
    const running = props.comments.writing.value
    return running?.action === 'delete' && running.threadId === props.thread.threadId && running.commentId === props.comment.commentId
})

function edit(): void {
    props.comments.open({ threadId: props.thread.threadId ?? null, edit: { commentId: props.comment.commentId!, text: props.comment.body ?? '' } })
}
</script>

<style scoped>
.own-comment-actions {
    display: inline-flex;
    align-items: center;
    gap: 0.3rem;
}

.own-comment-action {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    padding: 0.05rem 0.4rem;
    border: 1px solid transparent;
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text-muted);
    font: inherit;
    font-size: 0.72rem;
    cursor: pointer;
}

.own-comment-action:hover:not(:disabled) {
    border-color: var(--color-border);
    color: var(--color-accent);
}

.own-comment-action--delete:hover:not(:disabled) {
    color: var(--color-danger);
}

.own-comment-action:disabled {
    cursor: not-allowed;
    opacity: 0.6;
}

.own-comment-pending {
    display: inline-flex;
    align-items: center;
    gap: 0.3rem;
    font-size: 0.72rem;
    font-style: italic;
    color: var(--color-text-muted);
}
</style>
