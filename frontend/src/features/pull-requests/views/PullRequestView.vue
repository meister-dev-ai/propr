<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <div class="page-view pr-review-page" role="main">
        <div class="header-stack">
            <!-- First row: the back link, the title with its number and state, and the actions on the right. -->
            <div class="header-row">
                <a class="back-link" :href="backHref" data-testid="pr-back-link" @click="goBack">← {{ backLabel }}</a>
                <div class="pr-title-row">
                    <h2 class="pr-title" :title="title" data-testid="pr-view-title">{{ title }}</h2>
                    <span v-if="number != null" class="pr-number">#{{ number }}</span>
                    <span v-if="overview?.state" class="state-badge" :class="'state-' + overview.state" data-testid="pr-view-state">
                        {{ stateLabel(overview.state) }}
                    </span>
                    <span
                        v-if="isBlocked"
                        class="blocked-badge"
                        title="Blocked from review processing — new pushes are not reviewed"
                    >
                        <i class="fi fi-rr-ban"></i> Blocked
                    </span>
                    <PullRequestPausedMarker v-if="headerItem" :item="headerItem" />
                </div>
                <div class="header-actions">
                    <button
                        v-if="overview"
                        type="button"
                        class="btn-ghost header-icon-button"
                        data-testid="pr-view-refresh"
                        :disabled="refreshing || refreshBlocked"
                        :title="refreshing ? 'Refreshing…' : 'Read the pull request and its conversation from the provider again'"
                        :aria-label="refreshing ? 'Refreshing' : 'Refresh'"
                        @click="refresh"
                    >
                        <i class="fi fi-rr-refresh" :class="{ 'header-icon-spin': refreshing }" aria-hidden="true"></i>
                    </button>
                    <PullRequestRowActions
                        v-if="headerItem"
                        :item="headerItem"
                        @changed="reloadAfterAction"
                        @message="actionMessage = $event"
                    />
                    <PullRequestVoteControl
                        v-if="overview"
                        :actions="actions"
                        :number="overview.identity.number"
                        :image-base="imageBase"
                        @load-new-commits="loadNewCommits"
                    />
                    <PullRequestMergeControl
                        v-if="overview"
                        :merge="merge"
                        :number="overview.identity.number"
                        :source-branch="overview.sourceBranch"
                        :target-branch="overview.targetBranch"
                        @load-new-commits="loadNewCommits"
                    />
                    <OverflowMenu v-if="stateActions.shown.value || canManage" class="pr-actions-menu" title="More actions">
                        <template #default="{ close }">
                            <template v-if="stateActions.shown.value">
                                <div v-for="entry in stateActions.entries.value" :key="entry.name" class="pr-menu-entry">
                                    <button
                                        type="button"
                                        class="overflow-menu-item"
                                        :disabled="!entry.available || stateActions.busy.value"
                                        :data-action="entry.name"
                                        data-testid="pr-state-action"
                                        @click="close(); stateActions.request(entry.name)"
                                    >
                                        <i :class="STATE_ACTION_ICONS[entry.name]" aria-hidden="true"></i>
                                        {{ entry.label }}
                                    </button>
                                    <p
                                        v-if="entry.message"
                                        class="pr-menu-note"
                                        :class="{ 'pr-menu-note--refused': !entry.available }"
                                        data-testid="pr-state-action-message"
                                    >{{ entry.message }}</p>
                                </div>
                            </template>
                            <hr v-if="stateActions.shown.value && canManage" class="pr-menu-separator" />
                            <button
                                v-if="canManage"
                                type="button"
                                class="overflow-menu-item"
                                :disabled="blocking"
                                @click="toggleBlock(); close()"
                            >
                                <i :class="isBlocked ? 'fi fi-rr-play' : 'fi fi-rr-ban'"></i>
                                {{ isBlocked ? 'Unblock PR' : 'Block PR' }}
                            </button>
                        </template>
                    </OverflowMenu>
                    <ConfirmDialog
                        :open="!!stateActions.question.value"
                        :message="stateActions.question.value?.message ?? ''"
                        :confirm-label="stateActions.question.value?.confirmLabel"
                        @confirm="stateActions.confirm()"
                        @cancel="stateActions.cancel()"
                    />
                </div>
            </div>
            <!--
                Second row, one muted line: where the pull request comes from, its merge status, build and votes, and on
                the right the client, the account and the link to the provider. The client selector also stands while
                the overview loads or after its read failed, so the user can switch to another client.
            -->
            <div v-if="overview || clients.length > 1" class="pr-meta-row" data-testid="pr-view-meta">
                <template v-if="overview">
                    <span class="pr-origin">
                        <span class="pr-repo" :title="overview.repositoryPath">{{ overview.repositoryPath }}</span>
                        <span v-if="overview.sourceBranch || overview.targetBranch" class="pr-branches" data-testid="pr-view-branches" :title="`${overview.sourceBranch ?? '—'} → ${overview.targetBranch ?? '—'}`">
                            <code>{{ overview.sourceBranch ?? '—' }}</code> → <code>{{ overview.targetBranch ?? '—' }}</code>
                        </span>
                        <span v-if="overview.author" class="pr-author" :title="overview.author.displayName">by {{ overview.author.displayName }}</span>
                    </span>
                    <PullRequestReadinessLine
                        :actions="actions"
                        :merge="merge"
                        :state-actions="stateActions"
                        @load-new-commits="loadNewCommits"
                    />
                    <!-- The checks of the readiness cover the build, so the build of the list stands only without them. -->
                    <span
                        v-if="buildShown"
                        class="pr-chip pr-build"
                        :class="'build-' + overview.buildStatus"
                        role="img"
                        :title="buildStatusLabel(overview.buildStatus)"
                        :aria-label="buildStatusLabel(overview.buildStatus)"
                        data-testid="pr-view-build"
                    >
                        <i :class="buildStatusIcon(overview.buildStatus)" aria-hidden="true"></i>
                    </span>
                    <span v-if="votesShown" class="pr-chip pr-votes" :title="reviewersTitle(overview.reviewers)" data-testid="pr-view-votes">
                        {{ voteSummaryLabel(overview.votes) }}
                    </span>
                </template>
                <span class="pr-meta-end">
                    <select
                        v-if="clients.length > 1"
                        v-model="selectedClientId"
                        class="client-select"
                        data-testid="pr-client-select"
                        aria-label="Client through which the pull request is shown"
                        title="Client through which the pull request is shown"
                    >
                        <option v-for="client in clients" :key="client.clientId" :value="client.clientId">
                            {{ client.clientName }}{{ client.contentReadable ? '' : ' (elevation required)' }}
                        </option>
                    </select>
                    <template v-if="overview">
                        <PullRequestAccountMenu :comments="comments" :actions="actions" :merge="merge" />
                        <a
                            v-if="overview.webUrl"
                            class="pr-provider-link"
                            :href="overview.webUrl"
                            target="_blank"
                            rel="noopener noreferrer"
                            :title="`Open in ${providerLabel(overview.identity.provider)}`"
                            :aria-label="`Open in ${providerLabel(overview.identity.provider)}`"
                            data-testid="pr-view-provider-link"
                        ><i class="fi fi-rr-arrow-up-right-from-square" aria-hidden="true"></i></a>
                    </template>
                </span>
                <span v-if="overview?.source === 'reviewJob'" class="pr-source-note">
                    The pull request list of this client does not list the pull request. The title and the branches come from the newest review job.
                </span>
            </div>
            <template v-if="overview">
                <PullRequestReviewBar :review="reviewDrafts" />
                <PullRequestReviewSubmitDialog
                    :review="reviewDrafts"
                    :comments="comments"
                    :actions="actions"
                    :number="overview.identity.number"
                    :image-base="imageBase"
                />
            </template>
            <p v-if="refreshMessage" class="action-message" role="status" data-testid="pr-view-refresh-message">{{ refreshMessage }}</p>
            <p v-if="actionMessage" class="action-message" :class="{ error: actionMessage.isError }" role="status">{{ actionMessage.text }}</p>
            <p v-if="blockError" class="error block-error">{{ blockError }}</p>

            <!--
                The one place a person is told the pull request has moved on. Automatic triggers review only the first
                increment, so without this notice the branch is ahead of its review without a hint. The notice takes one
                line; the detail ends with an ellipsis when the line is full, and its title holds the whole text.
            -->
            <div v-if="pendingReview" class="pending-review" role="status" data-testid="pr-pending-review">
                <i class="fi fi-rr-info pending-review__icon" aria-hidden="true"></i>
                <strong class="pending-review__label">New commits since the last review.</strong>
                <span class="pending-review__detail" :title="pendingReviewDescription">{{ pendingReviewDescription }}</span>
                <button
                    v-if="canRequestReview"
                    type="button"
                    class="pending-review__action"
                    :disabled="requestingReview"
                    @click="requestReview()"
                >
                    <i class="fi fi-rr-play" aria-hidden="true"></i>
                    {{ requestingReview ? 'Requesting…' : 'Review current state' }}
                </button>
            </div>
            <p v-if="requestReviewMessage" class="pending-review__result">{{ requestReviewMessage }}</p>
            <p v-if="requestReviewError" class="error">{{ requestReviewError }}</p>

            <!-- The tabs take their own row below the header, apart from the actions. -->
                <div v-if="overview" class="pr-tabs" role="tablist" aria-label="Pull request sections" @keydown="onTabKeydown">
                    <button
                        v-for="tab in visibleTabs"
                        :id="'pr-tab-' + tab.slug"
                        :key="tab.id"
                        type="button"
                        role="tab"
                        class="tab-btn pr-tab-btn"
                        :class="{ 'tab-active': activeTab === tab.id }"
                        :aria-selected="activeTab === tab.id"
                        :aria-controls="'pr-panel-' + tab.slug"
                        :tabindex="activeTab === tab.id ? 0 : -1"
                        :data-testid="'pr-tab-' + tab.slug"
                        @click="selectTab(tab.id)"
                    >{{ tab.label }}<span v-if="tab.count" class="pr-tab-count" :title="tab.countTitle" data-testid="pr-tab-count">{{ tab.count }}</span></button>
                </div>
        </div>

        <p v-if="loading && !overview" class="loading">Loading…</p>
        <ElevationRequiredNotice
            v-else-if="elevationRequired"
            :requirement="elevationRequired"
            subject="this pull request"
            @started="reload"
        />
        <p v-else-if="error" class="error">{{ error }}</p>
        <div v-else-if="notFound" class="pr-not-found">
            <p class="empty-state" data-testid="pr-view-not-found">{{ notFound }}</p>
            <p class="pr-not-found-hint">
                The pull request list may not contain the pull request yet, for example when it was opened after the last
                refresh of the list. A refresh reads the pull requests from the provider, and the view loads again afterwards.
            </p>
            <button
                type="button"
                class="btn-secondary"
                data-testid="pr-view-refresh-list"
                :disabled="listRefreshing"
                @click="refreshListAndReload"
            >
                <i class="fi fi-rr-refresh" aria-hidden="true"></i>
                {{ listRefreshing ? 'Refreshing the pull request list…' : 'Refresh the pull request list' }}
            </button>
            <p v-if="listRefreshMessage" class="pr-not-found-hint" role="status" data-testid="pr-view-refresh-list-message">{{ listRefreshMessage }}</p>
        </div>

        <template v-else-if="overview && identity">
            <div v-show="activeTab === 'conversation'" id="pr-panel-conversation" class="pr-tab-panel" role="tabpanel" aria-labelledby="pr-tab-conversation" data-testid="pr-panel-conversation">
                <PullRequestConversationTab
                    :overview="overview"
                    :conversation="comments.shownConversation.value"
                    :client-id="overview.clientId"
                    :loading="conversationLoading"
                    :error="conversationError"
                    :findings="canViewCodeQuality ? findingMetadata.findings.value : []"
                    :show-finding-filters="canViewCodeQuality"
                    :metadata-loading="findingMetadata.loading.value"
                    :metadata-error="findingMetadata.error.value"
                    :on-retry-metadata="findingMetadata.load"
                    :image-base="imageBase"
                    :comments="comments"
                    :review="reviewDrafts"
                    @locate="locate"
                    @retry="loadConversation"
                />
            </div>

            <!-- Rendered only once opened: the Changes tab reads the diffs of the shown files as soon as it is mounted. It
                 stays mounted afterwards, so the selected file and the filters survive a change of tab. -->
            <div v-if="changesOpened" v-show="activeTab === 'changes'" id="pr-panel-changes" class="pr-tab-panel pr-changes-panel" role="tabpanel" aria-labelledby="pr-tab-changes" data-testid="pr-panel-changes">
                <PullRequestChangesTab
                    v-if="changes"
                    :changes="changes"
                    :overview="overview"
                    :findings="canViewCodeQuality ? findingMetadata.findings.value : []"
                    :show-finding-filters="canViewCodeQuality"
                    :metadata-loading="findingMetadata.loading.value"
                    :metadata-error="findingMetadata.error.value"
                    :on-retry-metadata="findingMetadata.load"
                    :focus="changesFocus"
                    :image-base="imageBase"
                    :comments-error="conversationError"
                    :comments-shown="!!conversation"
                    :marks="reviewMarks"
                    :comments="comments"
                    :review="reviewDrafts"
                    :live-conversation="conversation?.source === 'live' || conversation?.source === 'copy'"
                    @retry-comments="loadConversation"
                    @show-file="changesFile = $event"
                />
            </div>

            <!-- Rendered only once opened: a selected commit reads its changes as soon as the tab is mounted. It stays mounted
                 afterwards, so the selected file of a commit survives a change of tab. -->
            <div v-if="commitsOpened" v-show="activeTab === 'commits'" id="pr-panel-commits" class="pr-tab-panel" :class="{ 'pr-commit-panel': !!selectedCommit }" role="tabpanel" aria-labelledby="pr-tab-commits" data-testid="pr-panel-commits">
                <PullRequestCommitsTab
                    v-if="commits && identity"
                    :commits="commits"
                    :overview="overview"
                    :identity="identity"
                    :commit="selectedCommit"
                    :image-base="imageBase"
                    @select="selectCommit"
                />
            </div>

            <!-- Rendered only once opened, so the reviews of every client are read only for a person who looks at them. -->
            <div v-if="reviewsOpened" v-show="activeTab === 'reviews'" id="pr-panel-reviews" class="pr-tab-panel" role="tabpanel" aria-labelledby="pr-tab-reviews" data-testid="pr-panel-reviews">
                <PullRequestReviewsTab
                    :identity="identity"
                    :client-id="overview.clientId"
                    :client-name="overview.clientName"
                    :refresh-key="reviewsRefreshKey"
                    :active="activeTab === 'reviews'"
                />
            </div>

            <!-- Rendered only once opened: the reads behind it are three requests nobody asked for while looking at
                 another tab. -->
            <div v-if="canViewCodeQuality" v-show="activeTab === 'code-quality'" id="pr-panel-code-quality" class="pr-tab-panel" role="tabpanel" aria-labelledby="pr-tab-code-quality" data-testid="pr-panel-code-quality">
                <PrCodeQualityTab
                    v-if="activeTab === 'code-quality' && retainedIdentity"
                    :client-id="retainedIdentity.clientId"
                    :repository-id="retainedIdentity.repositoryId"
                    :pull-request-id="retainedIdentity.pullRequestId"
                />
            </div>
        </template>

        <p v-else-if="!loading" class="empty-state">Open a pull request from the Pull Requests tab or from the review history.</p>
    </div>
