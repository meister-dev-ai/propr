<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <article class="review-draft" :data-state="draft.state" data-testid="review-draft" :aria-label="`Draft of your review: ${place}`">
        <header class="review-draft-head">
            <span class="review-draft-badge" :class="{ 'review-draft-badge--warning': draft.state === 'unconfirmed' }" data-testid="review-draft-badge">
                {{ badge }}
            </span>
            <span v-if="showPlace" class="review-draft-place" data-testid="review-draft-place">{{ place }}</span>
        </header>

        <PullRequestCommentComposer
            v-if="editing"
            :model-value="text"
            label="Text of the draft"
            submit-label="Save"
            busy-label="Saving…"
            placeholder="Write in Markdown. Ctrl+Enter saves, Escape cancels."
            :busy="busy"
            :blocked="blocked"
            :image-base="imageBase"
            :reserved="quoteLength"
            :posted="posted"
            @update:model-value="text = $event"
            @submit="save"
            @cancel="editing = false"
        />
        <p v-else-if="draft.kind === 'status'" class="review-draft-status" data-testid="review-draft-body">
            Changes the status of the thread to <strong>{{ threadStatusLabel(draft.status ?? '') }}</strong>.
        </p>
        <PostedCommentBody
            v-else
            class="markdown-content posted-comment-content review-draft-body"
            :comment="rendered"
            :file-path="draft.anchor?.path ?? null"
            data-testid="review-draft-body"
        />

        <p v-if="message" class="review-draft-message" data-testid="review-draft-message">{{ message }}</p>

        <div v-if="!editing && draft.state !== 'posting'" class="review-draft-actions">
            <button
                v-if="draft.kind !== 'status' && !unlicensed"
                type="button"
                class="review-draft-action"
                :disabled="blocked"
                data-testid="review-draft-edit"
                @click="edit"
            >Edit</button>
            <button
                v-if="replaceable && !unlicensed"
                type="button"
                class="review-draft-action"
                :disabled="blocked"
                data-testid="review-draft-general"
                @click="review.makeGeneral(draft.id)"
            >Make it a general comment</button>
            <button
                v-if="!unlicensed"
                type="button"
                class="review-draft-action"
                :disabled="blocked || editedElsewhere || comments.throttled.value || !comments.canComment.value"
                :title="postReason"
                data-testid="review-draft-post"
                @click="review.post(draft.id)"
            >{{ posting ? 'Posting…' : draft.state === 'unconfirmed' ? 'Post again' : 'Post now' }}</button>
            <button type="button" class="review-draft-action" :disabled="blocked" data-testid="review-draft-delete" @click="review.remove(draft.id)">Delete</button>
        </div>
    </article>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'
