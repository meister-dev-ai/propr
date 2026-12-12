<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <Teleport to="body">
        <dialog
            v-if="vote"
            ref="dialog"
            class="change-request-frame"
            :aria-labelledby="`${id}-title`"
            :aria-describedby="`${id}-hint`"
            tabindex="-1"
            data-testid="pr-change-request-dialog"
            @keydown="onDialogKeydown"
            @cancel="onCancel"
        >
            <div ref="body" class="confirm-dialog change-request-dialog">
                <h3 :id="`${id}-title`" class="change-request-title">{{ vote.label }} on #{{ number }}</h3>
                <p :id="`${id}-hint`" class="change-request-hint">
                    Describe the changes that you want the author to make. {{ providerName }} shows the text with your review.
                </p>
                <PullRequestCommentComposer
                    :model-value="actions.draft.value"
                    label="Text of the change request"
                    :submit-label="vote.label"
                    busy-label="Sending…"
                    placeholder="Write in Markdown. Ctrl+Enter sends, Escape cancels."
                    :busy="busy"
                    :blocked="actions.throttled.value"
                    :notice="actions.noticeInDialog.value ? actions.notice.value : null"
                    :image-base="imageBase"
                    @update:model-value="actions.setDraft"
                    @submit="actions.submitText()"
                    @cancel="actions.closeText()"
                >
                    <template #notice="{ notice }">
                        <button
                            v-if="notice.code === 'revision_changed'"
                            type="button"
                            class="change-request-load"
                            data-testid="pr-vote-load-new-commits"
                            @click="emit('load-new-commits')"
                        >Load the new commits</button>
                    </template>
                </PullRequestCommentComposer>
            </div>
        </dialog>
    </Teleport>
</template>

<script setup lang="ts">
import { computed, ref, useId } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'

const props = withDefaults(defineProps<{
    actions: UsePullRequestActions
    /** The number of the pull request, which the title names. */
    number: number
    imageBase?: CommentImageBase | null
}>(), {
    imageBase: null,
})

const emit = defineEmits<{ 'load-new-commits': [] }>()

const id = useId()
const vote = computed(() => props.actions.textVote.value)
const busy = computed(() => !!vote.value && props.actions.writing.value === vote.value.name)
const providerName = computed(() => providerLabel(props.actions.provider.value))

// The text area of the composer takes the focus when the dialog opens. Escape and Cancel close the dialog and keep the
// text for the next opening.
const body = ref<HTMLElement>()
const textArea = computed(() => body.value?.querySelector('textarea') ?? null)
const { dialog, onKeydown, onCancel } = useModalDialog(() => !!vote.value, () => props.actions.closeText(), textArea)

// During the composition of an input method, Escape and Enter belong to the input method, such as to dismiss its
// candidates, so the dialog leaves them alone.
function onDialogKeydown(event: KeyboardEvent): void {
    if (!event.isComposing) onKeydown(event)
}
</script>

<style scoped>
.change-request-frame {
    max-width: none;
    margin: auto;
    padding: 0;
    border: none;
    background: transparent;
    color: var(--color-text);
}

.change-request-frame::backdrop {
    background: rgba(0, 0, 0, 0.7);
    backdrop-filter: blur(4px);
}

.change-request-dialog {
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
    width: min(40rem, 92vw);
    min-width: 0;
    padding: 1.5rem;
}

.change-request-title {
    margin: 0;
    font-size: 1.05rem;
}

.change-request-hint {
    margin: 0;
    font-size: 0.85rem;
    line-height: 1.5;
    color: var(--color-text-muted);
}

.change-request-load {
    padding: 0;
    border: 0;
    background: none;
    color: var(--color-accent);
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
}
</style>