</template>

<script lang="ts" setup>
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, useId, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import OverflowMenu from '@/components/OverflowMenu.vue'
import PullRequestConversationTab from '@/features/pull-requests/components/PullRequestConversationTab.vue'
import PullRequestMergeControl from '@/features/pull-requests/components/PullRequestMergeControl.vue'
import PullRequestPausedMarker from '@/features/pull-requests/components/PullRequestPausedMarker.vue'
import PullRequestAccountMenu from '@/features/pull-requests/components/PullRequestAccountMenu.vue'
import PullRequestReadinessLine from '@/features/pull-requests/components/PullRequestReadinessLine.vue'
import PullRequestReviewBar from '@/features/pull-requests/components/PullRequestReviewBar.vue'
import PullRequestReviewSubmitDialog from '@/features/pull-requests/components/PullRequestReviewSubmitDialog.vue'
import PullRequestReviewsTab from '@/features/pull-requests/components/PullRequestReviewsTab.vue'
import PullRequestRowActions from '@/features/pull-requests/components/PullRequestRowActions.vue'
import PullRequestVoteControl from '@/features/pull-requests/components/PullRequestVoteControl.vue'
import { REVIEW_POLL_INTERVAL_MS, RUNNING_REVIEW_STATUSES } from '@/features/pull-requests/reviewPolling'
import {
    buildStatusIcon,
    buildStatusLabel,
    providerLabel,
    reviewersTitle,
    stateLabel,
    voteSummaryLabel,
} from '@/features/pull-requests/pullRequestFormat'
import {
    DEFAULT_PULL_REQUEST_VIEW_TAB,
    originLabel,
    originRoute,
    previousEntryIsOrigin,
    pullRequestViewRoute,
    readIdentity,
    readLegacyCoordinates,
    readOrigin,
    readTab,
    readCommit,
    type PullRequestViewIdentity,
    type PullRequestViewTab,
} from '@/features/pull-requests/pullRequestViewRoute'
import { usePullRequestActions } from '@/features/pull-requests/usePullRequestActions'
import { usePullRequestComments } from '@/features/pull-requests/usePullRequestComments'
import { usePullRequestMerge } from '@/features/pull-requests/usePullRequestMerge'
import { usePullRequestStateActions } from '@/features/pull-requests/usePullRequestStateActions'
import { usePullRequestReviewDrafts } from '@/features/pull-requests/usePullRequestReviewDrafts'
import { usePullRequestConversation } from '@/features/pull-requests/usePullRequestConversation'
import type { PullRequestRowMessage } from '@/features/pull-requests/usePullRequestRowMessages'
import PullRequestChangesTab from '@/features/pull-requests/components/PullRequestChangesTab.vue'
import PullRequestCommitsTab from '@/features/pull-requests/components/PullRequestCommitsTab.vue'
import { usePullRequestCommits, type UsePullRequestCommits } from '@/features/pull-requests/usePullRequestCommits'
import { usePullRequestChanges, type UsePullRequestChanges } from '@/features/pull-requests/usePullRequestChanges'
import { usePullRequestReviewMarks, type UsePullRequestReviewMarks } from '@/features/pull-requests/usePullRequestReviewMarks'
import type { BrowserFocus } from '@/features/reviews/components/RetainedBrowserTab.vue'
import PrCodeQualityTab from '@/features/reviews/components/PrCodeQualityTab.vue'
import { usePrFindingMetadata } from '@/features/reviews/composables/usePrFindingMetadata'
import type { RetainedPrIdentity } from '@/features/reviews/composables/useRetainedPrData'
import type { CommentImageBase } from '@/features/reviews/postedCommentMarkdown'
import type { DisplayThread } from '@/features/reviews/threadDisplay'
import {
    blockPr,
    submitReviewByCoordinates,
    unblockPr,
    type PullRequestIdentity,
    type SubmitReviewByCoordinatesOutcome,
} from '@/services/jobsService'
import { listPullRequests, refreshPullRequests, type PullRequestHubClientStatus, type PullRequestHubItem } from '@/services/pullRequestHubService'
import {
    getPullRequestViewOverview,
    listPullRequestViewClients,
    refreshPullRequestView,
    resolvePullRequestView,
    type PullRequestViewClient,
    type PullRequestViewOverview,
} from '@/services/pullRequestViewService'
import { useSession } from '@/composables/useSession'
import { chatCommentWrite, reportReviewDraftChange, samePullRequest, setChatPullRequestContext } from '@/features/chat/chatPullRequestContext'
import ElevationRequiredNotice from '@/features/elevations/components/ElevationRequiredNotice.vue'
import { ElevationRequiredError, type ElevationRequirement } from '@/services/elevationRequirement'
import { RoleLevel } from '@/composables/roles'

