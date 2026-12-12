<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <RetainedBrowserTab
        :retained="changes"
        :client-id="overview.clientId"
        :findings="findings"
        :show-finding-filters="showFindingFilters"
        :metadata-loading="metadataLoading"
        :metadata-error="metadataError"
        :on-retry-metadata="onRetryMetadata"
        :focus="focus"
        :image-base="imageBase"
        loading-text="Loading the changes…"
        :diff-loading-text="changes.source.value === 'retained' ? 'Loading reviewed diff…' : 'Loading the diff…'"
        :missing-file-text="missingFileText"
        :file-link="fileLink"
        :marks="liveMarks"
        :line-comments="lineComments"
        :own-login="threadsWritable && comments ? comments.ownLogin.value : null"
        :editing-comment="comments && liveConversation ? comments.editingComment.value : null"
        :markdown-address="markdownAddress"
        @show-file="emit('show-file', $event)"
    >
        <template #notices>
            <p v-if="sourceNotice" class="changes-notice" data-testid="changes-source-notice" role="status">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span data-testid="changes-source-text">{{ sourceNotice }}</span>
                <button
                    type="button"
                    class="changes-link-button"
                    data-testid="changes-retry-live"
                    :disabled="changes.reading.value"
                    @click="changes.load()"
                >{{ changes.reading.value ? 'Reading the changes…' : 'Read the changes from the provider again' }}</button>
                <span v-if="changes.readError.value" class="changes-error" data-testid="changes-retry-live-error" role="alert">{{ changes.readError.value }}</span>
            </p>
            <p v-if="commentsError" class="changes-notice" data-testid="changes-comments-error" role="status">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span>{{ commentsNotice }} {{ commentsError }}</span>
                <button type="button" class="changes-link-button" data-testid="changes-comments-retry" @click="emit('retry-comments')">Retry</button>
            </p>
            <p v-if="changes.newCommits.value" class="changes-notice" data-testid="changes-new-commits" role="status">
                <i class="fi fi-rr-info" aria-hidden="true"></i>
                <span>The pull request has new commits.</span>
                <button
                    type="button"
                    class="changes-link-button"
                    data-testid="changes-load-new-commits"
                    :disabled="changes.reading.value"
                    @click="changes.loadNewCommits()"
                >{{ changes.reading.value ? 'Loading the new commits…' : 'Load the new commits' }}</button>
            </p>
            <template v-if="liveMarks">
                <p v-if="liveMarks.error.value" class="changes-notice" data-testid="changes-marks-error" role="status">
                    <i class="fi fi-rr-info" aria-hidden="true"></i>
                    <span>{{ liveMarks.error.value }} You can mark files as reviewed once ProPR has loaded your marks.</span>
                    <button
                        type="button"
                        class="changes-link-button"
                        data-testid="changes-marks-retry"
                        :disabled="liveMarks.loading.value"
                        @click="liveMarks.load()"
                    >Retry</button>
                </p>
                <p v-if="liveMarks.saveError.value" class="changes-notice" data-testid="changes-marks-save-error" role="alert">
                    <i class="fi fi-rr-info" aria-hidden="true"></i>
                    <span>{{ liveMarks.saveError.value }} The files of the failed change show their stored marks again.</span>
                    <button type="button" class="changes-link-button" data-testid="changes-marks-save-retry" @click="liveMarks.retrySave()">Retry</button>
                </p>
                <p v-if="liveMarks.compareError.value && outdatedCount > 0" class="changes-notice" data-testid="changes-marks-compare-error" role="status">
                    <i class="fi fi-rr-info" aria-hidden="true"></i>
                    <span>
                        ProPR could not compare some of your reviewed marks with the current changes, so their files show as changed
                        since your review. {{ liveMarks.compareError.value }}
                    </span>
                </p>
            </template>
        </template>

        <template #toolbar>
            <select
                v-if="changes.source.value !== 'retained'"
                class="changes-comparison"
                data-testid="changes-comparison"
                aria-label="Changes to show"
                :value="selectedOption?.key"
                :disabled="changes.reading.value"
                :title="selectTitle"
                @change="onComparisonChange"
            >
                <option v-for="option in fixedOptions" :key="option.key" :value="option.key" :disabled="option.disabled" :title="option.title">
                    {{ option.label }}
                </option>
                <optgroup v-if="revisionOptions.length > 0" label="Since a revision" data-testid="changes-revisions">
                    <option v-for="option in revisionOptions" :key="option.key" :value="option.key" :title="option.title">{{ option.label }}</option>
                </optgroup>
            </select>
            <span
                v-if="liveMarks?.loaded.value"
                class="changes-review-count"
                data-testid="changes-review-count"
                title="Files among the shown changes that you marked as reviewed"
            >{{ reviewedCount }} / {{ changes.files.value.length }} reviewed</span>
            <span v-if="changes.readError.value && changes.source.value !== 'retained'" class="changes-error" data-testid="changes-read-error" role="alert">{{ changes.readError.value }}</span>
            <span v-if="comparisonHint" class="changes-line-hint" data-testid="changes-line-comments-hint">
                Switch to
                <button
                    type="button"
                    class="changes-link-button"
                    data-testid="changes-line-comments-all"
                    :disabled="changes.reading.value"
                    @click="changes.setComparison(ALL_CHANGES)"
                >All changes</button>
                to comment on lines.
            </span>
        </template>
        <template v-if="threadsWritable" #thread-status="{ thread }">
            <PullRequestThreadStatusMenu
                v-if="statusMenuOf(thread)"
                :status="thread.status!"
                :choices="statusMenuOf(thread)!"
                :disabled="!!comments!.writing.value || comments!.throttled.value"
                :busy="comments!.writing.value?.action === 'status' && comments!.writing.value.threadId === thread.threadId"
                @select="comments!.setStatus(thread.threadId!, $event)"
            />
            <ThreadStatusChip v-else-if="thread.status" :status="thread.status" />
        </template>
        <template v-if="comments && liveConversation" #thread-actions="{ thread }">
            <PullRequestThreadActions :thread="thread" :comments="comments" :review="review" :image-base="imageBase" />
        </template>
        <template v-if="comments && liveConversation" #comment-actions="{ thread, comment }">
            <PullRequestOwnCommentActions :thread="thread" :comment="comment" :comments="comments" />
        </template>
        <template v-if="comments && liveConversation" #comment-editor>
            <PullRequestOwnCommentEditor :comments="comments" :image-base="imageBase" />
        </template>
        <template v-if="comments" #line-composer="{ reloadDiff }">
            <PullRequestLineComposer :comments="comments" :changes="changes" :image-base="imageBase" :reload-diff="reloadDiff" />
        </template>
        <template v-if="comments" #pending-line-comment="{ id }">
            <div v-if="review && lineDraft(id)" class="changes-line-draft">
                <PullRequestReviewDraftCard :draft="lineDraft(id)!" :review="review" :comments="comments" :image-base="imageBase" />
            </div>
            <PullRequestPendingLineComment v-else :entry="comments.pending.value.find(entry => entry.id === id) ?? null" :image-base="imageBase" />
        </template>

        <template v-if="changes.source.value !== 'retained'" #empty>
            <template v-if="changes.shownComparison.value.kind !== 'all'">
                No file changed {{ SINCE[changes.shownComparison.value.kind] }}.
                <button type="button" class="changes-link-button" data-testid="changes-show-all" :disabled="changes.reading.value" @click="changes.setComparison(ALL_CHANGES)">Show all changes</button>
            </template>
            <template v-else>The pull request changes no files.</template>
            <span v-if="changes.readError.value" class="changes-error" role="alert">{{ changes.readError.value }}</span>
        </template>
    </RetainedBrowserTab>
    <ConfirmDialog
        v-if="comments"
        :open="comments.discardQuestion.value"
        message="Discard the draft?"
        confirm-label="Discard"
        cancel-label="Keep editing"
        @confirm="comments.confirmDiscard()"
        @cancel="comments.keepDraft()"
    />
    <ConfirmDialog
        v-if="comments"
        :open="!!comments.deleteQuestion.value"
        :message="deleteQuestion(comments.provider.value)"
        confirm-label="Delete"
        cancel-label="Cancel"
        @confirm="comments.confirmDelete()"
        @cancel="comments.keepComment()"
    />
