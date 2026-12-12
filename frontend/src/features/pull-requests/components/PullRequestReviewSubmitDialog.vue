<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <Teleport to="body">
        <dialog
            v-if="review.submitOpen.value"
            ref="dialog"
            class="submit-review-frame"
            :aria-labelledby="`${id}-title`"
            :aria-describedby="`${id}-hint`"
            tabindex="-1"
            data-testid="review-submit-dialog"
            @keydown="onDialogKeydown"
            @cancel="onCancel"
        >
            <form class="confirm-dialog submit-review" @submit.prevent="submit">
                <h3 :id="`${id}-title`" class="submit-review-title">Submit review on #{{ number }}</h3>
                <p :id="`${id}-hint`" class="submit-review-hint">
                    ProPR posts the drafts one after the other on {{ providerName }}{{ account ? ` as ${account}` : '' }}. A draft that {{ providerName }} refuses stays in your review.
                </p>
                <ul class="submit-review-list" aria-label="Drafts of your review">
                    <li v-for="draft in review.drafts.value" :key="draft.id">
                        <PullRequestReviewDraftCard :draft="draft" :review="review" :comments="comments" :image-base="imageBase" show-place />
                    </li>
                </ul>
                <label v-if="votes.length > 0" class="submit-review-vote">
                    Your vote
                    <select v-model="vote" :disabled="submitting || actions.throttled.value" data-testid="review-vote">
                        <option value="">No vote</option>
                        <option v-for="option in votes" :key="option.name" :value="option.name">{{ option.label }}{{ option.requiresText ? '…' : '' }}</option>
                    </select>
                    <span class="submit-review-vote-note" data-testid="review-vote-note">{{ voteNote }}</span>
                </label>
                <p v-if="notice" class="submit-review-notice" role="alert" data-testid="review-submit-notice">{{ notice }}</p>
                <div class="confirm-dialog-actions">
                    <button type="button" class="btn-secondary" :disabled="submitting" data-testid="review-submit-cancel" @click="review.closeSubmit()">Close</button>
                    <button type="submit" class="btn-primary" :disabled="!ready" :title="reason ?? undefined" data-testid="review-submit">
                        {{ submitting ? 'Posting…' : submitLabel(review.submittable.value.length) }}
                    </button>
                </div>
            </form>
        </dialog>
    </Teleport>
</template>

<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'
import PullRequestReviewDraftCard from '@/features/pull-requests/components/PullRequestReviewDraftCard.vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { OPEN_EDIT_REASON, reviewVotes, submitLabel } from '@/features/pull-requests/pullRequestReviewRules'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'

const props = withDefaults(defineProps<{
    review: UsePullRequestReviewDrafts
    comments: UsePullRequestComments
    /** The votes of the user, one of which can follow the comments. */
    actions: UsePullRequestActions
    number: number
    imageBase?: CommentImageBase | null
}>(), {
    imageBase: null,
})

const id = useId()
const vote = ref('')
const providerName = computed(() => providerLabel(props.comments.provider.value))
const account = computed(() => props.comments.ownLogin.value)
const votes = computed(() => (props.actions.canVote.value ? reviewVotes(props.actions.votes.value) : []))
const submitting = computed(() => props.review.running.value?.action === 'submit')
/** Why the user cannot post now, or null. */
const reason = computed(() => {
    if (!props.comments.canComment.value) return props.comments.access.value?.message ?? props.comments.accessError.value
    return props.review.edited.value.length > 0 ? OPEN_EDIT_REASON : null
})
const voteNote = computed(() => {
    if (props.actions.throttled.value) return `${providerName.value} limits your requests now. Vote later.`
    return votes.value.find((option) => option.name === vote.value)?.requiresText
        ? 'ProPR asks for the text of the vote after it has posted every draft.'
        : 'ProPR casts the vote after it has posted every draft.'
})
const ready = computed(() =>
    reason.value === null && !props.review.running.value && !props.comments.writing.value && !props.comments.throttled.value && props.review.submittable.value.length > 0)
const notice = computed(() => props.review.notice.value || reason.value)

const { dialog, onKeydown, onCancel } = useModalDialog(() => props.review.submitOpen.value, () => props.review.closeSubmit())

watch(() => props.review.submitOpen.value, (open) => {
    if (open) vote.value = ''
})

// An open text box of a draft handles Escape itself, and during the composition of an input method the key belongs to the
// input method.
function onDialogKeydown(event: KeyboardEvent): void {
    if (!event.isComposing && !event.defaultPrevented) onKeydown(event)
}

// A vote that needs a text, such as a change request on GitHub, opens its own dialog after the comments were posted.
async function submit(): Promise<void> {
    if (!ready.value) return
    const chosen = props.actions.throttled.value ? '' : vote.value
    if (!await props.review.submit() || !chosen) return
    if (!await props.actions.choose(chosen)) props.review.notice.value = 'ProPR posted your comments and did not cast your vote. Vote again in the header.'
}
</script>

<style scoped>
.submit-review-frame {
    max-width: none;
    margin: auto;
    padding: 0;
    border: none;
    background: transparent;
    color: var(--color-text);
}

.submit-review-frame::backdrop {
    background: rgba(0, 0, 0, 0.7);
    backdrop-filter: blur(4px);
}

.submit-review {
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
    width: min(46rem, 92vw);
    min-width: 0;
    max-height: 88vh;
    padding: 1.5rem;
}

.submit-review-title {
    margin: 0;
    font-size: 1.05rem;
}

.submit-review-hint {
    margin: 0;
    font-size: 0.85rem;
    line-height: 1.5;
    color: var(--color-text-muted);
}

.submit-review-list {
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
    min-height: 0;
    margin: 0;
    padding: 0;
    overflow-y: auto;
    list-style: none;
}

.submit-review-vote {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.6rem;
    font-size: 0.85rem;
}

.submit-review-vote select {
    width: auto;
}

.submit-review-vote-note {
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.submit-review-notice {
    margin: 0;
    font-size: 0.82rem;
    color: var(--color-warning);
}
</style>