const UNKNOWN_PULL_REQUEST = 'ProPR does not know this pull request in this client.'
const NO_CLIENT = 'None of your clients reaches this pull request.'

const route = useRoute()
const router = useRouter()
const { hasClientRole, isCapabilityAvailable } = useSession()

const identity = computed(() => readIdentity(route.query))
function keyOf(value: PullRequestViewIdentity): string {
    return `${value.provider}|${value.host.toLowerCase().replace(/\/+$/, '')}|${value.repository.toLowerCase()}|${value.number}`
}
const identityKey = computed(() => (identity.value ? keyOf(identity.value) : ''))
const legacy = computed(() => readLegacyCoordinates(route.query))
const clientId = computed(() => {
    const value = route.query.clientId
    return typeof value === 'string' && value.length > 0 ? value : null
})
const origin = computed(() => readOrigin(route.query))
const number = computed(() => identity.value?.number ?? legacy.value?.number ?? null)

const clients = ref<PullRequestViewClient[]>([])
const defaultClientId = ref<string | null>(null)
let clientsKey = ''
const overview = ref<PullRequestViewOverview | null>(null)
const loading = ref(false)
const error = ref('')
const notFound = ref('')
const elevationRequired = ref<ElevationRequirement | null>(null)
// The results of the actions belong to the pull request and the client they were taken on. A refresh after an action
// keeps them; another pull request or another client clears them.
const actionMessage = ref<PullRequestRowMessage | null>(null)
const blockError = ref('')
const requestReviewMessage = ref('')
const requestReviewError = ref('')
const reviewsRefreshKey = ref(0)
let sequence = 0
let selectionKey = ''
let overviewPollTimer: ReturnType<typeof setTimeout> | null = null
let unmounted = false

const title = computed(() => overview.value?.title || (number.value != null ? `Pull request #${number.value}` : 'Pull request'))

// The same rule as the top-level Code Quality area: client access, which this whole view already requires, plus the
// licence.
const canViewCodeQuality = computed(() => isCapabilityAvailable('code-insights'))

interface ViewTab {
    id: PullRequestViewTab
    slug: string
    label: string
    /** The number beside the label, or an empty string. */
    count?: string
    countTitle?: string
}

const visibleTabs = computed<ViewTab[]>(() => [
    { id: 'conversation', slug: 'conversation', label: 'Conversation' },
    { id: 'changes', slug: 'changes', label: 'Changes' },
    { id: 'commits', slug: 'commits', label: 'Commits', ...commitCount.value },
    { id: 'reviews', slug: 'reviews', label: 'Reviews' },
    ...(canViewCodeQuality.value ? [{ id: 'code-quality' as const, slug: 'code-quality', label: 'Code Quality' }] : []),
])

const activeTab = computed<PullRequestViewTab>(() => {
    const tab = readTab(route.query)
    return tab === 'code-quality' && !canViewCodeQuality.value ? DEFAULT_PULL_REQUEST_VIEW_TAB : tab
})

const reviewsOpened = ref(false)
const changesOpened = ref(false)
const commitsOpened = ref(false)
const conversationOpened = ref(false)
watch(activeTab, (tab) => {
    if (tab === 'reviews') reviewsOpened.value = true
    if (tab === 'changes') changesOpened.value = true
    if (tab === 'commits') commitsOpened.value = true
    if (tab === 'conversation') conversationOpened.value = true
}, { immediate: true })

// The tab stays in the address, so a link or a reload opens the same tab. Replacing the entry keeps the back button
// on the page before the view.
function selectTab(tab: PullRequestViewTab): void {
    if (tab === activeTab.value) return
    void router.replace({ query: { ...route.query, tab: tab === DEFAULT_PULL_REQUEST_VIEW_TAB ? undefined : tab } })
}

// The selected commit of the Commits tab stays in the address as well, so a link opens the diff of the commit.
const selectedCommit = computed(() => readCommit(route.query))
function selectCommit(commit: string | null): void {
    void router.replace({ query: { ...route.query, tab: 'commits', commit: commit ?? undefined } })
}

function onTabKeydown(event: KeyboardEvent): void {
    const tabs = visibleTabs.value
    const current = tabs.findIndex(tab => tab.id === activeTab.value)
    let index = current
    if (event.key === 'ArrowRight') index = (current + 1) % tabs.length
    else if (event.key === 'ArrowLeft') index = (current + tabs.length - 1) % tabs.length
    else if (event.key === 'Home') index = 0
    else if (event.key === 'End') index = tabs.length - 1
    else return
    event.preventDefault()
    selectTab(tabs[index]!.id)
    ;(event.currentTarget as HTMLElement).querySelectorAll<HTMLButtonElement>('[role="tab"]')[index]?.focus()
}

const selectedClientId = computed({
    get: () => clientId.value ?? '',
    set: (value: string) => {
        if (value && value !== clientId.value) void router.replace({ query: { ...route.query, clientId: value } })
    },
})

const backLabel = computed(() => originLabel(origin.value))
const backHref = computed(() => router.resolve(originRoute(origin.value)).href)

