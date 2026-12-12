<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <section class="commits-tab" :class="{ 'commits-tab-commit': commit }" aria-label="Commits" data-testid="commits-tab">
        <template v-if="commit">
            <div class="commit-header" data-testid="commit-header">
                <button type="button" class="commits-back" data-testid="commit-back" @click="emit('select', null)">
                    <i class="fi fi-rr-arrow-left" aria-hidden="true"></i> All commits
                </button>
                <div class="commit-header-main">
                    <h3 class="commit-header-subject" data-testid="commit-subject" :title="selected?.message ?? undefined">
                        {{ selected ? subjectOf(selected) : shortSha(commit) }}
                    </h3>
                    <p class="commit-meta">
                        <span v-if="selected?.authorName" data-testid="commit-author">{{ selected.authorName }}</span>
                        <time v-if="selected?.authoredAt" :datetime="selected.authoredAt" :title="formatCommentTime(selected.authoredAt)">
                            {{ relativeTime(selected.authoredAt) }}
                        </time>
                        <code class="commit-sha" :title="commit" data-testid="commit-sha">{{ shortSha(commit) }}</code>
                        <span v-if="changes?.parent.value" class="commit-parent" data-testid="commit-parent">
                            compared with its parent <code class="commit-sha" :title="changes.parent.value">{{ shortSha(changes.parent.value) }}</code>
                        </span>
                        <a
                            v-if="commitUrl(commit)"
                            class="commit-provider-link"
                            :href="commitUrl(commit)!"
                            target="_blank"
                            rel="noopener noreferrer"
                            data-testid="commit-provider-link"
                        >Open in {{ provider }} ↗</a>
                    </p>
                </div>
            </div>

            <p v-if="commits.loading.value" class="commits-muted" data-testid="commits-loading">Loading the commits…</p>
            <p v-else-if="commits.error.value" class="commits-error" role="alert" data-testid="commits-error">
                {{ commits.error.value }}
                <button type="button" class="commits-link-button" data-testid="commits-retry" @click="commits.load()">Retry</button>
            </p>
            <p v-else-if="commits.liveFailure.value" class="commits-notice" role="status" data-testid="commit-live-failure">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span>{{ listFailureText }} Without the commits ProPR cannot show the changes of a commit.</span>
                <button type="button" class="commits-link-button" :disabled="commits.reading.value" @click="commits.load()">
                    {{ commits.reading.value ? 'Reading the commits…' : 'Read the commits from the provider again' }}
                </button>
            </p>
            <p v-else-if="!selected" class="commits-notice" role="status" data-testid="commit-unknown">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span v-if="commits.truncated.value">
                    {{ shortSha(commit) }} is not among the first {{ commits.limit.value }} commits that ProPR lists for this pull request, so
                    ProPR cannot show its changes. Open the commit in {{ provider }} to see them.
                </span>
                <span v-else>
                    The commits of the pull request do not include {{ shortSha(commit) }}. A force push can remove a commit from a pull
                    request.
                </span>
                <button type="button" class="commits-link-button" @click="emit('select', null)">Show all commits</button>
            </p>
            <RetainedBrowserTab
                v-else-if="changes"
                :retained="changes"
                :client-id="overview.clientId"
                :image-base="imageBase"
                loading-text="Loading the changes of the commit…"
                diff-loading-text="Loading the diff…"
                :missing-file-text="missingFileText"
                :file-link="fileLink"
                :markdown-address="markdownAddress"
                :presence-filter="false"
            >
                <template #notices>
                    <p v-if="changes.revisionChanged.value" class="commits-notice" role="status" data-testid="commit-new-commits">
                        <i class="fi fi-rr-info" aria-hidden="true"></i>
                        <span>The pull request has new commits.</span>
                        <button type="button" class="commits-link-button" :disabled="commits.reading.value" @click="commits.load()">
                            {{ commits.reading.value ? 'Reading the commits…' : 'Read the commits again' }}
                        </button>
                    </p>
                </template>
                <template #empty>The commit changes no files against its parent.</template>
            </RetainedBrowserTab>
        </template>

        <div v-else class="commits-list-pane">
            <p v-if="commits.loading.value" class="commits-muted" data-testid="commits-loading">Loading the commits…</p>
            <p v-else-if="commits.error.value" class="commits-error" role="alert" data-testid="commits-error">
                {{ commits.error.value }}
                <button type="button" class="commits-link-button" data-testid="commits-retry" @click="commits.load()">Retry</button>
            </p>
            <p v-else-if="commits.liveFailure.value" class="commits-notice" role="status" data-testid="commits-live-failure">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span data-testid="commits-live-failure-text">{{ listFailureText }} The data that ProPR retained for this client holds no commits.</span>
                <button
                    type="button"
                    class="commits-link-button"
                    data-testid="commits-retry-live"
                    :disabled="commits.reading.value"
                    @click="commits.load()"
                >{{ commits.reading.value ? 'Reading the commits…' : 'Read the commits from the provider again' }}</button>
            </p>
            <p v-else-if="commits.loaded.value && commits.commits.value.length === 0" class="commits-muted" data-testid="commits-empty">
                The pull request has no commits.
            </p>
            <template v-else-if="commits.loaded.value">
                <p v-if="commits.truncated.value" class="commits-notice" role="status" data-testid="commits-truncated">
                    <i class="fi fi-rr-info" aria-hidden="true"></i>
                    <span>
                        ProPR lists at most {{ commits.limit.value }} commits of a pull request. This pull request has more, so the list
                        ends after the first {{ commits.limit.value }} commits that {{ provider }} returns.
                    </span>
                </p>
                <ol class="commits-list" aria-label="Commits of the pull request" data-testid="commits-list">
                    <li v-for="entry in commits.commits.value" :key="entry.sha" class="commit-row" data-testid="commit-row">
                        <div class="commit-row-line">
                            <button
                                type="button"
                                class="commit-row-subject"
                                data-testid="commit-open"
                                :title="`Show the changes of commit ${shortSha(entry.sha)}`"
                                @click="emit('select', entry.sha)"
                            >{{ subjectOf(entry) }}</button>
                            <span v-if="entry.parents.length > 1" class="commit-merge" data-testid="commit-merge" title="This commit has more than one parent. The diff compares it with its first parent.">
                                Merge commit
                            </span>
                            <code class="commit-sha commit-row-sha" :title="entry.sha" data-testid="commit-row-sha">{{ shortSha(entry.sha) }}</code>
                            <a
                                v-if="commitUrl(entry.sha)"
                                class="commit-provider-link"
                                :href="commitUrl(entry.sha)!"
                                target="_blank"
                                rel="noopener noreferrer"
                                :aria-label="`Open commit ${shortSha(entry.sha)} in ${provider}`"
                                :title="`Open commit ${shortSha(entry.sha)} in ${provider}`"
                                data-testid="commit-row-provider-link"
                            ><v-icon size="x-small" icon="mdi-open-in-new" /></a>
                        </div>
                        <div class="commit-row-meta">
                            <span v-if="entry.authorName" data-testid="commit-row-author">{{ entry.authorName }}</span>
                            <time v-if="entry.authoredAt" :datetime="entry.authoredAt" :title="formatCommentTime(entry.authoredAt)">
                                {{ relativeTime(entry.authoredAt) }}
                            </time>
                        </div>
                        <details v-if="bodyOf(entry)" class="commit-row-message" data-testid="commit-row-message">
                            <summary>Message</summary>
                            <div class="commit-row-body">{{ bodyOf(entry) }}</div>
                            <p v-if="entry.messageTruncated" class="commits-muted commit-row-truncated">
                                {{ provider }} lists the message shortened.
                            </p>
                        </details>
                        <p v-else-if="entry.messageTruncated" class="commits-muted commit-row-truncated">{{ provider }} lists the message shortened.</p>
                    </li>
                </ol>
            </template>
        </div>
    </section>
