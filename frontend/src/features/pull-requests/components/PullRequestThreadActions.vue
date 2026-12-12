<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="shown" class="thread-actions" data-testid="thread-actions">
        <ol v-if="pendingHere.length > 0" class="thread-pending-list" aria-label="Replies that the provider does not list yet">
            <li v-for="entry in pendingHere" :key="entry.id" class="thread-pending" data-testid="pending-comment">
                <span class="thread-pending-meta">
                    <i class="fi fi-rr-clock" aria-hidden="true"></i>
                    Waiting for {{ providerLabel(entry.provider) }} to list the comment
                </span>
                <div class="markdown-content posted-comment-content thread-pending-body" v-html="render(entry.text)"></div>
            </li>
        </ol>

        <PullRequestReviewDraftCard v-for="entry in draftsHere" :key="entry.id" :draft="entry" :review="review!" :comments="comments" :image-base="imageBase" />

        <div v-if="replyable || toggle || notice" class="thread-action-row">
            <button
                v-if="replyable && !composerOpen"
                type="button"
                class="thread-action-button"
                :disabled="!!comments.writing.value"
                data-testid="thread-reply"
                @click="comments.open({ threadId: thread.threadId ?? null })"
            >
                <i class="fi fi-rr-comment" aria-hidden="true"></i>
                Reply
            </button>
            <button
                v-if="toggle"
                type="button"
                class="thread-action-button"
                :disabled="!!comments.writing.value || comments.throttled.value"
                :aria-busy="statusBusy"
                data-testid="thread-status-toggle"
                @click="comments.setStatus(thread.threadId!, toggle.status)"
            >
                <i :class="toggle.action === 'resolve' ? 'fi fi-rr-check' : 'fi fi-rr-rotate-left'" aria-hidden="true"></i>
                {{ statusBusy ? 'Saving…' : toggle.label }}
            </button>
            <p
                v-if="notice"
                class="thread-action-notice"
                :class="'thread-action-notice--' + notice.tone"
                role="alert"
                data-testid="thread-action-notice"
            >
                <span>{{ notice.message }}</span>
                <PullRequestSettingsLink v-if="notice.settingsLink" class="thread-action-link" />
            </p>
        </div>

        <PullRequestCommentComposer
            v-if="composerOpen"
            :model-value="comments.draft.value"
            label="Reply to the thread"
            submit-label="Post reply"
            :note="note"
            :busy="comments.writing.value?.action === 'reply'"
            :blocked="!!comments.writing.value || comments.throttled.value || !comments.canComment.value"
            :notice="comments.composerNotice.value"
            :image-base="imageBase"
            :review="comments.review.value"
            @update:model-value="comments.setDraft"
            @submit="comments.submit()"
            @review="comments.addToReview()"
            @cancel="comments.cancel()"
        />
    </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'
import PullRequestReviewDraftCard from '@/features/pull-requests/components/PullRequestReviewDraftCard.vue'
import PullRequestSettingsLink from '@/features/pull-requests/components/PullRequestSettingsLink.vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { replyNote, statusControl, takesReply } from '@/features/pull-requests/pullRequestCommentRules'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import { renderPostedComment, type CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import type { DisplayThread } from '@/features/reviews/threadDisplay'
import type { PullRequestViewThread } from '@/services/pullRequestViewService'

const props = withDefaults(defineProps<{
    thread: DisplayThread
    comments: UsePullRequestComments
    /** The review of the user, whose drafts for the thread stand below its comments. */
    review?: UsePullRequestReviewDrafts | null
    imageBase?: CommentImageBase | null
}>(), {
    review: null,
    imageBase: null,
})

const threadKind = computed(() => (props.thread.kind ?? 'general') as PullRequestViewThread['kind'])
const shape = computed(() => ({
    threadId: props.thread.threadId ?? '',
    kind: threadKind.value,
    status: props.thread.status ?? null,
    line: props.thread.line ?? null,
    oldLine: props.thread.oldLine ?? null,
}))

const writable = computed(() => props.comments.canComment.value)
const replyable = computed(() => writable.value && takesReply(shape.value))
// The composer of an edit stands in place of the edited comment, so only a reply box opens here.
const composerOpen = computed(() => {
    const box = props.comments.composer.value
    return !!props.thread.threadId && box?.threadId === props.thread.threadId && !box.edit
})
// The Azure DevOps menu stands on the status chip, so the action row holds only the Resolve or Reopen button.
const toggle = computed(() => {
    if (!writable.value) return null
    const control = statusControl(props.comments.provider.value, shape.value, props.comments.access.value?.statuses ?? [])
    return control?.kind === 'toggle' ? control : null
})
const statusBusy = computed(() => props.comments.writing.value?.action === 'status' && props.comments.writing.value.threadId === props.thread.threadId)
const note = computed(() => replyNote(props.comments.provider.value, shape.value))
const notice = computed(() => (props.thread.threadId ? props.comments.threadNotices.value[props.thread.threadId] ?? null : null))
const pendingHere = computed(() => props.comments.pending.value.filter((entry) => !!entry.inThread && entry.inThread === props.thread.threadId))
const draftsHere = computed(() => props.review?.ofThread(props.thread.threadId) ?? [])
// Without the right to comment, the row shows only what remains of earlier writes: pending replies, a notice and an
// open reply composer, whose draft the user can still copy.
const shown = computed(() => pendingHere.value.length > 0 || draftsHere.value.length > 0 || replyable.value || !!toggle.value || !!notice.value || composerOpen.value)

function render(text: string): string {
    return renderPostedComment(text, { images: props.imageBase })
}
</script>

<style scoped>
.thread-actions {
    display: flex;
    flex-direction: column;
    gap: 0.5rem;
    margin-top: 0.5rem;
}

.thread-pending-list {
    margin: 0;
    padding: 0;
    list-style: none;
}

.thread-pending {
    padding: 0.5rem 0;
    opacity: 0.75;
}

.thread-pending-meta {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    margin-bottom: 0.3rem;
    font-size: 0.75rem;
    font-style: italic;
    color: var(--color-text-muted);
}

.thread-pending-body {
    font-size: 0.88rem;
    line-height: 1.5;
    overflow-wrap: anywhere;
}

.thread-action-row {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.5rem;
    padding-top: 0.5rem;
    border-top: 1px solid var(--color-border);
}

.thread-action-button {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.2rem 0.55rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: var(--color-surface);
    color: var(--color-text);
    font: inherit;
    font-size: 0.78rem;
    cursor: pointer;
}

.thread-action-button:hover:not(:disabled) {
    border-color: var(--color-accent);
    color: var(--color-accent);
}

.thread-action-button:disabled {
    cursor: not-allowed;
    opacity: 0.6;
}

.thread-action-notice {
    display: flex;
    flex-wrap: wrap;
    gap: 0.4rem;
    margin: 0;
    font-size: 0.78rem;
}

.thread-action-notice--error {
    color: var(--color-danger);
}

.thread-action-notice--notice {
    color: var(--color-warning);
}

.thread-action-link {
    color: var(--color-accent);
}
</style>
