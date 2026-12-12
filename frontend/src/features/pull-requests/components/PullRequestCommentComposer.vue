<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <form
        class="comment-composer"
        :aria-label="label"
        data-testid="comment-composer"
        @submit.prevent="submit"
        @keydown="handleKeydown"
    >
        <p v-if="note" class="comment-composer-note" data-testid="comment-composer-note">
            <i class="fi fi-rr-info" aria-hidden="true"></i>
            <span>{{ note }}</span>
        </p>
        <div class="comment-composer-modes" role="group" aria-label="Write or preview the comment">
            <button
                type="button"
                class="comment-composer-mode"
                :aria-pressed="mode === 'write'"
                data-testid="comment-composer-write"
                @click="showWrite"
            >Write</button>
            <button
                type="button"
                class="comment-composer-mode"
                :aria-pressed="mode === 'preview'"
                data-testid="comment-composer-preview-mode"
                @click="mode = 'preview'"
            >Preview</button>
        </div>
        <textarea
            v-show="mode === 'write'"
            ref="textRef"
            class="comment-composer-text"
            :value="modelValue"
            :readonly="busy"
            :aria-label="label"
            :aria-invalid="tooLong"
            rows="5"
            :placeholder="placeholder ?? (review?.active
                ? 'Write in Markdown. Ctrl+Enter adds the comment to your review, Escape cancels.'
                : 'Write in Markdown. Ctrl+Enter posts, Escape cancels.')"
            data-testid="comment-composer-text"
            @input="emit('update:modelValue', ($event.target as HTMLTextAreaElement).value)"
        ></textarea>
        <div
            v-if="mode === 'preview'"
            class="comment-composer-preview markdown-content posted-comment-content"
            data-testid="comment-composer-preview"
        >
            <div v-if="modelValue.trim()" v-html="previewHtml"></div>
            <p v-else class="comment-composer-muted">Nothing to preview.</p>
        </div>
        <p
            v-if="notice"
            class="comment-composer-notice"
            :class="'comment-composer-notice--' + notice.tone"
            role="alert"
            data-testid="comment-composer-notice"
        >
            <span>{{ notice.message }}</span>
            <PullRequestSettingsLink v-if="notice.settingsLink" class="comment-composer-link" />
            <!-- The notice slot holds an action that resolves the notice, such as loading new commits. -->
            <slot name="notice" :notice="notice" />
        </p>
        <div class="comment-composer-footer">
            <span class="comment-composer-count" :class="{ 'comment-composer-count--over': tooLong }" data-testid="comment-composer-count">
                {{ (modelValue.length + reserved).toLocaleString('en-US') }} / {{ COMMENT_TEXT_LIMIT.toLocaleString('en-US') }}
            </span>
            <span v-if="tooLong" class="comment-composer-too-long" data-testid="comment-composer-too-long">
                {{ reserved > 0 ? 'The text and the quote together are' : 'The text is' }} longer than {{ COMMENT_TEXT_LIMIT.toLocaleString('en-US') }} characters.
            </span>
            <button type="button" class="btn-secondary comment-composer-button comment-composer-cancel" :disabled="busy" data-testid="comment-composer-cancel" @click="emit('cancel')">
                Cancel
            </button>
            <!-- While a review is active, the main button and Ctrl+Enter add the comment to it. -->
            <button
                v-if="review"
                type="button"
                class="btn-secondary comment-composer-button"
                :disabled="!canSubmit"
                :data-testid="review.active ? 'comment-composer-submit' : 'comment-composer-review'"
                @click="review.active ? emit('submit') : emit('review')"
            >{{ review.active ? (busy && !review.saving ? busyLabel : 'Post now') : (review.saving ? 'Saving…' : 'Start a review') }}</button>
            <button
                type="submit"
                class="btn-primary comment-composer-button"
                :disabled="!canSubmit"
                :data-testid="review?.active ? 'comment-composer-review' : 'comment-composer-submit'"
            >{{ review?.active ? (review.saving ? 'Saving…' : 'Add to review') : (busy && !review?.saving ? busyLabel : submitLabel) }}</button>
        </div>
    </form>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from 'vue'
import PullRequestSettingsLink from '@/features/pull-requests/components/PullRequestSettingsLink.vue'
import { COMMENT_TEXT_LIMIT } from '@/features/pull-requests/pullRequestCommentRules'
import type { CommentNotice } from '@/features/pull-requests/usePullRequestComments'
import { renderPostedComment, type CommentImageBase } from '@/features/reviews/postedCommentMarkdown'