</template>

<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import { providerCommitUrl, providerFileUrl, providerRawFileUrl, repositoryPathOf } from '@/features/pull-requests/providerFileLink'
import { providerLabel, relativeTime } from '@/features/pull-requests/pullRequestFormat'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import {
    liveFailureText,
    usePullRequestCommitChanges,
    type UsePullRequestCommitChanges,
    type UsePullRequestCommits,
} from '@/features/pull-requests/usePullRequestCommits'
import RetainedBrowserTab from '@/features/reviews/components/RetainedBrowserTab.vue'
import type { BrowserFile } from '@/features/reviews/composables/useRetainedPrData'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import { formatCommentTime } from '@/features/reviews/threadDisplay'
import type { PullRequestViewCommit, PullRequestViewOverview } from '@/services/pullRequestViewService'

const props = withDefaults(defineProps<{
    commits: UsePullRequestCommits
    overview: PullRequestViewOverview
    identity: PullRequestViewIdentity
    /** The full hash of the commit whose changes the tab shows, or null for the list of commits. */
    commit?: string | null
    imageBase?: CommentImageBase | null
}>(), {
    commit: null,
    imageBase: null,
})

const emit = defineEmits<{
    /** Shows the changes of a commit, or the list of commits for null. */
    (event: 'select', commit: string | null): void
}>()

