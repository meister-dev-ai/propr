<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <section class="pr-conversation" data-testid="pr-conversation" aria-label="Conversation">
        <div class="conversation-filter-row" data-testid="conversation-filter-row">
            <label class="conversation-filter">Show
                <select v-model="filters.selection" aria-label="Conversation filter" data-testid="conversation-selection">
                    <option value="all">All conversation</option>
                    <option value="open">Open threads</option>
                    <option value="resolved">Resolved threads</option>
                    <option v-if="activity.length > 0 || filters.selection === 'activity'" value="activity">Activity</option>
                </select>
            </label>
            <input
                v-model="filters.query"
                class="conversation-search"
                type="search"
                placeholder="Search conversation…"
                aria-label="Search conversation"
                data-testid="conversation-search"
            />
            <!-- The author and the finding metadata filter the conversation less often, so they stand in the filter panel. -->
            <FilterPanelMenu :chips="panelChips" test-id="conversation-more-filters" @remove="removePanelFilter">
                <label class="conversation-filter">Author
                    <select v-model="filters.author" aria-label="Filter the conversation by author" data-testid="conversation-author">
                        <option v-for="option in authors" :key="option.value" :value="option.value">{{ option.label }}</option>
                    </select>
                </label>
                <FindingFilterFields
                    v-if="showFindingFilters"
                    :model-value="filters"
                    :kinds="kinds"
                    :disabled="metadataLoading || !!metadataError"
                    @update:model-value="Object.assign(filters, $event)"
                />
            </FilterPanelMenu>
            <button v-if="hasFilters" type="button" class="conversation-link-button" data-testid="conversation-clear-filters" @click="clearFilters">Clear filters</button>
            <button
                v-if="comments && writable"
                type="button"
                class="btn-primary conversation-add-comment"
                :disabled="!!comments.writing.value || comments.generalComposerOpen.value"
                data-testid="conversation-add-comment"
                @click="comments.open({ threadId: null })"
            >
                <i class="fi fi-rr-comment-alt-edit" aria-hidden="true"></i>
                Add comment
            </button>
            <p v-if="showFindingFilters && metadataLoading" class="conversation-metadata-notice" role="status">
                {{ findings.length ? 'Refreshing finding details…' : 'Loading finding details…' }}
            </p>
            <p v-if="showFindingFilters && metadataError" class="conversation-metadata-notice" role="status">
                {{ findings.length ? 'Finding details refresh failed. Showing the last loaded details.' : 'Finding details unavailable.' }} {{ metadataError }}
                <button v-if="onRetryMetadata" type="button" class="conversation-link-button" @click="onRetryMetadata">Retry</button>
            </p>
        </div>

        <p v-if="sourceNotice" class="conversation-notice" data-testid="conversation-source-notice" role="status">
            <i class="fi fi-rr-info" aria-hidden="true"></i>
            <span>{{ sourceNotice }}</span>
        </p>

        <div class="conversation-grid">
            <aside class="conversation-side" aria-label="Places of the conversation" data-testid="conversation-side">
                <input
                    v-model="pathQuery"
                    class="conversation-path-search"
                    type="search"
                    placeholder="Filter paths…"
                    aria-label="Filter the paths of the file tree"
                    data-testid="conversation-path-search"
                />
                <button
                    type="button"
                    class="conversation-place"
                    :aria-pressed="place.kind === 'all'"
                    data-testid="conversation-place-all"
                    @click="place = { kind: 'all' }"
                >
                    <v-icon size="small" icon="mdi-forum-outline" />
                    <span class="conversation-place-name">All threads</span>
                    <span class="conversation-count">{{ placeCandidates.length }}</span>
                </button>
                <button
                    type="button"
                    class="conversation-place"
                    :aria-pressed="place.kind === 'general'"
                    data-testid="conversation-place-general"
                    @click="place = { kind: 'general' }"
                >
                    <v-icon size="small" icon="mdi-message-text-outline" />
                    <span class="conversation-place-name">General discussion</span>
                    <span class="conversation-count">{{ generalCount }}</span>
                </button>
                <RetainedFileList
                    v-if="treeFiles.length > 0"
                    :files="treeFiles"
                    :selected-file-path="place.kind === 'file' ? place.path : null"
                    :selected-folder-path="place.kind === 'folder' ? place.path : null"
                    :comment-count="commentCountForFile"
                    :thread-count="threadCountForFile"
                    :finding-count="showFindingFilters ? findingCountForFile : undefined"
                    :expand-all="!!pathQuery.trim()"
                    @select="place = { kind: 'file', path: $event.filePath ?? '' }"
                    @select-folder="place = { kind: 'folder', path: $event }"
                />
                <p v-else class="conversation-side-empty" data-testid="conversation-no-files">
                    {{ pathQuery.trim() ? 'No file thread matches this path.' : 'No file has a thread that matches the filters.' }}
                </p>
            </aside>

            <div ref="streamRef" class="conversation-stream" data-testid="conversation-stream" tabindex="0" role="region" aria-label="Threads of the conversation">
                <p v-if="loading && !conversation" class="conversation-muted" data-testid="conversation-loading">Loading the conversation…</p>
                <p v-else-if="error && !conversation" class="conversation-error" data-testid="conversation-error">
                    {{ error }}
                    <button type="button" class="conversation-link-button" data-testid="conversation-retry" @click="emit('retry')">Retry</button>
                </p>
                <template v-else-if="conversation">
                    <p v-if="error" class="conversation-error" role="status" data-testid="conversation-reload-error">
                        Reading the conversation again failed. Showing the last loaded conversation. {{ error }}
                        <button type="button" class="conversation-link-button" data-testid="conversation-retry" @click="emit('retry')">Retry</button>
                    </p>
                    <!-- An open composer stays when the user loses the right to comment, so the draft can be copied. -->
                    <PullRequestCommentComposer
                        v-if="comments && liveConversation && comments.generalComposerOpen.value"
                        :model-value="comments.draft.value"
                        label="New comment"
                        submit-label="Post comment"
                        :busy="comments.writing.value?.action === 'post'"
                        :blocked="!!comments.writing.value || comments.throttled.value || !comments.canComment.value"
                        :notice="comments.composerNotice.value"
                        :image-base="imageBase"
                        :review="comments.review.value"
                        @update:model-value="comments.setDraft"
                        @submit="comments.submit()"
                        @review="comments.addToReview()"
                        @cancel="comments.cancel()"
                    />
                    <article v-if="showDescription" class="conversation-description" data-testid="conversation-description">
                        <h3 class="conversation-card-title">Description</h3>
                        <div
                            v-if="overview.description"
                            class="markdown-content posted-comment-content conversation-description-body"
                            data-testid="conversation-description-body"
                            v-html="descriptionHtml"
                        ></div>
                        <p v-else class="conversation-muted">The pull request has no description.</p>
                        <div v-if="overview.linkedItems.length > 0" class="conversation-linked" data-testid="conversation-linked-items">
                            <h4 class="conversation-card-subtitle">Linked items</h4>
                            <ul class="conversation-linked-list">
                                <li v-for="item in overview.linkedItems" :key="item.type + item.key" class="conversation-linked-item" data-testid="conversation-linked-item">
                                    <span class="conversation-linked-type">{{ item.type }}</span>
                                    <a v-if="item.url" :href="item.url" target="_blank" rel="noopener noreferrer" class="conversation-linked-key">#{{ item.key }}</a>
                                    <span v-else class="conversation-linked-key">#{{ item.key }}</span>
                                    <span class="conversation-linked-title">{{ item.title }}</span>
                                    <span v-if="item.state" class="conversation-linked-state">{{ item.state }}</span>
                                </li>
                            </ul>
                        </div>
                    </article>

                    <div
                        v-if="showFindingFilters && shownClassifications.length > 0"
                        class="conversation-classifications"
                        role="group"
                        aria-label="Classification counts"
                        data-testid="conversation-classification-counts"
                    >
                        <span
                            v-for="classification in shownClassifications"
                            :key="classification"
                            class="conversation-classification"
                            :class="'conversation-classification--' + classification"
                        >
                            <strong>{{ classifications[classification] }}</strong> {{ classification }}
                        </span>
                    </div>

                    <RetainedThreadPanel
                        v-if="visibleThreads.length > 0 || (!activityShown && !draftsShown)"
                        :threads="visibleThreads"
                        :client-id="clientId"
                        :findings="findings"
                        :image-base="imageBase"
                        :empty-message="emptyMessage"
                        :own-login="comments && liveConversation ? comments.ownLogin.value : null"
                        :highlighted-thread-id="highlightedThreadId"
                        :editing-comment="comments && liveConversation ? comments.editingComment.value : null"
                        locatable
                        @locate="emit('locate', $event)"
                    >
                        <template v-if="comments && writable" #status="{ thread }">
                            <PullRequestThreadStatusMenu
                                v-if="statusMenuOf(thread)"
                                :status="thread.status!"
                                :choices="statusMenuOf(thread)!"
                                :disabled="!!comments.writing.value || comments.throttled.value"
                                :busy="comments.writing.value?.action === 'status' && comments.writing.value.threadId === thread.threadId"
                                @select="comments.setStatus(thread.threadId!, $event)"
                            />
                            <ThreadStatusChip v-else-if="thread.status" :status="thread.status" />
                        </template>
                        <template v-if="comments && liveConversation" #actions="{ thread }">
                            <PullRequestThreadActions :thread="thread" :comments="comments" :review="review" :image-base="imageBase" />
                        </template>
                        <template v-if="comments && liveConversation" #comment-actions="{ thread, comment }">
                            <PullRequestOwnCommentActions :thread="thread" :comment="comment" :comments="comments" />
                        </template>
                        <template v-if="comments && liveConversation" #comment-editor>
                            <PullRequestOwnCommentEditor :comments="comments" :image-base="imageBase" />
                        </template>
                    </RetainedThreadPanel>

                    <section v-if="comments && review && draftsShown" class="conversation-drafts" aria-label="General comments of your review" data-testid="conversation-drafts">
                        <PullRequestReviewDraftCard v-for="entry in generalDrafts" :key="entry.id" :draft="entry" :review="review" :comments="comments" :image-base="imageBase" />
                    </section>

                    <ol
                        v-if="comments && liveConversation && pendingAtEnd.length > 0"
                        ref="pendingRef"
                        class="conversation-pending"
                        aria-label="Comments that the provider does not list yet"
                        data-testid="pending-comments"
                    >
                        <li v-for="entry in pendingAtEnd" :key="entry.id" class="conversation-pending-entry" data-testid="pending-comment">
                            <span class="conversation-pending-meta">
                                <i class="fi fi-rr-clock" aria-hidden="true"></i>
                                Waiting for {{ providerLabel(entry.provider) }} to list the comment
                            </span>
                            <div class="markdown-content posted-comment-content conversation-pending-body" v-html="renderPending(entry.text)"></div>
                        </li>
                    </ol>

                    <ul v-if="activityShown" class="conversation-activity" aria-label="Pull request activity" data-testid="conversation-activity">
                        <li v-for="entry in visibleActivity" :key="entry.key" class="conversation-activity-entry" data-testid="conversation-activity-entry">
                            <v-icon size="small" icon="mdi-history" class="conversation-activity-icon" />
                            <span class="conversation-activity-text markdown-content" v-html="activityHtml(entry)"></span>
                            <time v-if="entry.comment.publishedAt" class="conversation-activity-time" :datetime="entry.comment.publishedAt">
                                {{ formatCommentTime(entry.comment.publishedAt) }}
                            </time>
                        </li>
                    </ul>
                    <details v-else-if="!activityExpanded && groupedActivity.length > 0" class="conversation-activity-group" data-testid="conversation-activity-group">
                        <summary>Activity ({{ groupedActivity.length }})</summary>
                        <ul class="conversation-activity" aria-label="Pull request activity">
                            <li v-for="entry in groupedActivity" :key="entry.key" class="conversation-activity-entry" data-testid="conversation-activity-entry">
                                <v-icon size="small" icon="mdi-history" class="conversation-activity-icon" />
                                <span class="conversation-activity-text markdown-content" v-html="activityHtml(entry)"></span>
                                <time v-if="entry.comment.publishedAt" class="conversation-activity-time" :datetime="entry.comment.publishedAt">
                                    {{ formatCommentTime(entry.comment.publishedAt) }}
                                </time>
                            </li>
                        </ul>
                    </details>
                </template>
            </div>
        </div>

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
    </section>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import PullRequestCommentComposer from '@/features/pull-requests/components/PullRequestCommentComposer.vue'