</template>

<script setup lang="ts">
import { computed, watch } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import PullRequestLineComposer from '@/features/pull-requests/components/PullRequestLineComposer.vue'
import PullRequestOwnCommentActions from '@/features/pull-requests/components/PullRequestOwnCommentActions.vue'
import PullRequestOwnCommentEditor from '@/features/pull-requests/components/PullRequestOwnCommentEditor.vue'
import PullRequestPendingLineComment from '@/features/pull-requests/components/PullRequestPendingLineComment.vue'
import PullRequestReviewDraftCard from '@/features/pull-requests/components/PullRequestReviewDraftCard.vue'
import PullRequestThreadActions from '@/features/pull-requests/components/PullRequestThreadActions.vue'
import PullRequestThreadStatusMenu from '@/features/pull-requests/components/PullRequestThreadStatusMenu.vue'
import { deleteQuestion, statusControl, type StatusChoice } from '@/features/pull-requests/pullRequestCommentRules'
import { LIVE_FAILURE_REASONS } from '@/features/pull-requests/pullRequestLiveFailures'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import ThreadStatusChip from '@/features/reviews/components/ThreadStatusChip.vue'
import { normalizeFilePath } from '@/features/reviews/components/reviewBrowserFindings'
import type { BrowserLineComments } from '@/features/reviews/browserLineComments'
import type { DisplayThread } from '@/features/reviews/threadDisplay'
import { providerFileUrl, providerRawFileUrl, repositoryPathOf } from '@/features/pull-requests/providerFileLink'
import { ALL_CHANGES, sameComparison, type ChangesComparison, type UsePullRequestChanges } from '@/features/pull-requests/usePullRequestChanges'
import type { UsePullRequestReviewMarks } from '@/features/pull-requests/usePullRequestReviewMarks'
import { formatDate } from '@/features/job-protocol/utils/formatters'
import RetainedBrowserTab, { type BrowserFocus } from '@/features/reviews/components/RetainedBrowserTab.vue'
import type { BrowserFile } from '@/features/reviews/composables/useRetainedPrData'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import type { PullRequestViewOverview, PullRequestViewRevisionEntry, PullRequestViewThread } from '@/services/pullRequestViewService'