// When the previous entry of the history is the list that opened the view, the back link goes back, so the list
// returns with its filters and its scroll position. Otherwise it opens the list. A click with a modifier key or another
// button stays with the browser, which opens the link in a new tab or window.
function goBack(event: MouseEvent): void {
    if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return
    event.preventDefault()
    if (previousEntryIsOrigin(window.history.state?.back, origin.value)) {
        router.back()
        return
    }
    void router.push(originRoute(origin.value))
}

/**
 * Brings the view in line with the address. Legacy coordinates are resolved to the identity, and a missing client is
 * replaced by the client the server selects; both replace the address, which runs this function again.
 */
async function sync(): Promise<void> {
    const request = ++sequence
    stopOverviewPoll()
    error.value = ''
    notFound.value = ''
    elevationRequired.value = null

    const coordinates = legacy.value
    if (coordinates) {
        overview.value = null
        // An old link is resolved through the client it names, so a user without a role in that client cannot open it.
        // A platform administrator holds every role here.
        if (!hasClientRole(coordinates.clientId, RoleLevel.Viewer)) {
            await router.replace({ name: 'access-denied' })
            return
        }
        loading.value = true
        try {
            const resolved = await resolvePullRequestView(coordinates)
            if (request !== sequence) return
            if (!resolved) {
                notFound.value = UNKNOWN_PULL_REQUEST
                return
            }
            await router.replace(pullRequestViewRoute(resolved, { clientId: coordinates.clientId, tab: readTab(route.query), from: origin.value }))
        } catch (err) {
            if (request === sequence) fail(err)
        } finally {
            if (request === sequence) loading.value = false
        }
        return
    }

    const current = identity.value
    if (!current) {
        overview.value = null
        clients.value = []
        clientsKey = ''
        loading.value = false
        return
    }

    // The overview of another pull request or another client leaves the screen at once, so no action of the header
    // applies to it while the new one loads.
    if (overview.value && (overview.value.clientId !== clientId.value || keyOf(overview.value.identity) !== identityKey.value)) {
        overview.value = null
    }

    loading.value = true
    try {
        if (clientsKey !== identityKey.value) {
            const list = await listPullRequestViewClients(current)
            if (request !== sequence) return
            clients.value = list.clients
            defaultClientId.value = list.defaultClientId
            clientsKey = identityKey.value
        }

        // A shared link can name a client that the recipient does not reach. The server lists only the clients the
        // caller reaches, so the view opens the pull request through the client the server selects and replaces the
        // address. The server still checks the role of the caller in the client of every read.
        const named = clientId.value
        if (!named || !clients.value.some((client) => client.clientId === named)) {
            overview.value = null
            if (!defaultClientId.value) {
                notFound.value = NO_CLIENT
                return
            }
            await router.replace({ query: { ...route.query, clientId: defaultClientId.value } })
            return
        }

        const result = await getPullRequestViewOverview(clientId.value, current)
        if (request !== sequence) return
        overview.value = result
        if (!result) notFound.value = UNKNOWN_PULL_REQUEST
    } catch (err) {
        if (request === sequence) {
            overview.value = null
            fail(err)
        }
    } finally {
        if (request === sequence) {
            loading.value = false
            scheduleOverviewPoll()
        }
    }
}

// While a review of the pull request in the selected client is queued or running, the overview is read again at the
// interval of the pull request list, so Stop changes to Start once the reviews have finished. The latest review can have
// finished while an older review still runs, so the overview reports the running reviews apart from the latest one.
// Without such a review, a hidden page and an unmounted view read nothing.
function overviewHasRunningReview(): boolean {
    const shown = overview.value
    if (!shown) return false
    const status = shown.latestReview?.status
    return shown.hasRunningReview || (status !== undefined && RUNNING_REVIEW_STATUSES.has(status))
}

function stopOverviewPoll(): void {
    if (overviewPollTimer) clearTimeout(overviewPollTimer)
    overviewPollTimer = null
}

function scheduleOverviewPoll(): void {
    stopOverviewPoll()
    if (unmounted || document.visibilityState === 'hidden' || !overviewHasRunningReview()) return
    overviewPollTimer = setTimeout(() => {
        overviewPollTimer = null
        void refreshOverview()
    }, REVIEW_POLL_INTERVAL_MS)
}

// Reads the overview of the shown pull request and client again. A failed read keeps the overview on screen, and the
// next read follows at the interval.
async function refreshOverview(): Promise<void> {
    const current = identity.value
    const selected = clientId.value
    const shown = overview.value
    if (unmounted || !current || !selected || !shown || shown.clientId !== selected || keyOf(shown.identity) !== keyOf(current)) return
    const request = ++sequence
    try {
        const result = await getPullRequestViewOverview(selected, current)
        if (request !== sequence) return
        overview.value = result
        if (!result) notFound.value = UNKNOWN_PULL_REQUEST
    } catch {
        // The overview on screen stays until a read succeeds.
    } finally {
        if (request === sequence) scheduleOverviewPoll()
    }
}

function handleVisibilityChange(): void {
    if (document.visibilityState === 'hidden') {
        stopOverviewPoll()
    } else if (!overviewPollTimer && !loading.value && overviewHasRunningReview()) {
        void refreshOverview()
    }
}

onMounted(() => document.addEventListener('visibilitychange', handleVisibilityChange))
onBeforeUnmount(() => {
    unmounted = true
    document.removeEventListener('visibilitychange', handleVisibilityChange)
    stopOverviewPoll()
    sequence += 1
    // Marks that wait for their request are stored before the page goes.
    void reviewMarks.value?.flush()
})

function fail(err: unknown): void {
    if (err instanceof ElevationRequiredError) {
        elevationRequired.value = err.requirement
    } else {
        error.value = err instanceof Error ? err.message : 'The pull request could not be loaded.'
    }
}

// An elevation started from the notice changes which clients the caller can read, so the client list is read again.
function reload(): Promise<void> {
    clientsKey = ''
    return sync()
}

function reloadAfterAction(): void {
    reviewsRefreshKey.value += 1
    void sync()
}

watch(
    () => [route.query.provider, route.query.host, route.query.repository, route.query.number, route.query.clientId, route.query.scope, route.query.project].join('|'),
    () => {
        const next = `${identityKey.value}|${clientId.value ?? ''}`
        if (next !== selectionKey) {
            selectionKey = next
            actionMessage.value = null
            blockError.value = ''
            requestReviewMessage.value = ''
            requestReviewError.value = ''
        }
        void sync()
    },
    { immediate: true },
)

// The actions of the header apply to the selected client, with the coordinates that the client's review jobs record.
const prIdentity = computed<PullRequestIdentity | null>(() => {
    const value = overview.value
    return value
        ? {
            providerScopePath: value.providerScopePath,
            providerProjectKey: value.providerProjectKey,
            repositoryId: value.clientRepositoryId,
            pullRequestId: value.identity.number,
        }
        : null
})

// The Start and Stop buttons and the pause marker of the Pull Requests tab take a list item, so the view describes the
// pull request in the selected client as one.
const headerItem = computed<PullRequestHubItem | null>(() => {
    const value = overview.value
    if (!value) return null
    const role = clients.value.find((client) => client.clientId === value.clientId)?.role ?? null
    return {
        key: identityKey.value,
        provider: value.identity.provider,
        hostBaseUrl: value.identity.host,
        owner: value.owner ?? '',
        repositoryPath: value.repositoryPath,
        repositoryName: value.repositoryName ?? '',
        number: value.identity.number,
        title: value.title ?? '',
        // A pull request described by a review job has no known state; the server refuses a start when it is closed.
        state: value.state ?? 'open',
        author: value.author,
        createdAt: value.createdAt ?? '',
        updatedAt: value.updatedAt ?? '',
        closedAt: value.closedAt,
        sourceBranch: value.sourceBranch,
        targetBranch: value.targetBranch,
        headSha: value.headSha,
        webUrl: value.webUrl,
        buildStatus: value.buildStatus,
        reviewers: value.reviewers,
        votes: value.votes,
        clients: [{
            clientId: value.clientId,
            clientName: value.clientName,
            role,
            providerScopePath: value.providerScopePath,
            providerProjectKey: value.providerProjectKey,
            repositoryId: value.clientRepositoryId,
            latestReview: value.latestReview,
            automaticReviewsSuppressed: value.automaticReviewsSuppressed,
            hasActiveReview: value.hasActiveReview,
            hasRunningReview: value.hasRunningReview,
        }],
        // The PR view shows no area paths; the list reads them from the index.
        areaPaths: [],
        teams: [],
        latestReview: value.latestReview,
    }
})