const props = withDefaults(defineProps<{
    modelValue: string
    /** The accessible name of the box, such as New comment. */
    label: string
    submitLabel: string
    /** The text of the submit button while the write runs. */
    busyLabel?: string
    /** The hint in the empty text box. */
    placeholder?: string
    /** A note above the text, such as the note on a quote reply. */
    note?: string | null
    /** True while the write of this box runs: the text is read-only and the button shows the busy label. */
    busy?: boolean
    /** True while another write runs or the provider limits the account; the text stays editable. */
    blocked?: boolean
    notice?: CommentNotice | null
    imageBase?: CommentImageBase | null
    /** The characters that a quote adds to the text, which count against the limit as well. */
    reserved?: number
    /** The body that ProPR posts for the text, which the preview shows, or null when ProPR posts the text unchanged. */
    posted?: ((text: string) => string) | null
    /**
     * The review of the user, to which the composer can add the text. `active` is true while the review holds a draft, and
     * `saving` while the text is added. Null for a text that cannot become a draft, such as an edit.
     */
    review?: { active: boolean; saving: boolean } | null
}>(), {
    busyLabel: 'Posting…',
    placeholder: undefined,
    note: null,
    busy: false,
    blocked: false,
    notice: null,
    imageBase: null,
    reserved: 0,
    posted: null,
    review: null,
})

const emit = defineEmits<{
    'update:modelValue': [text: string]
    submit: []
    review: []
    cancel: []
}>()

const mode = ref<'write' | 'preview'>('write')
const textRef = ref<HTMLTextAreaElement | null>(null)

const tooLong = computed(() => props.modelValue.length + props.reserved > COMMENT_TEXT_LIMIT)
const canSubmit = computed(() => !props.busy && !props.blocked && !tooLong.value && props.modelValue.trim().length > 0)
// A link in the preview opens in a new browser tab, so following it keeps the draft.
const previewHtml = computed(() => {
    const body = props.posted ? props.posted(props.modelValue) : props.modelValue
    return renderPostedComment(body, { images: props.imageBase, linksInNewTab: true })
})

function submit(): void {
    if (!canSubmit.value) return
    if (props.review?.active) emit('review')
    else emit('submit')
}

function showWrite(): void {
    mode.value = 'write'
    void nextTick(() => textRef.value?.focus())
}

// Ctrl+Enter and Cmd+Enter post the text, and Escape cancels, in the text and in the preview. During the composition
// of an input method, Enter and Escape belong to the input method, so the composer ignores them.
function handleKeydown(event: KeyboardEvent): void {
    if (event.isComposing) return
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
        event.preventDefault()
        submit()
    } else if (event.key === 'Escape') {
        event.preventDefault()
        if (!props.busy) emit('cancel')
    }
}

onMounted(() => textRef.value?.focus())
</script>

<style scoped>
.comment-composer {
    display: flex;
    flex-direction: column;
    gap: 0.45rem;
    padding: 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}

.comment-composer-note {
    display: flex;
    align-items: flex-start;
    gap: 0.45rem;
    margin: 0;
    font-size: 0.8rem;
    color: var(--color-text-muted);
}

.comment-composer-note i {
    margin-top: 0.1rem;
    color: var(--color-accent);
}

.comment-composer-modes {
    display: flex;
    gap: 0.25rem;
}

.comment-composer-mode {
    padding: 0.2rem 0.6rem;
    border: 1px solid transparent;
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text-muted);
    font: inherit;
    font-size: 0.78rem;
    cursor: pointer;
}

.comment-composer-mode[aria-pressed='true'] {
    border-color: var(--color-border);
    background: var(--color-accent-soft);
    color: var(--color-text);
}

.comment-composer-text {
    width: 100%;
    min-height: 6rem;
    margin: 0;
    padding: 0.5rem;
    font-size: 0.85rem;
    line-height: 1.45;
    resize: vertical;
}

.comment-composer-text[readonly] {
    opacity: 0.7;
}

.comment-composer-preview {
    min-height: 6rem;
    padding: 0.5rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    font-size: 0.88rem;
    line-height: 1.5;
    overflow-wrap: anywhere;
}

.comment-composer-preview :deep(img) {
    max-width: 100%;
}

.comment-composer-muted {
    margin: 0;
    color: var(--color-text-muted);
}

.comment-composer-notice {
    display: flex;
    flex-wrap: wrap;
    gap: 0.4rem;
    margin: 0;
    font-size: 0.8rem;
}

.comment-composer-notice--error {
    color: var(--color-danger);
}

.comment-composer-notice--notice {
    color: var(--color-warning);
}

.comment-composer-link {
    color: var(--color-accent);
}

.comment-composer-footer {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: 0.5rem;
}

.comment-composer-count {
    font-family: monospace;
    font-size: 0.72rem;
    color: var(--color-text-muted);
}

.comment-composer-count--over,
.comment-composer-too-long {
    color: var(--color-danger);
}

.comment-composer-too-long {
    font-size: 0.75rem;
}

/* The counter and the notice of a long text stand left, the buttons right. */
.comment-composer-cancel {
    margin-left: auto;
}

.comment-composer-button {
    padding: 0.3rem 0.8rem;
    font-size: 0.8rem;
}
</style>
