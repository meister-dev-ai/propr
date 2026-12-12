<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <Teleport to="body">
        <dialog
            v-if="merge.isOpen.value"
            ref="dialog"
            class="merge-frame"
            :aria-labelledby="`${id}-title`"
            tabindex="-1"
            data-testid="pr-merge-dialog"
            @keydown="onKeydown"
            @cancel="onCancel"
        >
            <form class="confirm-dialog merge-dialog" novalidate @submit.prevent="merge.submit()">
                <h3 :id="`${id}-title`" class="merge-title" data-testid="pr-merge-title">{{ merge.label.value }} pull request #{{ number }}</h3>
                <p class="merge-summary">
                    <span v-if="sourceBranch || targetBranch" class="merge-branches" data-testid="pr-merge-branches">
                        <code>{{ sourceBranch ?? '—' }}</code> → <code>{{ targetBranch ?? '—' }}</code>
                    </span>
                    <span v-if="merge.headSha.value" data-testid="pr-merge-head">
                        Merges the head commit <code>{{ shortSha(merge.headSha.value) }}</code>
                    </span>
                </p>
                <p v-if="merge.preparing.value" class="merge-line" role="status" data-testid="pr-merge-checking">
                    Reading the pull request from {{ merge.providerName.value }}…
                </p>
                <p v-if="blockers.length > 0" class="merge-blockers" data-testid="pr-merge-blockers">
                    <span class="merge-blockers-label">Blocked:</span>
                    <span v-for="blocker in blockers" :key="blocker" class="merge-blocker" data-testid="pr-merge-blocker">{{ blocker }}</span>
                </p>
                <p v-if="actionMessage" class="merge-line" data-testid="pr-merge-action-message">{{ actionMessage }}</p>

                <div v-if="form" class="merge-fields">
                    <label v-if="fields.strategies.length > 0" class="merge-field">
                        <span class="merge-label">Merge strategy</span>
                        <select v-model="form.strategy" :disabled="locked" data-testid="pr-merge-strategy">
                            <option v-for="strategy in fields.strategies" :key="strategy.name" :value="strategy.name">{{ strategy.label }}</option>
                        </select>
                    </label>
                    <p v-else-if="fields.method" class="merge-line" data-testid="pr-merge-method">
                        Merge method of the project: {{ fields.method }}
                    </p>
                    <label v-if="fields.squash === 'optional'" class="merge-check">
                        <input v-model="form.squash" type="checkbox" :disabled="locked" data-testid="pr-merge-squash" />
                        <span>Squash commits</span>
                    </label>
                    <p v-else-if="fields.squash" class="merge-line" data-testid="pr-merge-squash-fixed">
                        {{ fields.squash === 'always' ? 'The project squashes the commits of every merge.' : 'The project does not squash commits.' }}
                    </p>
                    <label v-if="fields.message" class="merge-field">
                        <span class="merge-label">Merge commit message</span>
                        <textarea
                            v-model="form.message"
                            rows="3"
                            :maxlength="MERGE_MESSAGE_LIMIT"
                            :disabled="locked"
                            :placeholder="`Leave it empty, and ${merge.providerName.value} writes its default message.`"
                            data-testid="pr-merge-message"
                        ></textarea>
                    </label>
                    <template v-if="fields.deletion">
                        <label class="merge-check">
                            <input
                                v-model="form.deleteSourceBranch"
                                type="checkbox"
                                :disabled="locked || fields.deletionFixed"
                                data-testid="pr-merge-delete-branch"
                            />
                            <span>Delete the source branch <code v-if="sourceBranch">{{ sourceBranch }}</code></span>
                        </label>
                        <p v-if="fields.deletionFixed" class="merge-hint" data-testid="pr-merge-delete-fixed">The repository deletes merged branches itself.</p>
                    </template>
                    <label v-if="fields.workItems" class="merge-check">
                        <input v-model="form.transitionWorkItems" type="checkbox" :disabled="locked" data-testid="pr-merge-work-items" />
                        <span>Complete the linked work items</span>
                    </label>
                    <template v-if="fields.bypass">
                        <label class="merge-check">
                            <input v-model="form.bypass" type="checkbox" :disabled="locked" data-testid="pr-merge-bypass" />
                            <span>Bypass branch policies</span>
                        </label>
                        <div v-if="form.bypass" class="merge-subfields">
                            <label class="merge-field">
                                <span class="merge-label">Reason for the bypass</span>
                                <textarea
                                    v-model="form.bypassReason"
                                    rows="2"
                                    :maxlength="BYPASS_REASON_LIMIT"
                                    :disabled="locked"
                                    aria-required="true"
                                    data-testid="pr-merge-bypass-reason"
                                ></textarea>
                            </label>
                            <p class="merge-line" data-testid="pr-merge-bypass-note">
                                Azure DevOps records the bypass and the reason in the pull request. ProPR records it in the audit history of the tenant.
                            </p>
                        </div>
                    </template>
                    <p v-if="fields.note" class="merge-line" data-testid="pr-merge-options-note">{{ fields.note }}</p>
                </div>

                <div v-if="notice" class="merge-notice" :class="'merge-notice--' + notice.tone" role="alert" data-testid="pr-merge-notice">
                    <span>{{ notice.message }}</span>
                    <span v-if="notice.blockers.length > 0" class="merge-notice-blockers">
                        <span v-for="blocker in notice.blockers" :key="blocker" class="merge-blocker" data-testid="pr-merge-notice-blocker">{{ blocker }}</span>
                    </span>
                    <PullRequestSettingsLink v-if="notice.settingsLink" />
                    <button
                        v-if="notice.newCommits"
                        type="button"
                        class="merge-link-button"
                        data-testid="pr-merge-load-new-commits"
                        @click="emit('load-new-commits')"
                    >Load the new commits</button>
                </div>

                <div class="confirm-dialog-actions merge-actions">
                    <button type="button" class="btn-secondary" :disabled="merge.merging.value" data-testid="pr-merge-cancel" @click="merge.close()">
                        Cancel
                    </button>
                    <button type="submit" class="btn-primary" :disabled="!merge.canSubmit.value" :aria-busy="merge.merging.value" data-testid="pr-merge-submit">
                        {{ merge.merging.value ? merge.busyLabel.value : merge.label.value }}
                    </button>
                </div>
            </form>
        </dialog>
    </Teleport>