// Block and unblock are reserved for client administrators; every reader of the client sees the badge.
const isBlocked = computed(() => overview.value?.blocked ?? false)
const blocking = ref(false)

const canManage = computed(() => clientId.value !== null && overview.value !== null && hasClientRole(clientId.value, RoleLevel.Administrator))

// A client viewer reads the review but starts none; the backend refuses those requests as well.
const canStartReviews = computed(() => clientId.value !== null && hasClientRole(clientId.value, RoleLevel.User))

async function toggleBlock() {
    if (!canManage.value || blocking.value || !clientId.value || !prIdentity.value) {
        return
    }
    // The client and the coordinates are read once, so a client selected while a request runs does not receive the
    // remaining requests of the operation.
    const client = clientId.value
    const coordinates = prIdentity.value
    blockError.value = ''
    blocking.value = true
    try {
        if (isBlocked.value) {
            // A block made outside the view can be stored under the coordinates of a review job, and the block store
            // compares coordinates exactly, so the view lifts every block under the coordinates the overview returns.
            const blocked = overview.value?.blockedCoordinates ?? []
            const targets = blocked.length > 0
                ? blocked.map((stored) => ({ ...stored, pullRequestId: coordinates.pullRequestId }))
                : [coordinates]
            for (const target of targets) {
                await unblockPr(client, target)
            }
        } else {
            await blockPr(client, coordinates)
        }
        await sync()
    } catch (err) {
        blockError.value = err instanceof Error ? err.message : 'Failed to update the block state.'
    } finally {
        blocking.value = false
    }
}

// Whether the pull request is waiting is the backend's answer, not a comparison made here, so this view and the
// browser extension offer the action on the same terms.
const pendingReview = computed(() => overview.value?.pendingReview ?? null)

const canRequestReview = computed(() => canStartReviews.value && !isBlocked.value)

const pendingReviewDescription = computed(() => {
    const pending = pendingReview.value
    if (!pending) {
        return ''
    }

    const reviewed = pending.reviewedRevisionKey
        ? `The files were last reviewed at revision ${pending.reviewedRevisionKey}.`
        : 'The files have not been reviewed yet.'
    const since = pending.detectedAt
        ? ` Waiting since ${new Date(pending.detectedAt).toLocaleString()}.`
        : ''

    return `${reviewed}${since} Comment threads are still being answered on every push.`
})

const requestingReview = ref(false)

/** What each named outcome means to the person who asked for the review. */
const requestReviewOutcomes: Record<SubmitReviewByCoordinatesOutcome, string> = {
    submitted: 'Review requested. It appears in the Reviews tab once it starts.',
    duplicateActiveJob: 'A review of this revision is already running.',
    notAuthorized: 'You do not have permission to request a review for this client.',
    pullRequestNotFound: 'The provider reports no such pull request.',
    revisionUnresolvable: 'The provider could not be asked which revision this pull request is at.',
    notSubmittable: 'This pull request cannot be reviewed right now.',
    submissionFailed: 'The pull request resolved, but queueing the review failed.',
}

async function requestReview() {
    if (!canRequestReview.value || requestingReview.value || !clientId.value || !prIdentity.value) {
        return
    }

    requestingReview.value = true
    requestReviewMessage.value = ''
    requestReviewError.value = ''
    try {
        const result = await submitReviewByCoordinates(clientId.value, prIdentity.value)
        requestReviewMessage.value = result.reason || requestReviewOutcomes[result.outcome]

        // Only a queued review changes what this page shows. Reloading after a refusal would replace the
        // explanation with an unchanged page.
        if (result.outcome === 'submitted') {
            reloadAfterAction()
        }
    } catch (err) {
        requestReviewError.value = err instanceof Error ? err.message : 'Failed to request a review.'
    } finally {
        requestingReview.value = false
    }
}

// The retained data and the findings of the reviews are stored under the coordinates of the review jobs, so the
// tabs that show them use the coordinates of the newest job of the selected client, and the coordinates of the index
// source when the client has no job.
const retainedIdentity = computed<RetainedPrIdentity | null>(() => {
    const value = overview.value
    if (!value) return null
    return {
        clientId: value.clientId,
        providerScopePath: value.reviewProviderScopePath ?? value.providerScopePath,
        repositoryId: value.reviewRepositoryId ?? value.clientRepositoryId,
        pullRequestId: value.identity.number,
    }
})

// A review stores its findings when it finishes, so the metadata is read again when the latest review changes its
// status, and not only when a new review is submitted.
const findingMetadata = usePrFindingMetadata(
    retainedIdentity,
    () => (activeTab.value === 'changes' || activeTab.value === 'conversation') && canViewCodeQuality.value,
    () => (overview.value?.latestReview?.submittedAt ? [overview.value.latestReview.submittedAt] : []),
    () => {
        const review = overview.value?.latestReview
        return review ? `${review.jobId}|${review.status}` : ''
    },
)

// The conversation is read once the Conversation or the Changes tab has been opened, because the Changes tab shows the
// file threads at their lines. A change of the state of the pull request, or a refresh, reads the overview as well, so
// the header and the description follow the provider.
const {
    conversation,
    state: conversationState,
    loading: conversationLoading,
    error: conversationError,
    refreshing,
    refreshMessage,
    refreshBlocked,
    load: loadConversation,
    refresh: refreshConversation,
} = usePullRequestConversation({
    target: () => (overview.value && identity.value ? { clientId: overview.value.clientId, identity: identity.value } : null),
    enabled: () => conversationOpened.value || changesOpened.value,
    onChanged: () => void refreshOverview(),
})

// The comments of the user are offered once the Conversation tab or the Changes tab has been opened. After a write, the
// view reads the conversation again, together with its state, so the poll keeps the stamp that includes the new comment.
// Both tabs show the conversation with the edits and deletions of the user that the provider does not list yet.
const comments = usePullRequestComments({
    target: () => (overview.value && identity.value ? { clientId: overview.value.clientId, identity: identity.value } : null),
    enabled: () => conversationOpened.value || changesOpened.value,
    conversation: () => conversation.value,
    onWritten: () => loadConversation(),
    review: { active: () => reviewDrafts.active.value, added: (draft) => reviewDrafts.added(draft) },
})

// The review of the user: comments that ProPR keeps as drafts until the user submits them together.
const reviewDrafts = usePullRequestReviewDrafts({
    target: () => (overview.value && identity.value ? { clientId: overview.value.clientId, identity: identity.value } : null),
    enabled: () => conversationOpened.value || changesOpened.value,
    onPosted: (posted) => comments.addPosted(posted),
    onRefused: (refusal) => comments.refused(refusal),
})

// The chat panel shows what became of the comments that the user added to this review, and the view shows the comments
// that the user added or posted in the chat panel.
watch(() => reviewDrafts.drafts.value.map((draft) => draft.id).join(), reportReviewDraftChange)
watch(chatCommentWrite, (write) => {
    const current = identity.value
    if (!write || !current || write.clientId !== overview.value?.clientId || !(conversationOpened.value || changesOpened.value)) return
    const shown = { provider: current.provider, hostBaseUrl: current.host, repositoryId: current.repository, number: current.number }
    if (!samePullRequest(write.pullRequest, shown)) return
    reviewDrafts.refresh()
    if (write.posted) void comments.addPosted([write.posted])
})

// The chat panel reads the pull request, the tab and, in the Changes tab, the file that stands alone in the diff pane or
// that holds the line composer, with the lines of the composer. Lines of the old side have no number in the new file.
const changesFile = ref<string | null>(null)
watch(() => {
    const shown = overview.value
    const current = identity.value
    if (!shown || !current) return null
    // The composer stays open in its file while the diff pane shows another one.
    const composed = activeTab.value === 'changes' ? comments.composer.value?.line ?? null : null
    const line = composed && (changesFile.value ?? composed.path) === composed.path ? composed : null
    const path = activeTab.value === 'changes' ? line?.path ?? changesFile.value : null
    return {
        clientId: shown.clientId,
        pullRequest: { provider: current.provider, hostBaseUrl: current.host, repositoryId: current.repository, number: current.number },
        repositoryPath: shown.repositoryPath,
        view: {
            tab: activeTab.value,
            path,
            startLine: line?.side === 'new' ? line.startLine ?? line.line : null,
            endLine: line?.side === 'new' ? line.line : null,
        },
    }
}, context => setChatPullRequestContext(context), { immediate: true })
onBeforeUnmount(() => setChatPullRequestContext(null))

