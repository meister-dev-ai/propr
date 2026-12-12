<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div v-if="actions.canVote.value" ref="rootRef" class="vote-control" data-testid="pr-vote-control">
        <span v-if="actions.pending.value" class="vote-pending" role="status" data-testid="pr-vote-pending">
            {{ actions.pendingLabel.value }}
        </span>
        <div class="vote-split" :class="'vote-split--' + tone">
            <button
                ref="mainRef"
                type="button"
                class="vote-main"
                :disabled="mainDisabled"
                :title="mainTitle"
                :aria-busy="!!actions.writing.value"
                data-testid="pr-vote-main"
                @click="pressMain"
            >
                <v-progress-circular v-if="actions.writing.value" indeterminate size="12" width="2" class="vote-progress" />
                <i v-else :class="mainIcon" aria-hidden="true"></i>
                <span>{{ mainLabel }}</span>
            </button>
            <button
                ref="toggleRef"
                type="button"
                class="vote-toggle"
                :disabled="!!actions.writing.value || actions.actionRunning.value || !!unavailable"
                :title="unavailable ?? undefined"
                :aria-expanded="isOpen"
                :aria-controls="isOpen ? menuId : undefined"
                aria-label="Votes on the pull request"
                data-testid="pr-vote-menu-toggle"
                @click="toggle"
            >
                <i class="fi fi-rr-angle-small-down" aria-hidden="true"></i>
            </button>
        </div>
        <div v-if="isOpen" :id="menuId" class="card vote-menu" data-testid="pr-vote-menu">
            <p v-if="token" class="vote-menu-account" data-testid="pr-vote-account">
                Voting as <strong>{{ token.accountLogin }}</strong> with the token <strong>{{ token.displayName }}</strong>.
            </p>
            <p v-if="actions.checking.value" class="vote-menu-checking" data-testid="pr-vote-checking">
                Reading the votes from {{ providerName }}…
            </p>
            <p v-if="sharedReason" class="vote-menu-reason" data-testid="pr-vote-reason">{{ sharedReason }}</p>
            <ul class="vote-menu-list" aria-label="Votes">
                <li v-for="vote in actions.votes.value" :key="vote.name">
                    <button
                        type="button"
                        class="vote-menu-item"
                        :class="{ 'vote-menu-item--current': isCurrent(vote.name) }"
                        :disabled="!vote.available || blocked"
                        :aria-pressed="isCurrent(vote.name)"
                        :data-vote="vote.name"
                        data-testid="pr-vote-choice"
                        @click="choose(vote.name)"
                    >
                        <i :class="voteIcon(vote.name)" aria-hidden="true"></i>
                        <span class="vote-menu-label" data-testid="pr-vote-choice-label">{{ vote.label }}{{ vote.requiresText ? '…' : '' }}</span>
                        <span v-if="isCurrent(vote.name)" class="vote-menu-current" data-testid="pr-vote-current">Your vote</span>
                    </button>
                    <p
                        v-if="vote.message && !sharedReason"
                        class="vote-menu-note"
                        :class="{ 'vote-menu-note--refused': !vote.available }"
                        data-testid="pr-vote-choice-message"
                    >{{ vote.message }}</p>
                </li>
            </ul>
        </div>
        <PullRequestChangeRequestDialog
            :actions="actions"
            :number="number"
            :image-base="imageBase"
            @load-new-commits="emit('load-new-commits')"
        />
    </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import PullRequestChangeRequestDialog from '@/features/pull-requests/components/PullRequestChangeRequestDialog.vue'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { castVoteLabel, directVote, sharedVoteReason, unavailableVoteReason, voteIcon } from '@/features/pull-requests/pullRequestVoteRules'