const props = withDefaults(defineProps<{
    changes: UsePullRequestChanges
    overview: PullRequestViewOverview
    findings?: CodeInsightFinding[]
    showFindingFilters?: boolean
    metadataLoading?: boolean
    metadataError?: string | null
    onRetryMetadata?: () => void
    /** The file, and the line in it, that the tab shows on request, for example from the location of a thread. */
    focus?: BrowserFocus | null
    imageBase?: CommentImageBase | null
    /** The message of a failed read of the conversation, whose file threads the diffs show, or an empty string. */
    commentsError?: string
    /** True when the diffs show the comments of an earlier read of the conversation. */
    commentsShown?: boolean
    /** The reviewed marks of the user, which the tab shows for live files. */
    marks?: UsePullRequestReviewMarks | null
    /** The comments of the user; without them the tab offers no comments, replies or statuses. */
    comments?: UsePullRequestComments | null
    /** The review of the user, whose drafts the tab shows at their place. */
    review?: UsePullRequestReviewDrafts | null
    /** True while the threads come from the provider, so they take replies and statuses. */
    liveConversation?: boolean
}>(), {
    findings: () => [],
    showFindingFilters: false,
    metadataLoading: false,
    metadataError: null,
    focus: null,
    imageBase: null,
    commentsError: '',
    commentsShown: false,
    marks: null,
    comments: null,
    review: null,
    liveConversation: false,
})

const emit = defineEmits<{
    /** Reads the conversation again after a failed read. */
    (event: 'retry-comments'): void
    /** The path of the file whose diff alone the tab shows, or null while it shows several files. */
    (event: 'show-file', path: string | null): void
}>()

const NO_REVIEW = 'No ProPR review of this pull request has completed in this client.'
const NO_MARK = 'You have not marked a file as reviewed at an earlier commit of this pull request.'