// The commits are read once the view shows a pull request, because the Commits tab shows their number. Another pull
// request or client creates a new instance, so the commits of the previous one never stay on screen. A new head commit
// of the same pull request reads them again; the shown commits stay until the new list arrives.
const commits = shallowRef<UsePullRequestCommits | null>(null)
const commitsKey = computed(() => {
    const value = overview.value
    return value && identity.value ? `${value.clientId}|${identityKey.value}` : null
})
watch(
    commitsKey,
    (key) => {
        const value = overview.value
        if (!key || !value || !identity.value) {
            commits.value = null
            return
        }
        const instance = usePullRequestCommits({ clientId: value.clientId, identity: identity.value })
        commits.value = instance
        void instance.load()
    },
    { immediate: true },
)
// A new head of the same pull request reads the commits again, also when the earlier overview named no head. The first
// overview of a pull request creates the instance above, which reads the commits itself.
watch(
    [commitsKey, () => overview.value?.headSha ?? null],
    ([key, head], [previousKey, previousHead]) => {
        if (key && key === previousKey && head && head !== previousHead) void commits.value?.load()
    },
)
const commitCount = computed<Pick<ViewTab, 'count' | 'countTitle'>>(() => {
    const current = commits.value
    if (!current?.loaded.value || current.liveFailure.value || current.error.value) return {}
    const count = current.commits.value.length
    return current.truncated.value
        ? { count: `${count}+`, countTitle: `The pull request has more than ${count} commits.` }
        : { count: String(count), countTitle: count === 1 ? 'The pull request has 1 commit.' : `The pull request has ${count} commits.` }
})

// The running reads that change the head commit that the view shows, and the client and pull request that they read,
// or null.
let headReads: { key: string; run: Promise<void> } | null = null

// The changes are read once the Changes tab has been opened. Another pull request or client creates a new instance, so
// the files of the previous one never stay on screen. A new head commit of the same pull request does not, because the
// tab offers to load the new commits. The merge dialog waits for the first read, whose head commit it compares. The
// reviewed marks of the user belong to the same pull request and client, so they are created with the changes, and the
// marks of the previous instance that wait for their request are stored.
const changes = shallowRef<UsePullRequestChanges | null>(null)
const reviewMarks = shallowRef<UsePullRequestReviewMarks | null>(null)
watch(
    () => {
        const value = overview.value
        const coordinates = retainedIdentity.value
        if (!changesOpened.value || !value || !identity.value || !coordinates) return null
        return `${value.clientId}|${identityKey.value}|${coordinates.repositoryId}`
    },
    (key) => {
        const value = overview.value
        const coordinates = retainedIdentity.value
        void reviewMarks.value?.flush()
        changesFile.value = null
        if (!key || !value || !identity.value || !coordinates) {
            changes.value = null
            reviewMarks.value = null
            return
        }
        const instance = usePullRequestChanges({
            clientId: value.clientId,
            identity: identity.value,
            retainedIdentity: coordinates,
            conversation: () => comments.shownConversation.value,
            headSha: () => conversationState.value?.headSha ?? null,
            lastMarkedHeadSha: () => marks.lastMarkedHeadSha.value,
        })
        const marks = usePullRequestReviewMarks({
            clientId: value.clientId,
            identity: identity.value,
            shownHead: () => (instance.source.value === 'retained' ? null : instance.revision.value?.headSha ?? null),
        })
        changes.value = instance
        reviewMarks.value = marks
        trackHeadRead(instance.load())
    },
    { immediate: true },
)

// A review that completes while the Changes tab is open gives the comparison with the last ProPR review a newer head
// commit, which the Changes tab reads.
watch(
    () => {
        const review = overview.value?.latestReview
        return review?.status === 'completed' ? `${review.clientId}|${review.jobId}` : ''
    },
    (key, previous) => {
        if (key && key !== previous) void changes.value?.refreshLastReview()
    },
)

// Whether a reviewed mark still applies depends on the head commit of the shown files, so the marks are read again for
// each new head: after the first read of the live files, after the new commits, and after a return from the retained
// data.
watch(
    () => {
        const current = changes.value
        return current && current.source.value !== 'retained' ? current.revision.value?.headSha ?? null : null
    },
    (head, previous) => {
        if (head && head !== previous) void reviewMarks.value?.load()
    },
)

// The changes since the last review of the user follow the newest head commit at which the user marked files.
watch(
    () => reviewMarks.value?.lastMarkedHeadSha.value ?? null,
    (head, previous) => {
        const current = changes.value
        if (head && previous && head !== previous && current?.shownComparison.value.kind === 'myReview') {
            void current.setComparison({ kind: 'myReview' })
        }
    },
)

// Refresh reads the pull request and its conversation from the provider again. While the Changes tab shows the retained
// data because ProPR could not read the changes, Refresh also reads the changes again, so the tab returns to the live
// data once the provider answers. With live files, Refresh reads the reviewed marks again, which the user may have
// changed in another window.
async function refresh(): Promise<void> {
    void actions.loadAccess(true)
    await refreshConversation()
    void commits.value?.load()
    const current = changes.value
    if (current?.source.value === 'retained') await current.load()
    else if (current?.source.value) await reviewMarks.value?.load()
}

// The head commit of the live files that the Changes tab loaded, or null before a read of live files.
function shownChangesHead(): string | null {
    const current = changes.value
    return current && current.source.value && current.source.value !== 'retained' ? current.revision.value?.headSha ?? null : null
}

// The votes of the user and the readiness of the pull request in the header. A vote carries the head commit of the files
// that the Changes tab shows, so the user votes on the commits that the user saw; without live files it carries the head
// of the readiness. After a vote, the view reads the overview again, whose reviewers the vote changed, and the
// conversation, in which the providers list a vote as an activity entry or a review.
const actions = usePullRequestActions({
    target: () => (overview.value && identity.value ? { clientId: overview.value.clientId, identity: identity.value } : null),
    shownHead: shownChangesHead,
    onChanged: () => reloadAfterVote(),
    // The vote, the merge and the actions of the "More actions" menu exclude each other: no vote starts while a merge or
    // another action runs, and the merge button and the menu wait for a vote.
    actionRunning: () => merge.merging.value || !!stateActions.running.value,
})

async function reloadAfterVote(): Promise<void> {
    const reads: Promise<void>[] = [refreshOverview()]
    if (conversationOpened.value || changesOpened.value) reads.push(loadConversation())
    await Promise.all(reads)
}

// The merge of the pull request from the header. A merge carries the head commit of the readiness that the merge dialog
// read when it opened, and the dialog offers the merge only while the view shows the same head commit: the head of the
// live files of the Changes tab, or the head of the overview before the tab loaded live files. After a merge, the view
// reads the overview again for the new state, the review list and the conversation, in which the providers list the
// merge. The linked work items of the overview decide whether an Azure DevOps completion offers to complete them. When
// the user opens the dialog while the view reads the overview from the provider or loads new commits into the Changes
// tab, the dialog compares the head commits after these reads.
const merge = usePullRequestMerge({
    actions,
    target: () => (overview.value && identity.value ? { clientId: overview.value.clientId, identity: identity.value } : null),
    linkedWorkItems: () => (overview.value?.linkedItems.length ?? 0) > 0,
    shownHead: () => shownChangesHead() ?? overview.value?.headSha ?? null,
    shownHeadRead: () => (headReads && headReads.key === shownKey() ? headReads.run : null),
    onChanged: () => reloadAfterStateChange(),
    onCompleted: () => reloadAfterCompletion(),
    stateChanging: () => !!stateActions.running.value,
})

async function reloadAfterStateChange(): Promise<void> {
    reviewsRefreshKey.value += 1
    await reloadAfterVote()
}

// The close, the reopening, the publishing and the conversion to a draft of the "More actions" menu. After an action, the
// view reads the overview, the review list and the conversation again, as after a merge. No action starts while a vote or
// a merge runs, and the vote control and the merge wait for a running action.
const stateActions = usePullRequestStateActions({
    actions,
    target: () => (overview.value && identity.value ? { clientId: overview.value.clientId, identity: identity.value } : null),
    onChanged: () => reloadAfterStateChange(),
})

const STATE_ACTION_ICONS: Record<string, string> = {
    close: 'fi fi-rr-cross-circle',
    reopen: 'fi fi-rr-rotate-left',
    ready: 'fi fi-rr-paper-plane',
    draft: 'fi fi-rr-pencil',
}
/** The note of the menu that gives the message of the license, which describes each disabled action without the license. */