import type { UsePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'

const props = withDefaults(defineProps<{
    actions: UsePullRequestActions
    /** The number of the pull request, which the dialog of a change request names. */
    number: number
    imageBase?: CommentImageBase | null
}>(), {
    imageBase: null,
})

const emit = defineEmits<{ 'load-new-commits': [] }>()

const rootRef = ref<HTMLElement | null>(null)
const mainRef = ref<HTMLButtonElement | null>(null)
const toggleRef = ref<HTMLButtonElement | null>(null)
const isOpen = ref(false)
const menuId = useId()

const token = computed(() => props.actions.access.value?.token ?? null)
const providerName = computed(() => providerLabel(props.actions.provider.value))
const shownVote = computed(() => props.actions.shownVote.value)
// Both parts are disabled while a vote runs, while the provider limits the requests, and while another action on the pull
// request runs, such as a merge.
const blocked = computed(() => !!props.actions.writing.value || props.actions.throttled.value || props.actions.actionRunning.value)
const sharedReason = computed(() => sharedVoteReason(props.actions.votes.value))
/** Why the user can cast none of the votes, which disables the button; the readiness line shows it as well. */
const unavailable = computed(() => unavailableVoteReason(props.actions.votes.value))
/** The vote that the main part casts without the menu, or null when the main part opens the menu. */
const direct = computed(() => directVote(props.actions.votes.value, shownVote.value))

const tone = computed(() => {
    switch (shownVote.value) {
        case 'approve':
        case 'approveWithSuggestions':
            return 'approved'
        case 'waitForAuthor':
            return 'waiting'
        case 'requestChanges':
        case 'reject':
            return 'rejected'
        default:
            return 'none'
    }
})

// The main part names the vote that it casts. When it opens the menu before the first vote, such as for an author whom
// the provider refuses the approval, it reads Vote.
const mainLabel = computed(() => {
    if (props.actions.writing.value) return 'Voting…'
    if (shownVote.value) return castVoteLabel(shownVote.value)
    return direct.value?.label ?? 'Vote'
})

const mainIcon = computed(() => {
    if (props.actions.pending.value) return 'fi fi-rr-clock'
    if (shownVote.value) return voteIcon(shownVote.value)
    return direct.value ? voteIcon(direct.value.name) : 'fi fi-rr-list-check'
})

// The main part casts Approve while the user has not voted, and opens the menu otherwise. When no vote is available, both
// parts are disabled and carry the reason as their title.
const mainDisabled = computed(() => blocked.value || !!unavailable.value)
const mainTitle = computed(() => {
    if (unavailable.value) return unavailable.value
    if (props.actions.pending.value) return props.actions.pendingLabel.value
    if (direct.value) return `${direct.value.label} the pull request on ${providerName.value}`
    return sharedReason.value ?? 'Choose a vote'
})

function isCurrent(name: string): boolean {
    return name !== 'reset' && name === shownVote.value
}

function open(): void {
    isOpen.value = true
    props.actions.menuOpened()
}

function close(): void {
    isOpen.value = false
}

function toggle(): void {
    if (isOpen.value) close()
    else open()
}

// Casts a vote without text. Both parts of the button are disabled while the vote runs, and a choice in the menu removes
// the focused button with the menu, so the focus moves to the first enabled part once the vote has ended. When the user
// has moved the focus elsewhere meanwhile, the focus stays there.
async function castAndRefocus(name: string, first: HTMLButtonElement | null): Promise<void> {
    await props.actions.choose(name)
    await nextTick()
    const active = document.activeElement
    if (active && active !== document.body && !rootRef.value?.contains(active)) return
    const target = [first, toggleRef.value, mainRef.value].find((button) => button?.isConnected && !button.disabled)
    target?.focus()
}

function pressMain(): void {
    if (direct.value) {
        close()
        void castAndRefocus(direct.value.name, mainRef.value)
        return
    }
    toggle()
}

// A vote with text opens its dialog, which returns the focus to the toggle when it closes.
function choose(name: string): void {
    close()
    if (props.actions.votes.value.find((vote) => vote.name === name)?.requiresText) {
        void nextTick(() => toggleRef.value?.focus())
        void props.actions.choose(name)
        return
    }
    void castAndRefocus(name, toggleRef.value)
}

function handleDocumentClick(event: MouseEvent): void {
    const target = event.target as Node | null
    if (isOpen.value && rootRef.value && target && !rootRef.value.contains(target)) close()
}

function handleKeydown(event: KeyboardEvent): void {
    if (isOpen.value && event.key === 'Escape') {
        close()
        toggleRef.value?.focus()
    }
}

// The menu belongs to the pull request on screen; a vote control without votes, such as after a refused token, closes it.
watch(() => props.actions.canVote.value, (can) => {
    if (!can) close()
})

onMounted(() => {
    document.addEventListener('click', handleDocumentClick)
    document.addEventListener('keydown', handleKeydown)
})

onBeforeUnmount(() => {
    document.removeEventListener('click', handleDocumentClick)
    document.removeEventListener('keydown', handleKeydown)
})
</script>

<style scoped>
.vote-control {
    position: relative;
    display: inline-flex;
    align-items: center;
    gap: 0.4rem;
}

.vote-split {
    display: inline-flex;
    align-items: stretch;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text-muted);
}