/** The end of the sentences about the changes since a comparison. */
const SINCE: Record<Exclude<ChangesComparison['kind'], 'all'>, string> = {
    lastReview: 'since the last ProPR review',
    myReview: 'since your last review',
    revision: 'since this revision',
}

/** An entry of the comparison selector. The select element holds the key, and the entry holds the comparison. */
interface ComparisonOption {
    key: string
    label: string
    comparison: ChangesComparison
    disabled?: boolean
    title?: string
}

// The retained data has no head commit, so the user cannot mark its files.
const liveMarks = computed(() => (props.changes.source.value === 'retained' ? null : props.marks))

const fixedOptions = computed<ComparisonOption[]>(() => [
    { key: 'all', label: 'All changes', comparison: ALL_CHANGES },
    {
        key: 'lastReview',
        label: 'Since the last ProPR review',
        comparison: { kind: 'lastReview' },
        disabled: !props.changes.lastReviewedHeadSha.value,
        title: props.changes.lastReviewedHeadSha.value ? undefined : NO_REVIEW,
    },
    ...(props.marks
        ? [{
            key: 'myReview',
            label: 'Since my last review',
            comparison: { kind: 'myReview' } as ChangesComparison,
            disabled: !props.marks.lastMarkedHeadSha.value,
            title: props.marks.lastMarkedHeadSha.value ? undefined : NO_MARK,
        }]
        : []),
])

function revisionLabel(revision: PullRequestViewRevisionEntry): string {
    const name = revision.iteration != null ? `Iteration ${revision.iteration}` : revision.headSha.slice(0, 7)
    return revision.title ? `${name} · ${revision.title}` : name
}

function revisionTitle(revision: PullRequestViewRevisionEntry): string | undefined {
    const parts = [revision.author, revision.createdAt ? formatDate(revision.createdAt) : null].filter(Boolean)
    return parts.length > 0 ? parts.join(', ') : undefined
}

// The current head commit is left out, because the pull request changes nothing since it. A selected revision that the
// list no longer holds stays selectable, so the select shows the shown comparison.
const revisionOptions = computed<ComparisonOption[]>(() => {
    const head = props.changes.revision.value?.headSha?.toLowerCase()
    const options: ComparisonOption[] = props.changes.revisions.value
        .filter(revision => revision.headSha.toLowerCase() !== head)
        .map(revision => ({
            key: `revision:${revision.headSha}`,
            label: revisionLabel(revision),
            comparison: { kind: 'revision', headSha: revision.headSha },
            title: revisionTitle(revision),
        }))
    const selected = props.changes.comparison.value
    if (selected.kind === 'revision' && !options.some(option => sameComparison(option.comparison, selected))) {
        options.unshift({ key: `revision:${selected.headSha}`, label: selected.headSha.slice(0, 7), comparison: selected })
    }
    return options
})

const selectedOption = computed(() => [...fixedOptions.value, ...revisionOptions.value]
    .find(option => sameComparison(option.comparison, props.changes.comparison.value)))

// A disabled option shows no title in every browser, so the select gives the reasons of its disabled options.
const selectTitle = computed(() => {
    const error = props.changes.revisionsError.value
    const reasons = [
        props.changes.lastReviewedHeadSha.value ? null : NO_REVIEW,
        props.marks && !props.marks.lastMarkedHeadSha.value ? NO_MARK : null,
        error ? `The revisions of the pull request could not be loaded. ${error}` : null,
    ].filter(Boolean)
    return reasons.length > 0 ? reasons.join('\n') : undefined
})

const reviewedCount = computed(() => {
    const marks = liveMarks.value
    return marks ? props.changes.files.value.filter(file => !!file.filePath && marks.isReviewed(file.filePath)).length : 0
})

const outdatedCount = computed(() => {
    const marks = liveMarks.value
    return marks ? props.changes.files.value.filter(file => !!file.filePath && marks.isOutdated(file.filePath)).length : 0
})