// A queued completion that Azure DevOps completed. The overview in the temporary copy can still show the open pull
// request, so the view makes ProPR read it from the provider, and the header shows the merge on every tab.
async function reloadAfterCompletion(): Promise<void> {
    reviewsRefreshKey.value += 1
    await refreshOverviewFromProvider()
    if (conversationOpened.value || changesOpened.value) await loadConversation()
}

// The client and the pull request of the overview on screen, or null without an overview.
function shownKey(): string | null {
    return overview.value && identity.value ? `${overview.value.clientId}|${keyOf(identity.value)}` : null
}

// Adds a read that changes the head commit that the view shows to the running reads, which the merge dialog waits for.
function trackHeadRead(read: Promise<unknown>): void {
    const key = shownKey()
    if (!key) return
    const earlier = headReads?.key === key ? headReads.run : null
    const run: Promise<void> = Promise.all([earlier, read.catch(() => undefined)]).then(() => {
        if (headReads?.run === run) headReads = null
    })
    headReads = { key, run }
}

// Makes ProPR read the overview from the provider and reads the overview afterwards.
function refreshOverviewFromProvider(): Promise<void> {
    const read = readOverviewFromProvider()
    trackHeadRead(read)
    return read
}

// ProPR accepts one refresh per pull request and client every 10 seconds, so a refused refresh is repeated once after
// the wait. A failed refresh leaves the overview that ProPR holds.
async function readOverviewFromProvider(): Promise<void> {
    const shown = overview.value
    const current = identity.value
    const key = shownKey()
    if (!shown || !current || !key) return
    const stillShown = () => !unmounted && shownKey() === key
    try {
        const result = await refreshPullRequestView(shown.clientId, current)
        if (result && !result.refreshed) {
            await pause(Math.min(result.retryAfterSeconds, 10) * 1000)
            if (!stillShown()) return
            await refreshPullRequestView(shown.clientId, current)
        }
    } catch {
        // The overview read below shows what ProPR holds.
    }
    if (stillShown()) await refreshOverview()
}

// A vote or a merge on an earlier head commit offers to load the new commits. The Changes tab opens with them, so the
// user can check them before voting or merging again, and the access is read again for the new head. The overview is
// read from the provider, so the header and the next opening of the merge dialog show the new head commit. The merge
// dialog closes and keeps its choices for the next opening.
function loadNewCommits(): void {
    actions.clearNotice()
    actions.closeText()
    merge.close()
    const current = changes.value
    selectTab('changes')
    if (current) trackHeadRead(current.loadNewCommits())
    void actions.loadAccess(true)
    void refreshOverviewFromProvider()
}

// Images in comments are loaded from the provider with the access of the user. An address without a host belongs to
// the provider: GitLab stores uploads below the project, Forgejo stores attachments below the host.
const imageBase = computed<CommentImageBase | null>(() => {
    const value = overview.value
    if (!value) return null
    const host = value.identity.host.replace(/\/+$/, '')
    return value.identity.provider === 'gitLab' ? { host, project: `${host}/${value.identity.repository}` } : { host }
})

// The location of a thread opens its file in the Changes tab and scrolls to its line. A focus request applies to the
// pull request and the client in which the thread was located. Another selection clears it, so the Changes tab of the
// new selection does not open a file of the previous one.
const changesFocus = ref<BrowserFocus | null>(null)
let focusRequests = 0
function locate(thread: DisplayThread): void {
    if (!thread.filePath) return
    focusRequests += 1
    changesFocus.value = { path: thread.filePath, line: thread.line ?? null, request: focusRequests }
    selectTab('changes')
}
watch(() => `${identityKey.value}|${clientId.value ?? ''}`, () => {
    changesFocus.value = null
})

// A pull request that was opened after the last refresh of the pull request list is unknown to ProPR. The offer below
// the notice refreshes the list of the client in the link, or of every client without one, waits until no client
// reports a running refresh, and loads the view again. ProPR refuses a refresh of a client that was refreshed less
// than 30 seconds ago and starts none for it, so the view then shows the time when a refresh is possible again. A
// notice that the list does not contain the pull request requires a refresh that ProPR started and finished.
const LIST_REFRESH_INTERVAL_MS = 3_000
const LIST_REFRESH_MAX_READS = 40
const listRefreshing = ref(false)
const listRefreshMessage = ref('')

function pause(milliseconds: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, milliseconds))
}

function secondsUntil(time: string): string {
    const seconds = Math.max(1, Math.ceil((new Date(time).getTime() - Date.now()) / 1000))
    return seconds === 1 ? '1 second' : `${seconds} seconds`
}

async function refreshListAndReload(): Promise<void> {
    if (listRefreshing.value) return
    const client = clientId.value ?? legacy.value?.clientId ?? null
    listRefreshing.value = true
    listRefreshMessage.value = ''
    try {
        const results = await refreshPullRequests(client)
        const refused = results.filter((result) => !result.forced && result.retryAt)
        let clients: PullRequestHubClientStatus[] = []
        let running = true
        for (let read = 0; read < LIST_REFRESH_MAX_READS && running; read += 1) {
            await pause(LIST_REFRESH_INTERVAL_MS)
            if (unmounted) return
            clients = (await listPullRequests({ clientId: client, limit: 1 })).clients
            running = clients.some((status) => status.refreshing)
        }
        if (unmounted) return
        await reload()
        if (!notFound.value) return
        if (running) {
            listRefreshMessage.value = 'ProPR is still refreshing the pull request list. Reload this page when the refresh has finished.'
        } else if (refused.length > 0) {
            const latest = refused.map((result) => result.retryAt!).reduce((left, right) => (new Date(left) > new Date(right) ? left : right))
            const names = refused.map((result) => clients.find((status) => status.clientId === result.clientId)?.clientName || result.clientId)
            listRefreshMessage.value = refused.length === results.length
                ? `ProPR refreshed the pull request list a moment ago and started no new refresh. Refresh the list again in ${secondsUntil(latest)}.`
                : `The refreshed pull request list does not contain this pull request. ProPR refreshed the list of ${names.join(', ')} a moment ago `
                  + `and started no new refresh for ${refused.length === 1 ? 'it' : 'them'}. Refresh the list again in ${secondsUntil(latest)}.`
        } else {
            listRefreshMessage.value = 'The refreshed pull request list does not contain this pull request either.'
        }
    } catch (err) {
        if (!unmounted) listRefreshMessage.value = err instanceof Error && err.message ? err.message : 'The pull request list could not be refreshed.'
    } finally {
        listRefreshing.value = false
    }
}

const buildShown = computed(() => {
    const readiness = actions.access.value?.readiness
    // After a failed read the readiness line shows the failure, so the build of the list stands again.
    if (actions.error.value) return overview.value?.source === 'index' && overview.value.buildStatus !== 'none'
    return overview.value?.source === 'index' && overview.value.buildStatus !== 'none'
        && !readiness?.checksState && !readiness?.blockers.some((blocker) => blocker.kind === 'checks')
})
const votesShown = computed(() => overview.value?.source === 'index' && overview.value.votes !== 'none')
</script>

<style scoped>
.pr-review-page {
    display: flex;
    flex-direction: column;
    height: 100%;
    min-height: 0;
    max-width: none;
    overflow: hidden;
    padding: 0.6rem 1rem;
}
.pr-tab-panel {
    flex: 1;
    min-height: 0;
    overflow: auto;
    overscroll-behavior: contain;
}
.pr-changes-panel {
    overflow: hidden;
}
/* The diff of a commit fills the panel as the Changes tab does; the list of commits scrolls with the panel. */
.pr-commit-panel {
    overflow: hidden;
}
.pr-number {
    font-size: 0.8rem;
    color: var(--color-text-muted);
}
.pr-title-row h2 {
    margin: 0;
    font-size: 1.05rem;
    white-space: nowrap;
}
.back-link {
    display: inline-flex;
    align-items: center;
    margin: 0;
    color: var(--color-text-muted);
    text-decoration: none;
    font-size: 0.8rem;
    white-space: nowrap;
}
.back-link:hover {
    text-decoration: underline;
}
.pr-actions-menu {
    margin-left: auto;
}

/* The notes of the entries wrap at 22rem. On a narrow window the menu is at most the width of the window less 2rem. */
.pr-actions-menu :deep(.overflow-menu-list) {
    width: max-content;
    max-width: min(22rem, calc(100vw - 2rem));
}