const provider = computed(() => providerLabel(props.overview.identity.provider))
const pullRequest = computed(() => ({ provider: props.overview.identity.provider, number: props.overview.identity.number, webUrl: props.overview.webUrl }))
const listFailureText = computed(() => {
    const reason = liveFailureText(props.commits.liveFailure.value, props.commits.liveFailureMessage.value)
    return `ProPR could not read the commits from the provider.${reason ? ` ${reason}` : ''}`
})

const selected = computed(() => (props.commit ? props.commits.find(props.commit) : null))

function shortSha(sha: string): string {
    return sha.slice(0, 7)
}

function subjectOf(commit: PullRequestViewCommit): string {
    return commit.subject ?? 'No commit message'
}

// The lines after the subject; the list shows them on request, as the provider shows the description of a commit.
function bodyOf(commit: PullRequestViewCommit): string {
    const message = commit.message ?? ''
    const lineBreak = message.indexOf('\n')
    return lineBreak < 0 ? '' : message.slice(lineBreak + 1).trim()
}

function commitUrl(sha: string): string | null {
    return providerCommitUrl(pullRequest.value, sha)
}

// The changes of the selected commit belong to the revision at which ProPR read the commit list, so a new revision reads
// them again, and a diff request that finds new commits reads the commit list again.
const changes = shallowRef<UsePullRequestCommitChanges | null>(null)
watch(
    () => (selected.value ? `${selected.value.sha}|${props.commits.revision.value?.key ?? ''}` : null),
    (key) => {
        const commit = selected.value
        if (!key || !commit) {
            changes.value = null
            return
        }
        const instance = usePullRequestCommitChanges({
            clientId: props.overview.clientId,
            identity: props.identity,
            commit: commit.sha,
            onRevisionChanged: () => void props.commits.load(),
        })
        changes.value = instance
        void instance.load()
    },
    { immediate: true },
)

function missingFileText(path: string): string {
    return `The commit does not change ${path}.`
}

// A deleted file does not exist at the commit, so it has no address there.
function fileLink(file: BrowserFile): string | null {
    if (!props.commit || !file.filePath || file.changeType?.toLowerCase() === 'deleted') return null
    return providerFileUrl(pullRequest.value, props.commit, file.filePath)
}

// A relative link or image in a rendered Markdown file points to a file of the repository at the commit of its side of
// the diff: the new side at the commit, the old side at its first parent.
function markdownAddress(file: BrowserFile, side: 'old' | 'new', address: string, kind: 'link' | 'image'): string | null {
    const at = side === 'new' ? props.commit : changes.value?.parent.value ?? null
    const path = side === 'old' ? file.originalPath ?? file.filePath : file.filePath
    const target = at && path ? repositoryPathOf(path, address) : null
    if (!at || !target) return null
    const url = kind === 'image' ? providerRawFileUrl(pullRequest.value, at, target.path) : providerFileUrl(pullRequest.value, at, target.path)
    return url && target.fragment ? `${url}${target.fragment}` : url
}
</script>