// Without the conversation the diffs show no comments, which a reader could take for a pull request without comments.
const commentsNotice = computed(() => props.commentsShown
    ? 'Reading the comments again failed. The diffs show the comments of the last successful read.'
    : 'The comments of the pull request could not be loaded, so the diffs show no comments.')

const sourceNotice = computed(() => {
    const changes = props.changes
    if (changes.source.value !== 'retained') return ''
    const failure = changes.liveFailure.value
    const reason = [failure ? LIVE_FAILURE_REASONS[failure] : null, changes.liveFailureMessage.value].filter(Boolean).join(' ')
    const prefix = `ProPR could not read the changes from the provider.${reason ? ` ${reason}` : ''}`
    return changes.files.value.length > 0 ? `${prefix} The files and diffs below come from the data that ProPR retained for this client.` : prefix
})

// Comments on lines need the diff of all changes, because the provider anchors a comment on the diff between the base
// and the head. A comparison with an earlier commit shows the hint to switch to all changes.
const liveFiles = computed(() => props.changes.source.value === 'live' || props.changes.source.value === 'copy')
const linesWritable = computed(() => !!props.comments?.canComment.value && liveFiles.value && props.changes.shownComparison.value.kind === 'all')
const comparisonHint = computed(() => !!props.comments?.canComment.value && liveFiles.value && props.changes.shownComparison.value.kind !== 'all')
const threadsWritable = computed(() => props.liveConversation && !!props.comments?.canComment.value)
// The diff shows the drafts of the shown revision at their lines. After new commits, the lines of an earlier draft can hold
// other code, so only the dialog of the review shows such a draft.
const lineDrafts = computed(() => {
    const key = props.changes.revision.value?.key
    if (!key || props.changes.shownComparison.value.kind !== 'all') return []
    return (props.review?.drafts.value ?? []).filter(({ kind, anchor }) => kind === 'line' && anchor?.revisionKey === key && !!anchor.path && !!anchor.line)
})
function lineDraft(id: number | string) {
    return typeof id === 'string' ? lineDrafts.value.find(draft => draft.id === id) ?? null : null
}
const lineComments = computed<BrowserLineComments | null>(() => {
    const comments = props.comments
    if (!comments) return null
    return {
        enabled: (file) => linesWritable.value && !!file.filePath && !!file.revisionKey,
        composer: () => {
            const line = comments.composer.value?.line
            return line
                ? { path: line.path, side: line.side, line: line.line, text: line.text, rangeTexts: line.rangeTexts ?? null, revisionKey: line.revisionKey, placed: line.placed }
                : null
        },
        holdsDraft: (path) => {
            const line = comments.composer.value?.line
            return !!line && normalizeFilePath(line.path) === normalizeFilePath(path) && comments.draft.value.trim().length > 0
        },
        open: (file, target) => {
            if (!file.filePath || !file.revisionKey) return
            comments.open({ threadId: null, line: { ...target, path: file.filePath, revisionKey: file.revisionKey, placed: true } })
        },
        place: (revisionKey, found) => comments.placeLine(revisionKey, found),
        outside: (outside) => comments.setOutsideLine(outside),
        pending: (path) => [
            ...comments.pending.value.flatMap(entry =>
                entry.anchor && normalizeFilePath(entry.anchor.path) === normalizeFilePath(path) ? [{ id: entry.id, side: entry.anchor.side, line: entry.anchor.line }] : []),
            ...lineDrafts.value.flatMap(({ id, anchor }) =>
                normalizeFilePath(anchor!.path!) === normalizeFilePath(path)
                    ? [{ id, side: anchor!.side === 'old' ? 'old' as const : 'new' as const, line: anchor!.line! }]
                    : []),
        ],
    }
})
// New commits that remove the file of the line composer leave no diff in which the composer could check its line, so the
// composer waits above the file list until the user chooses a line. Only the list of all changes shows that the pull
// request no longer changes the file; a comparison leaves out every file that did not change since its commit.
watch(() => [props.changes.revision.value?.key ?? null, props.changes.files.value] as const, ([key, files]) => {
    const comments = props.comments
    const line = comments?.composer.value?.line
    if (!comments || !key || !line || line.revisionKey === key || props.changes.shownComparison.value.kind !== 'all') return
    const path = normalizeFilePath(line.path)
    if (!files.some(file => normalizeFilePath(file.filePath) === path)) comments.placeLine(key, false)
})
function statusMenuOf(thread: DisplayThread): StatusChoice[] | null {
    const comments = props.comments
    if (!comments || !thread.threadId || !thread.status) return null
    const control = statusControl(
        comments.provider.value,
        { threadId: thread.threadId, kind: (thread.kind ?? 'general') as PullRequestViewThread['kind'], status: thread.status },
        comments.access.value?.statuses ?? [],
    )
    return control?.kind === 'menu' ? control.choices : null
}
function onComparisonChange(event: Event): void {
    const key = (event.target as HTMLSelectElement).value
    const option = [...fixedOptions.value, ...revisionOptions.value].find(candidate => candidate.key === key)
    if (option) void props.changes.setComparison(option.comparison)
}