.pr-menu-note {
    margin: 0 0 0.25rem;
    padding: 0 0.6rem 0 2rem;
    font-size: 0.75rem;
    line-height: 1.4;
    color: var(--color-text-muted);
    white-space: normal;
}

/* The reason of a disabled entry is dimmed with its entry. */
.pr-menu-note--refused {
    opacity: 0.75;
}

.pr-menu-separator {
    margin: 0.2rem 0;
    border: 0;
    border-top: 1px solid var(--color-border);
}

.header-stack {
    flex: 0 0 auto;
    margin-bottom: 0.5rem;
}

.header-row {
    display: flex;
    align-items: center;
    gap: 0.5rem 1rem;
    flex-wrap: wrap;
}

/* The refresh button shows an icon; its title and accessible name state the action. */
.header-icon-button {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    padding: 0.3rem 0.45rem;
    line-height: 1;
}

.header-icon-spin {
    animation: header-icon-spin 1s linear infinite;
}

@keyframes header-icon-spin {
    to {
        transform: rotate(360deg);
    }
}

.block-error {
    margin: 0.5rem 0 0;
}

.pr-title-row {
    display: flex;
    align-items: center;
    gap: 0.6rem;
    flex-wrap: nowrap;
}

/* The notice takes one line. When the label and the action do not fit beside each other, the action wraps to a second
 * line, so a narrow viewport does not clip it. */
.pending-review {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.5rem;
    margin-top: 0.4rem;
    padding: 0.25rem 0.35rem 0.25rem 0.6rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: var(--color-accent-soft);
    font-size: 0.8rem;
}

.pending-review__icon {
    flex: 0 0 auto;
    color: var(--color-accent);
}

.pending-review__label {
    flex: 0 0 auto;
    font-weight: 600;
    white-space: nowrap;
}

.pending-review__detail {
    flex: 1 1 0;
    min-width: 0;
    overflow: hidden;
    color: var(--color-text-muted);
    text-overflow: ellipsis;
    white-space: nowrap;
}

.pending-review__action {
    display: inline-flex;
    align-items: center;
    gap: 0.4rem;
    font: inherit;
    flex: 0 0 auto;
    margin-left: auto;
    font-size: 0.78rem;
    font-weight: 600;
    padding: 0.2rem 0.65rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: var(--color-surface);
    color: var(--color-text);
    cursor: pointer;
    white-space: nowrap;
}

.pending-review__action:hover:not(:disabled) {
    border-color: var(--color-accent);
}

.pending-review__action:disabled {
    opacity: 0.55;
    cursor: not-allowed;
}

.pending-review__result {
    margin: 0.5rem 0 0;
    font-size: 0.82rem;
    color: var(--color-text-muted);
}

.blocked-badge {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.72rem;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.03em;
    color: var(--color-danger);
    background: var(--color-danger-soft, rgba(239, 68, 68, 0.12));
    border: 1px solid rgba(239, 68, 68, 0.4);
    padding: 0.15rem 0.5rem;
    border-radius: var(--radius-xs);
}

.blocked-badge i {
    font-size: 0.7rem;
}

.tab-btn {
    border: 1px solid var(--color-border);
    background: transparent;
    color: inherit;
    padding: 0.5rem 0.75rem;
    border-radius: 0.375rem;
    cursor: pointer;
}

.tab-active {
    background: rgba(124, 124, 255, 0.12);
    border-color: rgba(124, 124, 255, 0.45);
}

.pr-tabs {
    display: flex;
    gap: 0.3rem;
    min-width: 0;
    overflow-x: auto;
    margin: 0.5rem 0 0;
    padding: 2px;
}
@media (max-width: 700px) {
    .pr-review-page {
        padding: 0.4rem;
    }
    .header-row {
        gap: 0.35rem 0.6rem;
    }
    /* The title shrinks with an ellipsis, so the back link, the title and the actions share the first line. */
    .pr-title-row {
        flex: 1 1 0;
        flex-wrap: nowrap;
    }
    /* The label wraps, and the detail takes a line of its own below it. */
    .pending-review__label {
        flex: 1 1 auto;
        white-space: normal;
    }
    .pending-review__detail {
        flex-basis: 100%;
    }
}

.pr-tab-btn {
    flex: 0 0 auto;
    margin: 0;
    white-space: nowrap;
    padding: 0.35rem 0.9rem;
    font-size: 0.85rem;
    font-weight: 600;
}
.pr-tab-count {
    margin-left: 0.4rem;
    padding: 0 0.4rem;
    border-radius: var(--radius-pill);
    background: var(--color-accent-soft);
    color: var(--color-text-muted);
    font-size: 0.75rem;
    font-variant-numeric: tabular-nums;
}

/* The title row takes the width that the back link and the controls leave, and a longer title ends with an ellipsis.
 * The title row keeps at least 12rem for the number and the badges; on a narrower window the controls move below the
 * title. */
.pr-title-row {
    flex: 1 1 0;
    min-width: 12rem;
}

.pr-title-row > :not(.pr-title) {
    flex-shrink: 0;
}

.pr-title-row h2.pr-title {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
}

.state-badge {
    display: inline-flex;
    align-items: center;
    padding: 0.1rem 0.5rem;
    border-radius: var(--radius-pill);
    font-size: 0.72rem;
    font-weight: 600;
    background: var(--color-surface-raised);
    color: var(--color-text-muted);
}

.state-open {
    background: rgba(34, 197, 94, 0.15);
    color: var(--color-success);
}

.state-draft {
    background: rgba(148, 163, 184, 0.15);
}

.state-merged {
    background: rgba(139, 92, 246, 0.15);
    color: var(--color-outcome-dismissed);
}

.state-closed {
    background: var(--color-danger-soft, rgba(239, 68, 68, 0.12));
    color: var(--color-danger);
}

/* On a narrow window the controls wrap into further rows, so the More actions button and its menu stay in the window. */
.header-actions {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: 0.5rem;
    margin-left: auto;
}

.header-actions .pr-actions-menu {
    margin-left: 0;
}

/* The client select stands compact at the right end of the second row. */
.client-select {
    width: auto;
    max-width: 12rem;
    min-height: 0;
    margin: 0;
    font: inherit;
    font-size: 0.78rem;
    padding: 0.15rem 1.4rem 0.15rem 0.4rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    background: var(--color-surface);
    color: var(--color-text);
}

.pr-meta-row {
    display: flex;
    align-items: center;
    gap: 0.4rem 0.5rem;
    flex-wrap: wrap;
    margin-top: 0.3rem;
    font-size: 0.8rem;
    color: var(--color-text-muted);
}

.pr-origin {
    display: inline-flex;
    flex: 0 1 auto;
    align-items: baseline;
    gap: 0.6rem;
    min-width: 0;
    margin-right: 0.25rem;
    white-space: nowrap;
}

.pr-repo {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
}

/* A long branch name ends with an ellipsis, and its title holds the full names. */
.pr-branches {
    min-width: 0;
    max-width: 32rem;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.pr-branches code {
    font-size: 0.78rem;
}

.pr-author {
    flex: 0 1 auto;
    min-width: 0;
    max-width: 14rem;
    overflow: hidden;
    text-overflow: ellipsis;
}

.pr-chip {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.1rem 0.5rem;
    border-radius: var(--radius-pill);
    background: var(--color-muted-soft);
    font-size: 0.76rem;
}

.pr-meta-end {
    display: inline-flex;
    align-items: center;
    gap: 0.5rem;
    margin-left: auto;
}

.pr-provider-link {
    display: inline-flex;
    align-items: center;
    padding: 0.2rem 0.3rem;
    border-radius: var(--radius-xs);
    color: var(--color-text-muted);
    text-decoration: none;
}

.pr-provider-link:hover,
.pr-provider-link:focus-visible {
    color: var(--color-accent);
}

.build-succeeded {
    color: var(--color-success);
}

.build-failed {
    color: var(--color-danger);
}

.build-pending {
    color: var(--color-warning);
}

.pr-source-note {
    flex-basis: 100%;
}

.pr-not-found {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 0.6rem;
}

.pr-not-found p {
    margin: 0;
}

.pr-not-found-hint {
    max-width: 42rem;
    font-size: 0.85rem;
    color: var(--color-text-muted);
}

.action-message {
    margin: 0.5rem 0 0;
    font-size: 0.82rem;
    color: var(--color-text-muted);
}

.empty-state,
.loading {
    color: var(--color-text-muted);
}

.error {
    color: var(--color-danger, var(--color-danger));
}
</style>