<style scoped>
.commits-tab {
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
    min-height: 0;
}
/* The diff of a commit fills the panel as the Changes tab does, so the file tree and the diff scroll on their own. */
.commits-tab-commit {
    height: 100%;
    overflow: hidden;
}
.commits-list-pane {
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
    max-width: 72rem;
}

.commit-header {
    display: flex;
    flex: 0 0 auto;
    flex-wrap: wrap;
    align-items: flex-start;
    gap: 0.4rem 0.9rem;
    padding: 0.6rem 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}
.commits-back {
    display: inline-flex;
    flex: 0 0 auto;
    align-items: center;
    gap: 0.35rem;
    padding: 0.2rem 0.55rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.8rem;
    cursor: pointer;
}
.commits-back:hover {
    background: var(--color-accent-soft);
}
.commit-header-main {
    flex: 1 1 20rem;
    min-width: 0;
}
.commit-header-subject {
    margin: 0;
    font-size: 0.95rem;
    overflow-wrap: anywhere;
}
.commit-meta {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 0.25rem 0.75rem;
    margin: 0.3rem 0 0;
    color: var(--color-text-muted);
    font-size: 0.8rem;
}

.commits-list {
    display: flex;
    flex-direction: column;
    margin: 0;
    padding: 0;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    list-style: none;
}
.commit-row {
    display: flex;
    flex-direction: column;
    gap: 0.2rem;
    padding: 0.55rem 0.75rem;
}
.commit-row + .commit-row {
    border-top: 1px solid var(--color-border);
}
.commit-row-line {
    display: flex;
    align-items: baseline;
    gap: 0.6rem;
    min-width: 0;
}
.commit-row-subject {
    flex: 1 1 auto;
    min-width: 0;
    padding: 0;
    border: 0;
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.88rem;
    font-weight: 600;
    text-align: left;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    cursor: pointer;
}
.commit-row-subject:hover,
.commit-row-subject:focus-visible {
    color: var(--color-accent);
    text-decoration: underline;
}
.commit-merge {
    flex: 0 0 auto;
    padding: 0 0.45rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    color: var(--color-text-muted);
    font-size: 0.7rem;
    white-space: nowrap;
}
.commit-sha {
    font-family: monospace;
    font-size: 0.75rem;
}
.commit-row-sha {
    flex: 0 0 auto;
    color: var(--color-text-muted);
}
.commit-provider-link {
    flex: 0 0 auto;
    color: var(--color-accent);
    font-size: 0.8rem;
    text-decoration: none;
    white-space: nowrap;
}
.commit-provider-link:hover {
    text-decoration: underline;
}
.commit-row-meta {
    display: flex;
    flex-wrap: wrap;
    gap: 0.2rem 0.75rem;
    color: var(--color-text-muted);
    font-size: 0.78rem;
}
.commit-row-message summary {
    color: var(--color-text-muted);
    font-size: 0.78rem;
    cursor: pointer;
}
.commit-row-body {
    margin: 0.35rem 0 0;
    padding: 0.5rem 0.65rem;
    border-radius: var(--radius-xs);
    background: var(--color-accent-soft);
    font-size: 0.8rem;
    line-height: 1.45;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
}
.commit-row-truncated {
    margin: 0.2rem 0 0;
    font-size: 0.75rem;
}

.commits-muted {
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.85rem;
}
.commits-error {
    margin: 0;
    color: var(--color-danger);
    font-size: 0.85rem;
}
.commits-notice {
    display: flex;
    flex: 0 0 auto;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 0.5rem;
    margin: 0;
    padding: 0.5rem 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-accent-soft);
    font-size: 0.8rem;
}
.commits-notice i {
    color: var(--color-accent);
}
.commits-link-button {
    padding: 0;
    border: 0;
    background: transparent;
    color: var(--color-accent);
    font: inherit;
    font-weight: 600;
    cursor: pointer;
    white-space: nowrap;
}
.commits-link-button:hover:not(:disabled) {
    text-decoration: underline;
}
.commits-link-button:disabled {
    color: var(--color-text-muted);
    cursor: default;
}
</style>