</template>

<script setup lang="ts">
import { computed, useId } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'
import PullRequestSettingsLink from '@/features/pull-requests/components/PullRequestSettingsLink.vue'
import { BYPASS_REASON_LIMIT, MERGE_MESSAGE_LIMIT, shortSha } from '@/features/pull-requests/pullRequestMergeRules'
import { readinessSummary } from '@/features/pull-requests/pullRequestVoteRules'
import type { UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'

const props = defineProps<{
    merge: UsePullRequestMerge
    /** The number of the pull request, which the title names. */
    number: number
    sourceBranch: string | null
    targetBranch: string | null
}>()

const emit = defineEmits<{ 'load-new-commits': [] }>()

const id = useId()
const form = computed(() => props.merge.form.value)
const fields = computed(() => props.merge.fields.value)
const notice = computed(() => props.merge.notice.value)
/** The fields stay disabled while the merge runs. */
const locked = computed(() => props.merge.merging.value)
/** The blockers of the readiness that the dialog shows. */
const blockers = computed(() => readinessSummary(props.merge.readiness.value)?.blockers ?? [])
/** Why the merge is not available, or the note of an available merge, such as the bypass that a blocked completion needs. */
const actionMessage = computed(() => props.merge.action.value?.message ?? null)

// Escape and Cancel close the dialog and keep the choices for the next opening.
const { dialog, onKeydown, onCancel } = useModalDialog(() => props.merge.isOpen.value, () => props.merge.close())
</script>

<style scoped>
.merge-frame {
    max-width: none;
    margin: auto;
    padding: 0;
    border: none;
    background: transparent;
    color: var(--color-text);
}

.merge-frame::backdrop {
    background: rgba(0, 0, 0, 0.7);
    backdrop-filter: blur(4px);
}

.merge-dialog {
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
    width: min(36rem, 92vw);
    min-width: 0;
    padding: 1.5rem;
}

.merge-title {
    margin: 0;
    font-size: 1.05rem;
}

.merge-summary {
    display: flex;
    flex-wrap: wrap;
    gap: 0.3rem 1rem;
    margin: 0;
    font-size: 0.85rem;
    color: var(--color-text-muted);
}

.merge-summary code,
.merge-check code {
    font-size: 0.8rem;
}

.merge-line,
.merge-hint {
    margin: 0;
    font-size: 0.82rem;
    line-height: 1.45;
    color: var(--color-text-muted);
}

.merge-hint {
    margin-top: -0.35rem;
    padding-left: 1.6rem;
}

.merge-blockers,
.merge-notice-blockers {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 0.3rem 0.4rem;
    margin: 0;
    font-size: 0.82rem;
}

.merge-blockers-label {
    color: var(--color-warning);
    font-weight: 600;
}

.merge-blocker {
    padding: 0.05rem 0.45rem;
    border-radius: var(--radius-pill);
    background: var(--color-muted-soft);
    color: var(--color-text);
    font-size: 0.75rem;
}

.merge-fields {
    display: flex;
    flex-direction: column;
    gap: 0.7rem;
}

.merge-field {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    margin: 0;
}

.merge-label {
    font-size: 0.82rem;
    font-weight: 600;
}

.merge-field select,
.merge-field textarea {
    width: 100%;
    font: inherit;
    font-size: 0.85rem;
}

.merge-field textarea {
    resize: vertical;
}

/* The reason of a bypass belongs to its checkbox, so it stands below the label of the checkbox. */
.merge-subfields {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    margin-top: -0.3rem;
    padding-left: 1.6rem;
}

.merge-check {
    display: flex;
    align-items: baseline;
    gap: 0.5rem;
    margin: 0;
    font-size: 0.85rem;
    cursor: pointer;
}

.merge-check input {
    flex: 0 0 auto;
    margin: 0;
}

.merge-notice {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    padding: 0.55rem 0.7rem;
    border-radius: var(--radius-sm);
    font-size: 0.82rem;
    line-height: 1.45;
}

.merge-notice--error {
    background: var(--color-danger-soft);
    color: var(--color-text);
}

.merge-notice--notice {
    background: var(--color-warning-soft);
    color: var(--color-text);
}

.merge-link-button {
    align-self: flex-start;
    padding: 0;
    border: 0;
    background: none;
    color: var(--color-accent);
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
}

.merge-actions {
    margin-top: 0.25rem;
}
</style>