function missingFileText(path: string): string {
    if (props.changes.source.value === 'retained') return `ProPR retained no diff of ${path} for this pull request.`
    const shown = props.changes.shownComparison.value
    return shown.kind === 'all' ? `The pull request does not change ${path}.` : `${path} did not change ${SINCE[shown.kind]}.`
}

// A deleted file does not exist at the head commit, so it has no address there.
function fileLink(file: BrowserFile): string | null {
    const head = props.changes.revision.value?.headSha
    if (!head || !file.filePath || file.changeType?.toLowerCase() === 'deleted') return null
    const { provider, number } = props.overview.identity
    return providerFileUrl({ provider, number, webUrl: props.overview.webUrl }, head, file.filePath)
}

// A relative link or image in a rendered Markdown file points to a file of the repository at the commit of its side of
// the diff: the new side at the head commit, the old side at the commit that the diff is compared with. A link opens
// the file on the provider, and an image loads its content from the provider with the access of the user.
function markdownAddress(file: BrowserFile, side: 'old' | 'new', address: string, kind: 'link' | 'image'): string | null {
    const revision = props.changes.revision.value
    const commit = side === 'new' ? revision?.headSha : file.compareTo ?? revision?.baseSha
    const path = side === 'old' ? file.originalPath ?? file.filePath : file.filePath
    const target = commit && path ? repositoryPathOf(path, address) : null
    if (!commit || !target) return null
    const { provider, number } = props.overview.identity
    const pullRequest = { provider, number, webUrl: props.overview.webUrl }
    // The fragment stays on an image as well, where it can select a view of an SVG image.
    const url = kind === 'image' ? providerRawFileUrl(pullRequest, commit, target.path) : providerFileUrl(pullRequest, commit, target.path)
    return url && target.fragment ? `${url}${target.fragment}` : url
}
</script>

<style scoped>
.changes-line-hint {
    display: inline-flex;
    align-items: baseline;
    gap: 0.3rem;
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.changes-line-draft {
    margin: 0.35rem 0.75rem 0.55rem;
}
.changes-notice {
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
.changes-notice i {
    color: var(--color-accent);
}
.changes-link-button {
    padding: 0;
    border: 0;
    background: transparent;
    color: var(--color-accent);
    font: inherit;
    font-weight: 600;
    cursor: pointer;
    white-space: nowrap;
}
.changes-link-button:hover:not(:disabled) {
    text-decoration: underline;
}
.changes-link-button:disabled {
    color: var(--color-text-muted);
    cursor: default;
}
/* A long title of a revision would widen the select to its length. */
.changes-comparison {
    width: auto;
    max-width: 16rem;
    min-height: 1.75rem;
    margin: 0;
    padding: 0.15rem 1.5rem 0.15rem 0.5rem;
    border-radius: var(--radius-xs);
    background-position: right 0.4rem center;
    font-size: 0.75rem;
}
.changes-review-count {
    flex: 0 0 auto;
    color: var(--color-text-muted);
    font-size: 0.75rem;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
}
.changes-error {
    flex: 1 1 100%;
    color: var(--color-danger);
    font-size: 0.75rem;
    overflow-wrap: anywhere;
}
</style>