import { lineCommentBody } from '@/features/pull-requests/pullRequestCommentRules'
import { draftPlace, LINE_REFUSALS, OPEN_EDIT_REASON } from '@/features/pull-requests/pullRequestReviewRules'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import PostedCommentBody from '@/features/reviews/components/PostedCommentBody.vue'
import { renderComment, type CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import { threadStatusLabel } from '@/features/reviews/threadDisplay'
import type { PullRequestReviewDraft } from '@/services/pullRequestReviewDraftsService'

const props = withDefaults(defineProps<{
    draft: PullRequestReviewDraft
    review: UsePullRequestReviewDrafts
    comments: UsePullRequestComments
    imageBase?: CommentImageBase | null
    /** Whether the card names the place of the draft, as in the dialog, where the draft stands outside its place. */
    showPlace?: boolean
}>(), {
    imageBase: null,
    showPlace: false,
})

const editing = ref(false)
const text = ref('')

const place = computed(() => draftPlace(props.draft))
const posted = computed(() => {
    const quote = props.draft.anchor?.quote ?? null
    return quote ? (value: string) => lineCommentBody(value, quote) : null
})
const quoteLength = computed(() => (posted.value ? posted.value('').length : 0))
const rendered = computed(() => renderComment(posted.value ? posted.value(props.draft.text ?? '') : props.draft.text ?? '', { images: props.imageBase }))

const request = computed(() => props.review.running.value)
const blocked = computed(() => !!request.value || !!props.comments.writing.value)
// Without the license, a user can only delete a draft.
const unlicensed = computed(() => props.comments.unlicensedMessage.value ?? undefined)
const busy = computed(() => request.value?.action === 'save' && request.value.draftId === props.draft.id)
const posting = computed(() => request.value?.action === 'post' && request.value.draftId === props.draft.id)
// The same draft can have a card at its place and one in the dialog.
const editedElsewhere = computed(() => !editing.value && props.review.edited.value.includes(props.draft.id))
const postReason = computed(() => {
    if (!props.comments.canComment.value) return props.comments.access.value?.message ?? undefined
    return editedElsewhere.value ? OPEN_EDIT_REASON : undefined
})
const replaceable = computed(() => props.draft.kind === 'line' && LINE_REFUSALS.has(props.draft.refusalCode ?? ''))

const badge = computed(() => {
    if (props.draft.state === 'unconfirmed') return 'Not confirmed'
    return props.draft.state === 'posting' || posting.value ? 'Posting' : 'Draft'
})
const message = computed(() => {
    if (props.draft.state === 'unconfirmed') {
        const provider = providerLabel(props.comments.provider.value)
        return `${provider} did not confirm this comment. Check the conversation first. Post the draft again if the comment is missing, or delete the draft if it is there.`
    }
    return props.draft.refusalMessage
})

function edit(): void {
    text.value = props.draft.text ?? ''
    editing.value = true
}

async function save(): Promise<void> {
    if (await props.review.save(props.draft.id, text.value)) editing.value = false
}

// Submit review would post the stored text, so the review knows which drafts have an open editor.
watch(editing, (open) => props.review.setEditing(props.draft.id, open))
onBeforeUnmount(() => {
    if (editing.value) props.review.setEditing(props.draft.id, false)
})
</script>

<style scoped>
.review-draft {
    display: flex;
    flex-direction: column;
    gap: 0.45rem;
    padding: 0.65rem 0.85rem;
    border: 1px dashed var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    font-family: 'Inter', sans-serif;
    white-space: normal;
}

.review-draft-head {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.5rem;
    font-size: 0.78rem;
}

.review-draft-badge {
    padding: 0.05rem 0.45rem;
    border-radius: var(--radius-xs);
    background: var(--color-accent-soft);
    color: var(--color-text);
    font-size: 0.72rem;
    font-weight: 600;
}

.review-draft-badge--warning {
    background: transparent;
    color: var(--color-warning);
    border: 1px solid currentColor;
}

.review-draft-place {
    color: var(--color-text-muted);
    overflow-wrap: anywhere;
}

.review-draft-body,
.review-draft-status {
    margin: 0;
    font-size: 0.88rem;
    line-height: 1.5;
    overflow-wrap: anywhere;
}

.review-draft-body :deep(> :first-child),
.review-draft-body :deep(> div > :first-child) {
    margin-top: 0;
}

.review-draft-body :deep(> :last-child),
.review-draft-body :deep(> div > :last-child) {
    margin-bottom: 0;
}

.review-draft-message {
    margin: 0;
    font-size: 0.8rem;
    color: var(--color-warning);
}

.review-draft-actions {
    display: flex;
    flex-wrap: wrap;
    gap: 0.9rem;
}

.review-draft-action {
    padding: 0;
    border: 0;
    background: none;
    color: var(--color-accent);
    font: inherit;
    font-size: 0.78rem;
    cursor: pointer;
}

.review-draft-action:hover:not(:disabled) {
    text-decoration: underline;
}

.review-draft-action:disabled {
    cursor: not-allowed;
    opacity: 0.6;
}
</style>
