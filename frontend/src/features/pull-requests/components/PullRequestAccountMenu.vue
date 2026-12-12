<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="shown" ref="rootRef" class="account-menu">
        <button
            ref="triggerRef"
            type="button"
            class="account-trigger"
            :class="{ 'account-trigger--attention': !login }"
            :aria-expanded="isOpen"
            :aria-controls="panelId"
            :aria-label="login ? `Your account ${login}. Show the details` : undefined"
            data-testid="pr-account"
            @click="isOpen = !isOpen"
        >
            <i :class="login ? 'fi fi-rr-user' : 'fi fi-rr-user-add'" aria-hidden="true"></i>
            <span>{{ label }}</span>
            <i class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
        </button>
        <div v-if="isOpen" :id="panelId" class="card account-panel" data-testid="pr-account-panel">
            <p v-if="error" data-testid="comment-access-error">
                ProPR could not check whether you can comment. {{ error }}
                <button type="button" class="account-button" data-testid="comment-access-retry" @click="comments.loadAccess()">Retry</button>
            </p>
            <p v-else-if="login && token" data-testid="comment-access-account">
                You act as <strong>{{ login }}</strong> with the token <strong>{{ token.displayName }}</strong>.
            </p>
            <p v-else data-testid="comment-access-reason">{{ access?.message || 'You cannot comment on this pull request.' }}</p>
            <ul v-if="notes.length > 0" class="account-notes" data-testid="pr-account-notes">
                <li v-for="note in notes" :key="note">{{ note }}</li>
            </ul>
            <PullRequestSettingsLink v-if="offersLink" class="account-link" />
        </div>
    </div>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, useId } from 'vue'
import PullRequestSettingsLink from '@/features/pull-requests/components/PullRequestSettingsLink.vue'
import { UNLICENSED_CODE } from '@/features/pull-requests/pullRequestActionsLicense'
import { offersSettingsLink } from '@/features/pull-requests/pullRequestCommentRules'
import { authorNote, offersVoteSettingsLink, unavailableVoteReason } from '@/features/pull-requests/pullRequestVoteRules'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'

// The account with which the user comments, votes and merges, in the row below the title. The panel holds what limits the
// user on this pull request, such as a missing token or a vote that the provider does not accept from the author.
const props = defineProps<{
    comments: UsePullRequestComments
    actions: UsePullRequestActions
    merge: UsePullRequestMerge
}>()

const rootRef = ref<HTMLElement | null>(null)
const triggerRef = ref<HTMLButtonElement | null>(null)
const panelId = useId()
const isOpen = ref(false)

// The access for actions is read with the view and again after each action, so it names the token that ProPR uses now. The
// access for comments, which the Conversation and Changes tabs read, stands in while the access for actions is not read
// or refuses every action. The account is shown when either access lets the user write.
const access = computed(() => {
    const actions = props.actions.access.value
    const comments = props.comments.access.value
    return [actions, comments].find((candidate) => !!candidate && !candidate.code) ?? actions ?? comments
})
const error = computed(() => props.comments.accessError.value)
const token = computed(() => access.value?.token ?? null)
const login = computed(() => (!error.value && !access.value?.code && token.value?.accountLogin) || null)
const shown = computed(() => !!error.value || (!!access.value && access.value.code !== UNLICENSED_CODE))
const label = computed(() => {
    if (error.value) return 'Account not checked'
    if (login.value) return login.value
    if (access.value?.code === 'no_covering_token') return 'Connect your account'
    return offersSettingsLink(access.value?.code) ? 'Check your account' : 'Read only'
})
const notes = computed(() => {
    const actionAccess = props.actions.access.value
    const state = actionAccess?.readiness?.state
    const open = state !== 'merged' && state !== 'closed'
    const texts = [
        login.value ? props.comments.access.value?.statusNote : null,
        login.value && actionAccess?.code ? actionAccess.message : null,
        open && props.actions.canVote.value ? unavailableVoteReason(props.actions.votes.value) : null,
        authorNote(actionAccess),
        props.merge.lineReason.value,
    ]
    return [...new Set(texts.filter((text): text is string => !!text))]
})
const offersLink = computed(() =>
    !error.value && (offersSettingsLink(access.value?.code) || offersVoteSettingsLink(props.actions.access.value?.code)))

function onPointer(event: MouseEvent): void {
    if (isOpen.value && !event.composedPath().includes(rootRef.value as EventTarget)) isOpen.value = false
}

// Escape closes the panel. When the focus is in the panel, it moves to the trigger.
function onKeydown(event: KeyboardEvent): void {
    if (!isOpen.value || event.key !== 'Escape') return
    const focusInside = !!rootRef.value?.contains(document.activeElement)
    isOpen.value = false
    if (focusInside) triggerRef.value?.focus()
}

onMounted(() => {
    document.addEventListener('click', onPointer)
    document.addEventListener('keydown', onKeydown)
})
onBeforeUnmount(() => {
    document.removeEventListener('click', onPointer)
    document.removeEventListener('keydown', onKeydown)
})
</script>

<style scoped>
.account-menu {
    position: relative;
    display: inline-flex;
}

.account-trigger {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.15rem 0.5rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    background: transparent;
    color: var(--color-text-muted);
    font: inherit;
    font-size: 0.78rem;
    cursor: pointer;
}

.account-trigger:hover {
    color: var(--color-text);
}

.account-trigger--attention {
    background: var(--color-accent-soft);
    color: var(--color-text);
}

.account-panel {
    position: absolute;
    top: calc(100% + 0.35rem);
    right: 0;
    z-index: 50;
    display: flex;
    flex-direction: column;
    gap: 0.5rem;
    width: max-content;
    max-width: min(24rem, calc(100vw - 2rem));
    padding: 0.75rem 0.9rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
    color: var(--color-text);
    font-size: 0.82rem;
    line-height: 1.45;
}

.account-panel p {
    margin: 0;
}

.account-notes {
    display: flex;
    flex-direction: column;
    gap: 0.35rem;
    margin: 0;
    padding: 0;
    color: var(--color-text-muted);
    list-style: none;
}

.account-link,
.account-button {
    color: var(--color-accent);
}

.account-button {
    padding: 0;
    border: 0;
    background: none;
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
}
</style>