import PullRequestOwnCommentActions from '@/features/pull-requests/components/PullRequestOwnCommentActions.vue'
import PullRequestOwnCommentEditor from '@/features/pull-requests/components/PullRequestOwnCommentEditor.vue'
import PullRequestReviewDraftCard from '@/features/pull-requests/components/PullRequestReviewDraftCard.vue'
import PullRequestThreadActions from '@/features/pull-requests/components/PullRequestThreadActions.vue'
import PullRequestThreadStatusMenu from '@/features/pull-requests/components/PullRequestThreadStatusMenu.vue'
import { deleteQuestion, statusControl, type StatusChoice } from '@/features/pull-requests/pullRequestCommentRules'
import {
    EMPTY_CONVERSATION_FILTERS,
    FINDING_CLASSIFICATIONS,
    activityEntries,
    authorOptions,
    classificationCounts,
    matchesActivity,
    matchesDraft,
    matchesQuery,
    matchesThread,
    orderedThreads,
    threadFinding,
    type ActivityEntry,
    type ConversationFilters,
    type ConversationPlace,
} from '@/features/pull-requests/pullRequestConversation'
import { providerLabel } from '@/features/pull-requests/pullRequestFormat'
import { LIVE_FAILURE_REASONS } from '@/features/pull-requests/pullRequestLiveFailures'
import type { UsePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import type { UsePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import FilterPanelMenu, { type FilterChip } from '@/components/FilterPanelMenu.vue'
import FindingFilterFields from '@/features/reviews/components/FindingFilterFields.vue'
import RetainedFileList from '@/features/reviews/components/RetainedFileList.vue'
import RetainedThreadPanel from '@/features/reviews/components/RetainedThreadPanel.vue'
import ThreadStatusChip from '@/features/reviews/components/ThreadStatusChip.vue'
import { findingFilterChips, hasFindingFilters, normalizeFilePath } from '@/features/reviews/components/reviewBrowserFindings'
import type { RetainedFile } from '@/features/reviews/composables/useRetainedPrData'
import { renderPostedComment, type CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import { formatCommentTime, type DisplayThread } from '@/features/reviews/threadDisplay'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'
import type {
    PullRequestViewConversation,
    PullRequestViewOverview,
    PullRequestViewThread,
} from '@/services/pullRequestViewService'

const props = withDefaults(defineProps<{
    overview: PullRequestViewOverview
    conversation: PullRequestViewConversation | null
    clientId: string
    loading?: boolean
    error?: string
    findings?: CodeInsightFinding[]
    /** Whether the filters and counts that read the finding metadata of Code Insights are shown. */
    showFindingFilters?: boolean
    metadataLoading?: boolean
    metadataError?: string | null
    onRetryMetadata?: () => void
    imageBase?: CommentImageBase | null
    /** The comments of the user; without them the tab shows the conversation without controls. */
    comments?: UsePullRequestComments | null
    /** The review of the user, whose drafts the tab shows at their place. */
    review?: UsePullRequestReviewDrafts | null
}>(), {
    loading: false,
    error: '',
    findings: () => [],
    showFindingFilters: false,
    metadataLoading: false,
    metadataError: null,
    imageBase: null,
    comments: null,
    review: null,
})

const emit = defineEmits<{
    /** The location of a file thread was chosen; the view shows the changes of the file at the line. */
    locate: [thread: DisplayThread]
    retry: []
}>()

const filters = reactive<ConversationFilters>({ ...EMPTY_CONVERSATION_FILTERS })
const place = ref<ConversationPlace>({ kind: 'all' })
const pathQuery = ref('')

const threads = computed(() => orderedThreads(props.conversation?.threads ?? []))
const activity = computed(() => activityEntries(threads.value))
const authors = computed(() => authorOptions(threads.value))
const kinds = computed(() => [...new Set(props.findings.flatMap((finding) => finding.coreTags))].sort())
const findingByThread = computed(() => new Map(threads.value.map((thread) => [thread, threadFinding(thread, props.findings)])))

function matches(thread: PullRequestViewThread, within: ConversationPlace): boolean {
    return matchesThread(thread, filters, within, findingByThread.value.get(thread) ?? null)
}

// The side list counts the threads that match the filters in every place, so its counts follow the filter row.
const placeCandidates = computed(() => threads.value.filter((thread) => matches(thread, { kind: 'all' })))
const generalCount = computed(() => placeCandidates.value.filter((thread) => !thread.filePath).length)
const visibleThreads = computed(() => threads.value.filter((thread) => matches(thread, place.value)))

const filePaths = computed(() => {
    const query = pathQuery.value.trim().toLowerCase()
    const paths = placeCandidates.value.flatMap((thread) => (thread.filePath ? [normalizeFilePath(thread.filePath)] : []))
    return [...new Set(paths)].filter((path) => !query || path.toLowerCase().includes(query))
})
const treeFiles = computed<RetainedFile[]>(() => filePaths.value.map((filePath) => ({ filePath, changeType: null, isBinary: false })))
function threadsOfFile(path: string): PullRequestViewThread[] {
    const normalized = normalizeFilePath(path)
    return placeCandidates.value.filter((thread) => !!thread.filePath && normalizeFilePath(thread.filePath) === normalized)
}
function threadCountForFile(path: string): number {
    return threadsOfFile(path).length
}
function commentCountForFile(path: string): number {
    return threadsOfFile(path).reduce((total, thread) => total + thread.comments.length, 0)
}
function findingCountForFile(path: string): number {
    return threadsOfFile(path).filter((thread) => findingByThread.value.get(thread)).length
}

// With the selection Activity, a search or an author, the matching activity entries stand expanded below the threads.
// Otherwise every entry stands in the collapsed group Activity (n).
const activityExpanded = computed(() => filters.selection === 'activity' || !!filters.query.trim() || !!filters.author)
const visibleActivity = computed(() => activity.value.filter((entry) => matchesActivity(entry, filters, place.value)))
// The expanded activity stands in for the threads when no thread matches; the panel otherwise shows its empty text.
const activityShown = computed(() => activityExpanded.value && visibleActivity.value.length > 0)
const groupedActivity = computed(() => (place.value.kind === 'all' || place.value.kind === 'general') && filters.selection === 'all' && !hasFindingFilters(filters)
    ? activity.value
    : [])

const setFilters = computed(() => (Object.keys(EMPTY_CONVERSATION_FILTERS) as (keyof ConversationFilters)[])
    .filter((key) => filters[key] !== EMPTY_CONVERSATION_FILTERS[key]))
const hasFilters = computed(() => setFilters.value.length > 0 || place.value.kind !== 'all' || pathQuery.value.trim() !== '')
// A place or a filter other than the search narrows the conversation to some of its threads.
const narrowed = computed(() => place.value.kind !== 'all' || setFilters.value.some((key) => key !== 'query'))

// The chips of the filter panel: the author and the filters on the finding metadata that are set.
const panelChips = computed<FilterChip[]>(() => [
    ...(filters.author ? [{ key: 'author', label: `Author: ${authors.value.find((option) => option.value === filters.author)?.label ?? filters.author}` }] : []),
    ...findingFilterChips(filters),
])

function removePanelFilter(key: string): void {
    if (key in EMPTY_CONVERSATION_FILTERS) Object.assign(filters, { [key]: EMPTY_CONVERSATION_FILTERS[key as keyof ConversationFilters] })
}

function clearFilters(): void {
    Object.assign(filters, EMPTY_CONVERSATION_FILTERS)
    place.value = { kind: 'all' }
    pathQuery.value = ''
}

const liveOverview = computed(() => props.overview.contentSource === 'live' || props.overview.contentSource === 'copy')
// The description stands above the threads while nothing but a search narrows the conversation, and with a search
// while its text or a linked item contains the search.
const showDescription = computed(() => {
    if (!liveOverview.value || narrowed.value) return false
    return matchesQuery(props.overview.description, filters)
        || props.overview.linkedItems.some((item) => matchesQuery(`${item.type} #${item.key} ${item.title}`, filters))
})
const descriptionHtml = computed(() => renderPostedComment(props.overview.description, { images: props.imageBase }))

const classifications = computed(() => classificationCounts(threads.value, props.findings))
const shownClassifications = computed(() => FINDING_CLASSIFICATIONS.filter((classification) => classifications.value[classification] > 0))

const emptyMessage = computed(() => {
    if (threads.value.some((thread) => thread.kind !== 'activity')) return 'No conversation entries match these filters.'
    return props.conversation?.source === 'unavailable'
        ? 'ProPR could not read the conversation and retained no threads of this pull request.'
        : 'The pull request has no comments yet.'
})

function activityHtml(entry: ActivityEntry): string {
    return renderPostedComment(entry.text, { images: props.imageBase })
}

// For retained threads, the time of the answer is the newest provider activity among them, not the time of a read.
const sourceNotice = computed(() => {
    const conversation = props.conversation
    if (!conversation || conversation.source === 'live' || conversation.source === 'copy') return ''
    const reason = conversation.liveFailure ? ` ${LIVE_FAILURE_REASONS[conversation.liveFailure]}` : ''
    if (conversation.source === 'retained') {
        const lastActivity = conversation.readAt ? ` The last activity in them is from ${formatCommentTime(conversation.readAt)}.` : ''
        return `ProPR could not read the conversation from the provider.${reason} The threads below come from the data that ProPR retained for this client.${lastActivity}`
    }
    return `ProPR could not read the conversation from the provider, and it retained no threads of this pull request for this client.${reason}`
})

// The controls for comments appear while the conversation comes from the provider and the user can comment. Retained
// and unavailable conversations show none, because the source notice already explains why ProPR cannot read live.
const liveConversation = computed(() => props.conversation?.source === 'live' || props.conversation?.source === 'copy')
const writable = computed(() => liveConversation.value && !!props.comments?.canComment.value)
// A reply draft stands below its thread, and a draft on lines in the diff.
const generalDrafts = computed(() => props.review?.drafts.value.filter((draft) =>
    draft.kind === 'comment' && matchesDraft(draft.text, props.comments?.ownLogin.value ?? null, filters, place.value)) ?? [])
const draftsShown = computed(() => !!props.comments && generalDrafts.value.length > 0)
const pendingAtEnd = computed(() => props.comments?.pending.value.filter((entry) => !entry.inThread) ?? [])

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

function renderPending(text: string): string {
    return renderPostedComment(text, { images: props.imageBase })
}

// After a write, the stream shows the thread of the comment and highlights it for a moment. When the filters or the
// selected file exclude the thread, the filters are cleared first, so the written comment stays in view. Until the
// conversation lists a new thread, the stream shows the entry that waits for it.
const streamRef = ref<HTMLElement | null>(null)
const pendingRef = ref<HTMLElement | null>(null)
const highlightedThreadId = ref<string | null>(null)
let revealed = 0
let highlightTimer: ReturnType<typeof setTimeout> | null = null

function threadElement(threadId: string): HTMLElement | undefined {
    const elements = streamRef.value?.querySelectorAll<HTMLElement>('[data-thread-id]') ?? []
    return Array.from(elements).find((element) => element.dataset.threadId === threadId)
}

watch(() => [props.comments?.written.value ?? null, visibleThreads.value] as const, async ([written]) => {
    if (!written || written.sequence === revealed) return
    const listed = threads.value.find((thread) => thread.threadId === written.threadKey)
    if (listed && !visibleThreads.value.includes(listed)) {
        clearFilters()
        return
    }
    await nextTick()
    const element = threadElement(written.threadKey)
    if (!element) {
        pendingRef.value?.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' })
        return
    }
    revealed = written.sequence
    element.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' })
    highlightedThreadId.value = written.threadKey
    if (highlightTimer) clearTimeout(highlightTimer)
    highlightTimer = setTimeout(() => {
        highlightTimer = null
        highlightedThreadId.value = null
    }, 2500)
})

onBeforeUnmount(() => {
    if (highlightTimer) clearTimeout(highlightTimer)
})

watch(() => props.showFindingFilters, (available) => {
    if (!available) Object.assign(filters, { kind: '', severity: '', outcome: '', impact: '', likelihood: '', riskSeverity: '', confidence: '' })
})

// A selected file or folder without a matching thread returns the stream to every thread.
watch(visibleThreads, (shown) => {
    if (shown.length === 0 && (place.value.kind === 'file' || place.value.kind === 'folder')) place.value = { kind: 'all' }
})
</script>

<style scoped>
.pr-conversation {
    display: flex;
    flex-direction: column;
    gap: 0.4rem;
    height: 100%;
    min-height: 0;
    overflow: hidden;
}

/* Filter row, as in the Browser tab: the fields share one line and wrap below it when the line is full. */
.conversation-filter-row {
    display: flex;
    flex: 0 0 auto;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.4rem 0.6rem;
    padding: 0.4rem 0.6rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}
.conversation-filter {
    display: flex;
    align-items: center;
    gap: 0.35rem;
    font-size: 0.72rem;
    color: var(--color-text-muted);
    white-space: nowrap;
}
.conversation-filter select {
    width: auto;
    min-height: 1.85rem;
    padding: 0.2rem 1.5rem 0.2rem 0.45rem;
    border-radius: var(--radius-xs);
    background-position: right 0.4rem center;
    font-size: 0.78rem;
}
.conversation-search,
.conversation-path-search {
    margin: 0;
    padding: 0.3rem 0.5rem;
    font-size: 0.8rem;
}
.conversation-search {
    flex: 0 1 13rem;
    min-width: 9rem;
}
.conversation-link-button {
    padding: 0;
    border: 0;
    background: none;
    color: var(--color-accent);
    font: inherit;
    font-size: 0.78rem;
    text-decoration: underline;
    cursor: pointer;
}
.conversation-add-comment {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    margin-left: auto;
    padding: 0.3rem 0.75rem;
    font-size: 0.78rem;
    white-space: nowrap;
}
.conversation-metadata-notice {
    flex-basis: 100%;
    margin: 0;
    font-size: 0.75rem;
    color: var(--color-text-muted);
}

.conversation-notice {
    display: flex;
    flex: 0 0 auto;
    align-items: flex-start;
    gap: 0.5rem;
    margin: 0;
    padding: 0.5rem 0.75rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-accent-soft);
    font-size: 0.8rem;
}
.conversation-notice i {
    margin-top: 0.1rem;
    color: var(--color-accent);
}

.conversation-grid {
    display: grid;
    flex: 1 1 auto;
    grid-template-columns: minmax(12rem, 18rem) minmax(0, 1fr);
    gap: 0.6rem;
    min-height: 0;
}
.conversation-side,
.conversation-stream {
    min-height: 0;
    overflow: auto;
    overscroll-behavior: contain;
}
.conversation-side {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    padding: 0.5rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}
.conversation-path-search {
    width: 100%;
}
.conversation-place {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    width: 100%;
    padding: 0.3rem 0.45rem;
    border: 1px solid transparent;
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.82rem;
    text-align: left;
    cursor: pointer;
}
.conversation-place:hover {
    background: var(--color-surface-raised);
}
.conversation-place[aria-pressed='true'] {
    border-color: var(--color-border);
    background: var(--color-accent-soft);
}
.conversation-place-name {
    flex: 1 1 auto;
}
.conversation-count {
    font-size: 0.72rem;
    color: var(--color-text-muted);
}
.conversation-side-empty {
    margin: 0.3rem 0 0;
    font-size: 0.78rem;
    color: var(--color-text-muted);
}

.conversation-stream {
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
    padding-right: 0.2rem;
}
.conversation-muted {
    margin: 0;
    color: var(--color-text-muted);
}
.conversation-error {
    margin: 0;
    color: var(--color-danger);
}

.conversation-description {
    padding: 1rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}
.conversation-card-title {
    margin: 0 0 0.6rem;
    font-size: 0.95rem;
}
.conversation-card-subtitle {
    margin: 0.9rem 0 0.4rem;
    font-size: 0.82rem;
}
.conversation-description-body {
    font-size: 0.88rem;
    line-height: 1.5;
    overflow-wrap: anywhere;
}
.conversation-description-body :deep(img) {
    max-width: 100%;
}
.conversation-linked-list {
    display: flex;
    flex-direction: column;
    gap: 0.3rem;
    margin: 0;
    padding: 0;
    list-style: none;
}
.conversation-linked-item {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 0.4rem;
    font-size: 0.82rem;
}
.conversation-linked-type,
.conversation-linked-state {
    font-size: 0.72rem;
    color: var(--color-text-muted);
}
.conversation-linked-state {
    padding: 0 0.4rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
}
.conversation-linked-key {
    font-family: monospace;
    color: var(--color-accent);
}

.conversation-classifications {
    display: flex;
    flex-wrap: wrap;
    gap: 0.4rem;
}
.conversation-classification {
    padding: 0.1rem 0.55rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    font-size: 0.75rem;
    color: var(--color-text-muted);
    text-transform: capitalize;
}
.conversation-classification--error {
    color: var(--color-danger);
}
.conversation-classification--warning {
    color: var(--color-warning);
}
.conversation-classification--suggestion {
    color: var(--color-accent);
}
.conversation-classification--info {
    color: var(--color-info);
}

.conversation-drafts {
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
}
.conversation-pending {
    display: flex;
    flex-direction: column;
    gap: 0.6rem;
    margin: 0;
    padding: 0;
    list-style: none;
}
.conversation-pending-entry {
    padding: 0.75rem 1rem;
    border: 1px dashed var(--color-border);
    border-radius: var(--radius-md);
    opacity: 0.8;
}
.conversation-pending-meta {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    margin-bottom: 0.3rem;
    font-size: 0.75rem;
    font-style: italic;
    color: var(--color-text-muted);
}
.conversation-pending-body {
    font-size: 0.88rem;
    line-height: 1.5;
    overflow-wrap: anywhere;
}

.conversation-activity-group summary {
    cursor: pointer;
    font-size: 0.85rem;
    font-weight: 600;
}
.conversation-activity {
    display: flex;
    flex-direction: column;
    gap: 0.35rem;
    margin: 0.5rem 0 0;
    padding: 0;
    list-style: none;
}
.conversation-activity-entry {
    display: flex;
    align-items: baseline;
    gap: 0.5rem;
    font-size: 0.82rem;
}
.conversation-activity-icon {
    color: var(--color-text-muted);
}
.conversation-activity-text {
    flex: 1 1 auto;
    min-width: 0;
    overflow-wrap: anywhere;
}
.conversation-activity-text :deep(p) {
    display: inline;
    margin: 0;
}
.conversation-activity-time {
    font-family: monospace;
    font-size: 0.72rem;
    color: var(--color-text-muted);
    white-space: nowrap;
}

@media (max-width: 900px) {
    .conversation-grid {
        grid-template-columns: minmax(0, 1fr);
        grid-template-rows: auto minmax(0, 1fr);
    }
    .conversation-side {
        max-height: 14rem;
    }
}
</style>