.vote-split--approved {
    border-color: var(--color-success);
    background: var(--color-success-soft);
    color: var(--color-success);
}

.vote-split--waiting {
    border-color: var(--color-warning);
    background: var(--color-warning-soft);
    color: var(--color-warning);
}

.vote-split--rejected {
    border-color: var(--color-danger);
    background: var(--color-danger-soft);
    color: var(--color-danger);
}

.vote-main,
.vote-toggle {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    border: 0;
    background: transparent;
    color: inherit;
    font: inherit;
    font-size: 0.8rem;
    font-weight: 600;
    line-height: 1;
    cursor: pointer;
    white-space: nowrap;
}

.vote-main {
    padding: 0.35rem 0.6rem;
}

.vote-toggle {
    padding: 0.35rem 0.4rem;
    border-left: 1px solid currentcolor;
}

.vote-split--none .vote-toggle {
    border-left-color: var(--color-border);
}

.vote-main:hover:not(:disabled),
.vote-toggle:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--color-text);
}

.vote-main:disabled,
.vote-toggle:disabled {
    opacity: 0.6;
    cursor: not-allowed;
}

.vote-progress {
    color: currentcolor;
}

.vote-pending {
    font-size: 0.75rem;
    color: var(--color-text-muted);
    white-space: nowrap;
}

.vote-menu {
    position: absolute;
    top: calc(100% + 0.35rem);
    right: 0;
    z-index: 50;
    display: flex;
    flex-direction: column;
    gap: 0.35rem;
    width: max-content;
    min-width: 15rem;
    max-width: 24rem;
    padding: 0.5rem;
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.35);
}

.vote-menu-account,
.vote-menu-checking,
.vote-menu-reason {
    margin: 0;
    padding: 0.1rem 0.35rem;
    font-size: 0.78rem;
    line-height: 1.4;
    color: var(--color-text-muted);
}

.vote-menu-account strong {
    color: var(--color-text);
    font-weight: 600;
}

.vote-menu-reason {
    padding: 0.4rem 0.5rem;
    border-radius: var(--radius-sm);
    background: var(--color-warning-soft);
    color: var(--color-text);
}

.vote-menu-list {
    display: flex;
    flex-direction: column;
    gap: 0.1rem;
    margin: 0;
    padding: 0;
    list-style: none;
}

.vote-menu-item {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    width: 100%;
    padding: 0.45rem 0.5rem;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.85rem;
    text-align: left;
    cursor: pointer;
}

.vote-menu-item:hover:not(:disabled) {
    background: var(--surface-hover);
}

.vote-menu-item:disabled {
    opacity: 0.55;
    cursor: not-allowed;
}

.vote-menu-item--current {
    background: var(--color-accent-soft);
}

.vote-menu-label {
    flex: 1 1 auto;
}

.vote-menu-current {
    font-size: 0.72rem;
    color: var(--color-text-muted);
}

.vote-menu-note {
    margin: 0 0 0.25rem;
    padding: 0 0.5rem 0 2rem;
    font-size: 0.75rem;
    line-height: 1.4;
    color: var(--color-text-muted);
}

.vote-menu-note--refused {
    color: var(--color-warning);
}
</style>
