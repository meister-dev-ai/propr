<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="review.active.value" class="review-bar" role="status" data-testid="review-bar">
        <p class="review-bar-text">
            <strong data-testid="review-bar-count">{{ count }}</strong>
            <span>{{ hint }}</span>
        </p>
        <div class="review-bar-actions">
            <button
                type="button"
                class="btn-secondary review-bar-button"
                :disabled="!!review.running.value"
                data-testid="review-discard"
                @click="review.askDiscard()"
            >Discard</button>
            <button type="button" class="btn-primary review-bar-button" data-testid="review-open-submit" @click="review.openSubmit()">Submit review…</button>
        </div>
    </div>
    <p v-if="review.loadError.value" class="review-bar-error" role="status" data-testid="review-load-error">
        {{ review.loadError.value }}
        <button type="button" class="review-bar-retry" @click="review.load()">Retry</button>
    </p>
    <p v-if="review.notice.value && !review.submitOpen.value" class="review-bar-error" role="alert" data-testid="review-notice">{{ review.notice.value }}</p>
    <ConfirmDialog
        :open="review.discardQuestion.value"
        message="Delete every draft of your review? The comments that you posted already stay."
        confirm-label="Discard"
        cancel-label="Keep the drafts"
        @confirm="review.confirmDiscard()"
        @cancel="review.keep()"
    />
</template>

<script setup lang="ts">
import { computed } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'

const props = defineProps<{ review: UsePullRequestReviewDrafts }>()

const count = computed(() => {
    const drafts = props.review.drafts.value.length
    return drafts === 1 ? 'Your review has 1 draft.' : `Your review has ${drafts} drafts.`
})
const hint = computed(() => {
    const waiting = props.review.drafts.value.filter((draft) => draft.refusalCode || draft.state === 'unconfirmed').length
    if (waiting > 0) return waiting === 1 ? '1 of them needs your attention.' : `${waiting} of them need your attention.`
    return 'Only you see the drafts until you submit the review.'
})
</script>

<style scoped>
.review-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 0.75rem;
    margin-top: 0.75rem;
    padding: 0.5rem 0.9rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: var(--color-accent-soft);
}

.review-bar-text {
    display: flex;
    flex-wrap: wrap;
    gap: 0.4rem;
    margin: 0;
    font-size: 0.85rem;
}

.review-bar-text span {
    color: var(--color-text-muted);
}

.review-bar-actions {
    display: flex;
    gap: 0.5rem;
}

.review-bar-button {
    padding: 0.3rem 0.8rem;
    font-size: 0.8rem;
}

.review-bar-error {
    margin: 0.5rem 0 0;
    font-size: 0.82rem;
    color: var(--color-danger);
}

.review-bar-retry {
    padding: 0;
    border: 0;
    background: none;
    color: var(--color-accent);
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
}
</style>
