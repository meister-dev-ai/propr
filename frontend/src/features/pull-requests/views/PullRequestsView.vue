<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <PageWithSidebar>
        <template #sidebar>
            <AppNavDrawer>
                <div class="sidebar-nav">
                    <div class="sidebar-nav-group">
                        <h4>Clients</h4>
                        <button
                            type="button"
                            class="sidebar-nav-link"
                            :class="{ active: !clientId }"
                            data-testid="pull-requests-client-all"
                            @click="selectClient(null)"
                        >
                            <i class="fi fi-rr-apps"></i> All clients
                        </button>
                        <button
                            v-for="status in clientStatuses"
                            :key="status.clientId"
                            type="button"
                            class="sidebar-nav-link client-link"
                            :class="{ active: clientId === status.clientId }"
                            data-testid="pull-requests-client"
                            @click="selectClient(status.clientId)"
                        >
                            <i class="fi fi-rr-users"></i>
                            <span class="client-link-text">
                                <span class="client-link-name">{{ status.clientName }}</span>
                                <span class="client-link-meta">
                                    {{ status.repositories }} {{ status.repositories === 1 ? 'repository' : 'repositories' }}
                                    <template v-if="status.failures.length > 0"> · <span class="client-link-failure">{{ status.failureCount === 1 ? '1 failure' : `${status.failureCount} failures` }}</span></template>
                                </span>
                            </span>
                        </button>
                    </div>
                </div>
            </AppNavDrawer>
        </template>

        <AppTopBar class="view-header">
            <h2 ref="viewTitle" class="view-title" tabindex="-1">Pull Requests</h2>
            <span class="refresh-state" data-testid="pull-requests-refresh-state">{{ refreshStateText }}</span>
            <button
                type="button"
                class="btn-primary"
                data-testid="pull-requests-refresh"
                :disabled="forcing"
                title="Read the pull requests from the source control hosts now"
                @click="forceRefresh"
            >
                <i class="fi fi-rr-refresh"></i>
                {{ forcing ? 'Refreshing…' : 'Refresh' }}
            </button>
        </AppTopBar>

        <div class="pr-filter-row" data-testid="pull-requests-filters">
            <PullRequestFilterSetMenu
                :sets="filterSets.sets.value"
                :selected="selectedSet"
                :changed="setChanged"
                :busy="filterSets.busy.value"
                :error="filterSets.error.value"
                :create="createSet"
                :rename="renameSet"
                :overwrite="overwriteSet"
                :remove="removeSet"
                @open="openSetMenu"
                @apply="applySet"
                @deselect="selectedSetId = null"
            />
            <input
                v-model="search"
                class="pr-search"
                type="search"
                placeholder="Search title, branch, author or #number"
                aria-label="Search pull requests"
                data-testid="pull-requests-search"
            />
            <div class="state-toggles" role="group" aria-label="State">
                <button
                    v-for="state in STATES"
                    :key="state"
                    type="button"
                    class="state-toggle"
                    :class="{ active: states.includes(state) }"
                    :aria-pressed="states.includes(state)"
                    :data-testid="`pull-requests-state-${state}`"
                    @click="toggleState(state)"
                >
                    {{ stateLabel(state) }}
                </button>
            </div>
            <PullRequestMultiFilter v-model="repositories" label="Repository" :options="repositoryOptions" test-id="pull-requests-repository" />
            <PullRequestMultiFilter v-model="authors" label="Author" :options="authorOptions" test-id="pull-requests-author" />
            <!-- The filters that a list needs less often stand in a menu. Each active one shows as a chip that removes it. -->
            <FilterPanelMenu label="More filters" test-id="pull-requests-more-filters" :chips="moreFilterChips" @remove="removeMoreFilter">
                <label class="pr-filter">Provider
                    <select v-model="provider" aria-label="Filter by provider" data-testid="pull-requests-provider">
                        <option value="">All</option>
                        <option v-for="option in PROVIDERS" :key="option" :value="option">{{ providerLabel(option) }}</option>
                    </select>
                </label>
                <label class="pr-filter">Organization
                    <select v-model="owner" aria-label="Filter by organization" data-testid="pull-requests-owner">
                        <option value="">All</option>
                        <option v-for="option in ownerOptions" :key="option" :value="option">{{ option }}</option>
                    </select>
                </label>
                <label class="pr-filter">Votes
                    <select v-model="vote" aria-label="Filter by votes" data-testid="pull-requests-votes">
                        <option value="">All</option>
                        <option v-for="option in VOTE_SUMMARIES" :key="option" :value="option">{{ voteSummaryLabel(option) }}</option>
                    </select>
                </label>
                <!-- Only Azure DevOps pull requests have area paths and teams, so the filters appear when the list offers one. -->
                <label v-if="areaPathOptions.length > 0" class="pr-filter">Area path
                    <select v-model="areaPath" aria-label="Filter by area path" data-testid="pull-requests-area-path">
                        <option value="">All</option>
                        <option v-for="option in areaPathOptions" :key="option" :value="option">{{ option }}</option>
                    </select>
                </label>
                <label v-if="teamOptions.length > 0" class="pr-filter">Team
                    <select v-model="team" aria-label="Filter by team" data-testid="pull-requests-team">
                        <option value="">All</option>
                        <option v-for="option in teamOptions" :key="option.id" :value="option.id">{{ option.label }}</option>
                    </select>
                </label>
                <p v-if="areaPathOptions.length === 0 && teamOptions.length === 0" class="pr-filter-note">
                    The area path and team filters appear when the list contains Azure DevOps pull requests.
                </p>
            </FilterPanelMenu>
            <button v-if="hasFilters" type="button" class="link-button" data-testid="pull-requests-clear-filters" @click="clearFilters">
                Clear filters
            </button>
        </div>

        <p v-if="notice" class="pr-notice" data-testid="pull-requests-notice">{{ notice }}</p>
        <p v-if="unavailableSetNotice" class="pr-notice" data-testid="pull-requests-filter-set-notice">{{ unavailableSetNotice }}</p>
        <div v-for="status in failingClients" :key="status.clientId" class="pr-failure" data-testid="pull-requests-failure">
            <strong>{{ status.clientName }}:</strong>
            <span v-for="failure in status.failures" :key="failure" class="pr-failure-line">{{ failure }}</span>
        </div>

        <LoadingState v-if="loading && !loaded">Loading pull requests…</LoadingState>
        <ErrorState v-else-if="error" data-testid="pull-requests-error">{{ error }}</ErrorState>
        <EmptyState v-else-if="items.length === 0 && withoutSelection.length > 0" data-testid="pull-requests-no-selection">
            <strong class="empty-title">No repositories selected</strong>
            <span class="empty-description">
                The pull request list shows only the repositories that a client administrator selects in the settings of the
                client's SCM provider connection, on the Pull Request List page of the connection.
            </span>
            <span v-for="status in withoutSelection" :key="status.clientId" class="empty-description empty-link-line">
                <RouterLink
                    v-if="hasClientRole(status.clientId, RoleLevel.Administrator)"
                    :to="`/clients/${status.clientId}/providers`"
                    data-testid="pull-requests-selection-link"
                >Select the repositories of {{ status.clientName }}</RouterLink>
                <template v-else>{{ status.clientName }}: ask a client administrator to select repositories.</template>
            </span>
        </EmptyState>
        <EmptyState v-else-if="items.length === 0" data-testid="pull-requests-empty">
            <strong class="empty-title">{{ emptyTitle }}</strong>
            <span class="empty-description">{{ emptyDescription }}</span>
        </EmptyState>
        <template v-else>
            <PullRequestBatchToolbar v-if="batch.selected.value.length > 0" :batch="batch" />
            <div class="pr-table-frame">
                <table class="pr-table" data-testid="pull-requests-table">
                    <thead>
                        <tr>
                            <th v-if="actionsLicensed" scope="col" class="pr-select">
                                <input
                                    v-if="batch.checkable.value.length > 0"
                                    ref="selectAll"
                                    type="checkbox"
                                    :checked="batch.allSelected.value"
                                    :indeterminate="batch.someSelected.value"
                                    aria-label="Select all visible open pull requests and drafts that you can change"
                                    title="Select all visible open pull requests and drafts that you can change"
                                    data-testid="pull-requests-select-all"
                                    @change="batch.toggleAll()"
                                />
                            </th>
                            <th scope="col">Pull request</th>
                            <th scope="col">Author</th>
                            <th scope="col">Status</th>
                            <th scope="col">Updated</th>
                            <th scope="col" class="pr-actions"><span class="visually-hidden">Actions</span></th>
                        </tr>
                    </thead>
                    <tbody>
                        <template v-for="item in items" :key="item.key">
                            <tr
                                data-testid="pull-request-row"
                                :class="{ 'has-message': rowMessages.messageOf(item.key), 'pr-row-link': !!viewLink(item) }"
                                @click="openRow(item, $event)"
                            >
                                <td v-if="actionsLicensed" class="pr-select">
                                    <input
                                        v-if="batch.hasCheckbox(item)"
                                        type="checkbox"
                                        :checked="batch.isSelected(item.key)"
                                        :aria-label="`Select pull request #${item.number} in ${item.repositoryPath}`"
                                        data-testid="pull-request-select"
                                        @change="batch.toggle(item.key)"
                                    />
                                </td>
                                <td class="pr-main">
                                    <div class="pr-title-line">
                                        <span class="state-badge" :class="`state-${item.state}`">{{ stateLabel(item.state) }}</span>
                                        <span class="pr-number">#{{ item.number }}</span>
                                        <RouterLink
                                            v-if="viewLink(item)"
                                            :to="viewLink(item)!"
                                            class="pr-title"
                                            :title="item.title"
                                            data-testid="pull-request-title"
                                        >{{ item.title }}</RouterLink>
                                        <a
                                            v-else-if="item.webUrl"
                                            :href="item.webUrl"
                                            target="_blank"
                                            rel="noopener noreferrer"
                                            class="pr-title"
                                            :title="item.title"
                                            data-testid="pull-request-title"
                                        >{{ item.title }}</a>
                                        <span v-else class="pr-title" :title="item.title" data-testid="pull-request-title">{{ item.title }}</span>
                                    </div>
                                    <div class="pr-meta" :title="metaTitle(item)">
                                        <span class="pr-repo">{{ item.repositoryPath }}</span>
                                        <template v-if="item.sourceBranch && item.targetBranch">
                                            <span class="pr-separator" aria-hidden="true">·</span>
                                            <span class="pr-branch">{{ item.sourceBranch }}</span>
                                            <span class="pr-arrow">&rarr;</span>
                                            <span class="pr-branch">{{ item.targetBranch }}</span>
                                        </template>
                                        <template v-if="item.clients.length > 1">
                                            <span class="pr-separator" aria-hidden="true">·</span>
                                            <span
                                                class="pr-clients"
                                                :title="item.clients.map((client) => client.clientName).join(', ')"
                                                data-testid="pull-request-clients"
                                            >{{ item.clients.length }} clients</span>
                                        </template>
                                        <template v-else-if="!clientId && clientStatuses.length > 1">
                                            <span class="pr-separator" aria-hidden="true">·</span>
                                            <span class="pr-clients">{{ item.clients[0]?.clientName }}</span>
                                        </template>
                                    </div>
                                </td>
                                <td class="pr-author">
                                    <span class="pr-author-name" :title="item.author?.displayName">{{ item.author?.displayName ?? '—' }}</span>
                                </td>
                                <td class="pr-status">
                                    <div class="status-cell">
                                        <span
                                            class="status-icon"
                                            :class="`build-${item.buildStatus}`"
                                            :title="buildStatusLabel(item.buildStatus)"
                                            :aria-label="buildStatusLabel(item.buildStatus)"
                                            role="img"
                                            data-testid="pull-request-build"
                                        >
                                            <i :class="buildStatusIcon(item.buildStatus)"></i>
                                        </span>
                                        <span
                                            class="status-icon"
                                            :class="`votes-${item.votes}`"
                                            :title="`${voteSummaryLabel(item.votes)}\n${reviewersTitle(item.reviewers)}`"
                                            data-testid="pull-request-votes"
                                        ><i :class="voteSummaryIcon(item.votes)" aria-hidden="true"></i><span class="visually-hidden">{{ voteSummaryLabel(item.votes) }}</span></span>
                                        <RouterLink
                                            v-if="item.latestReview && canInspect(item.latestReview.clientId)"
                                            :to="{ name: 'job-protocol', params: { id: item.latestReview.jobId } }"
                                            class="status-icon review-status"
                                            :class="`review-${item.latestReview.status}`"
                                            :title="reviewTitle(item.latestReview)"
                                            data-testid="pull-request-review"
                                        ><i :class="jobStatusIcon(item.latestReview.status)" aria-hidden="true"></i><span class="visually-hidden">{{ jobStatusLabel(item.latestReview.status) }}</span></RouterLink>
                                        <span
                                            v-else-if="item.latestReview"
                                            class="status-icon review-status"
                                            :class="`review-${item.latestReview.status}`"
                                            :title="reviewTitle(item.latestReview)"
                                            data-testid="pull-request-review"
                                        ><i :class="jobStatusIcon(item.latestReview.status)" aria-hidden="true"></i><span class="visually-hidden">{{ jobStatusLabel(item.latestReview.status) }}</span></span>
                                        <span v-else class="status-icon muted" title="ProPR review: not reviewed" data-testid="pull-request-review">
                                            <i class="fi fi-rr-comment-slash" aria-hidden="true"></i><span class="visually-hidden">Not reviewed</span>
                                        </span>
                                        <PullRequestPausedMarker :item="item" compact />
                                    </div>
                                </td>
                                <td class="pr-updated" :title="new Date(item.updatedAt).toLocaleString()">{{ relativeTime(item.updatedAt, clock) }}</td>
                                <td class="pr-actions">
                                    <PullRequestRowActions
                                        :item="item"
                                        @changed="load()"
                                        @message="rowMessages.set(item.key, $event)"
                                    >
                                        <a
                                            v-if="item.webUrl"
                                            :href="item.webUrl"
                                            target="_blank"
                                            rel="noopener noreferrer"
                                            class="btn-ghost row-icon-link"
                                            :title="`Open in ${providerLabel(item.provider)}`"
                                            :aria-label="`Open pull request #${item.number} in ${providerLabel(item.provider)}`"
                                            data-testid="pull-request-provider-link"
                                        ><i class="fi fi-rr-arrow-up-right-from-square" aria-hidden="true"></i></a>
                                    </PullRequestRowActions>
                                </td>
                            </tr>
                            <!-- The message of a start or a stop spans the row below it, so the row keeps its height. -->
                            <tr v-if="rowMessages.messageOf(item.key)" class="pr-message-row" data-testid="pull-request-message-row">
                                <td :colspan="actionsLicensed ? 6 : 5">
                                    <p
                                        class="pr-message"
                                        :class="{ 'pr-message-error': rowMessages.messageOf(item.key)!.isError }"
                                        role="status"
                                        data-testid="pull-request-action-message"
                                    >{{ rowMessages.messageOf(item.key)!.text }}</p>
                                </td>
                            </tr>
                        </template>
                    </tbody>
                </table>
            </div>
            <p class="pr-count" data-testid="pull-requests-count">
                {{ items.length === total ? countLabel(total) : `Showing ${items.length} of ${countLabel(total)}` }}
            </p>
        </template>
        <PullRequestBatchDialog :batch="batch" :fallback-focus="batchFocusTarget" />
    </PageWithSidebar>
</template>

<script lang="ts" setup>
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import {
  onBeforeRouteLeave,
  onBeforeRouteUpdate,
  RouterLink,
  useRoute,
  useRouter,
  type RouteLocationNormalized,
  type RouteLocationRaw,
} from 'vue-router'
import { AppNavDrawer, AppTopBar, EmptyState, ErrorState, LoadingState, PageWithSidebar } from '@/components'
import FilterPanelMenu, { type FilterChip } from '@/components/FilterPanelMenu.vue'
import PullRequestBatchDialog from '@/features/pull-requests/components/PullRequestBatchDialog.vue'
import PullRequestBatchToolbar from '@/features/pull-requests/components/PullRequestBatchToolbar.vue'
import PullRequestFilterSetMenu from '@/features/pull-requests/components/PullRequestFilterSetMenu.vue'
import PullRequestMultiFilter from '@/features/pull-requests/components/PullRequestMultiFilter.vue'
import PullRequestPausedMarker from '@/features/pull-requests/components/PullRequestPausedMarker.vue'
import PullRequestRowActions from '@/features/pull-requests/components/PullRequestRowActions.vue'
import { usePullRequestRowMessages } from '@/features/pull-requests/usePullRequestRowMessages'
import { RoleLevel } from '@/composables/roles'
import { useSession } from '@/composables/useSession'
import {
  listPullRequests,
  refreshPullRequests,
  type CodeReviewState,
  type JobStatus,
  type PullRequestHubClientStatus,
  type PullRequestHubItem,
  type PullRequestHubList,
  type PullRequestHubRefresh,
  type PullRequestFilterSet,
  type PullRequestVoteSummary,
  type ScmProvider,
} from '@/services/pullRequestHubService'
import {
  buildStatusIcon,
  buildStatusLabel,
  providerLabel,
  PROVIDERS,
  pullRequestViewLink,
  relativeTime,
  reviewersTitle,
  stateLabel,
  STATES,
  VOTE_SUMMARIES,
  voteSummaryIcon,
  voteSummaryLabel,
} from '@/features/pull-requests/pullRequestFormat'
import {
  fromFilterSetFilters,
  pullRequestFilterQuery,
  readPullRequestFilters,
  sameFilters,
  sameFilterSetFilters,
  type PullRequestFilters,
} from '@/features/pull-requests/pullRequestFilterQuery'
import { usePullRequestBatch } from '@/features/pull-requests/usePullRequestBatch'
import { PULL_REQUEST_ACTIONS_CAPABILITY } from '@/features/pull-requests/pullRequestActionsLicense'
import { usePullRequestFilterSets } from '@/features/pull-requests/usePullRequestFilterSets'
import { REVIEW_POLL_INTERVAL_MS, RUNNING_REVIEW_STATUSES } from '@/features/pull-requests/reviewPolling'

// While a refresh runs, the list is read again every 3 seconds for the first 40 reads, and every 15 seconds after
// that until no client reports a running refresh.
const POLL_INTERVAL_MS = 3000
const MAX_POLLS = 40
const SLOW_POLL_INTERVAL_MS = 15_000
// While a row shows a queued, running or waiting review, the list is read again at REVIEW_POLL_INTERVAL_MS, so the
// review status, the Stop button and the pause marker follow the review without a reload of the page.
// Without a refresh and without a running review, the list is read again every 60 seconds while the page is visible,
// so a review that another user starts or restarts appears without a reload. A hidden page reads nothing and reads the
// list once it becomes visible again.
const IDLE_POLL_INTERVAL_MS = 60_000
const SEARCH_DELAY_MS = 300
// The relative times of the refresh state and of the rows are computed against a clock that advances at this
// interval, so a label such as "Updated just now" ages while the page stays open.
const CLOCK_INTERVAL_MS = 30_000

const { hasClientRole, getCapability } = useSession()
// Without a license for pull request actions, the list has no checkboxes and no batch actions. The list, its filters and
// the start and stop of reviews stay available.
const actionsCapability = computed(() => getCapability(PULL_REQUEST_ACTIONS_CAPABILITY))
const actionsLicensed = computed(() => actionsCapability.value?.isAvailable === true)
const route = useRoute()
const router = useRouter()

// The filters live in the query of the page, so the back link of the PR view and a reload restore the list as the
// user left it.
const initialFilters = readPullRequestFilters(route.query)
const clientId = ref<string | null>(initialFilters.clientId)
const search = ref(initialFilters.search)
const states = ref<CodeReviewState[]>(initialFilters.states)
const provider = ref<ScmProvider | ''>(initialFilters.provider)
const owner = ref(initialFilters.owner)
const repositories = ref(initialFilters.repositories)
const authors = ref(initialFilters.authors)
const vote = ref<PullRequestVoteSummary | ''>(initialFilters.vote)
const areaPath = ref(initialFilters.areaPath)
const team = ref(initialFilters.team)

// The applied filter set lives in the query as well, so a reload shows which set the filters came from and whether
// they changed since.
const filterSets = usePullRequestFilterSets()
const selectedSetId = ref<string | null>(setIdOf(route.query.set))

const list = ref<PullRequestHubList | null>(null)
const loading = ref(false)
const loaded = ref(false)
const error = ref<string | null>(null)
const forcing = ref(false)
const notice = ref<string | null>(null)

let requestSequence = 0
// The one pending read of the list. Scheduling a read replaces the pending one.
let pollTimer: ReturnType<typeof setTimeout> | null = null
let idlePollPending = false
let searchTimer: ReturnType<typeof setTimeout> | null = null
let clockTimer: ReturnType<typeof setInterval> | null = null
let polls = 0
const clock = ref(new Date())
// Set when the view is left. A list or refresh request that completes afterwards neither updates the view nor
// schedules another read.
let unmounted = false

const items = computed<PullRequestHubItem[]>(() => list.value?.items ?? [])
const rowMessages = usePullRequestRowMessages(items)
// The selected rows and the batch actions on them. After a batch the list is read again, and ProPR has already written
// the new states into the list.
const batch = usePullRequestBatch({
  items,
  hasUserRole: (id) => hasClientRole(id, RoleLevel.User),
  licensed: () => actionsLicensed.value,
  onFinished: () => void load(),
})
const viewTitle = ref<HTMLElement | null>(null)
const selectAll = ref<HTMLInputElement | null>(null)
// After a batch that changed every selected pull request, the toolbar is gone, and the focus moves from the closed
// dialog to the checkbox of the table header, or to the title of the view when the list has no selectable row. While
// the list is read again after the batch, the checkbox may still belong to the earlier list and disappear when the
// read returns, so the focus moves to the title of the view.
function batchFocusTarget(): HTMLElement | null {
  return !loading.value && selectAll.value?.isConnected && !selectAll.value.disabled ? selectAll.value : viewTitle.value
}
const total = computed(() => list.value?.total ?? 0)
const clientStatuses = ref<PullRequestHubClientStatus[]>([])
const facets = computed(() => list.value?.facets ?? { owners: [], repositories: [], authors: [], areaPaths: [], teams: [] })
// A selected organization, area path or team stays selected and listed when the choices for the selected states and
// provider no longer contain it, so the filter row still shows the filter that empties the list. The filters for
// repositories and authors list their selected values themselves.
const ownerOptions = computed(() => withSelected(facets.value.owners, owner.value))
const repositoryOptions = computed(() => facets.value.repositories.map((path) => ({ value: path, label: path })))
// Two authors can share a display name, so the label of such an author adds the login.
const authorOptions = computed(() => facets.value.authors.map((option) => ({
  value: option.login,
  label: facets.value.authors.filter((other) => other.displayName === option.displayName).length > 1
    ? `${option.displayName} (${option.login})`
    : option.displayName,
})))
const areaPathOptions = computed(() => withSelected(facets.value.areaPaths, areaPath.value))
// A team name can repeat across projects, so the label names the project when the choices span several projects. A
// selected team that the choices no longer contain shows its identifier.
const teamOptions = computed(() => {
  const projects = new Set(facets.value.teams.map((option) => option.project))
  const options = facets.value.teams.map((option) => ({
    id: option.id,
    label: projects.size > 1 ? `${option.name} (${option.project})` : option.name,
  }))
  return team.value && !options.some((option) => option.id === team.value) ? [...options, { id: team.value, label: team.value }] : options
})
const selectedSet = computed<PullRequestFilterSet | null>(() =>
  filterSets.sets.value.find((set) => set.id === selectedSetId.value) ?? null)
const setChanged = computed(() =>
  selectedSet.value !== null && !sameFilterSetFilters(currentFilters(), fromFilterSetFilters(selectedSet.value.filters)))
const unavailableSetNotice = computed(() => {
  const set = selectedSet.value
  if (!set || set.clientAvailable || !set.filters.clientId || clientId.value !== set.filters.clientId) return null
  return `The filter set ${set.name} names a client whose pull requests you can no longer list, so the list stays empty. ` +
    'Select another client and save the changes to the set.'
})
// The clients of the list for which no repository is selected for the pull request list. The list shows the hint to
// select repositories only when this holds for every listed client, so a list left empty by the filters or by
// repositories without pull requests keeps its usual message.
const withoutSelection = computed(() => {
  const statuses = list.value?.clients ?? []
  return statuses.length > 0 && statuses.every((status) => status.selectedRepositories === 0) ? statuses : []
})
const failingClients = computed(() => (list.value?.clients ?? []).filter((status) => status.failures.length > 0))
const refreshing = computed(() => (list.value?.clients ?? []).some((status) => status.refreshing))
// The active filters of the More filters menu, one chip each, so a filter hidden in the closed menu stays visible.
const moreFilterChips = computed<FilterChip[]>(() => {
  const chips: FilterChip[] = []
  if (provider.value) chips.push({ key: 'provider', label: `Provider: ${providerLabel(provider.value)}` })
  if (owner.value) chips.push({ key: 'owner', label: `Organization: ${owner.value}` })
  if (vote.value) chips.push({ key: 'vote', label: `Votes: ${voteSummaryLabel(vote.value)}` })
  if (areaPath.value) chips.push({ key: 'areaPath', label: `Area path: ${areaPath.value}` })
  if (team.value) {
    chips.push({ key: 'team', label: `Team: ${teamOptions.value.find((option) => option.id === team.value)?.label ?? team.value}` })
  }
  return chips
})
const hasFilters = computed(() =>
  search.value.trim().length > 0 || provider.value !== '' || owner.value !== '' || repositories.value.length > 0 ||
  authors.value.length > 0 || vote.value !== '' || areaPath.value !== '' || team.value !== '' || states.value.join() !== 'open,draft')

const refreshStateText = computed(() => {
  if (refreshing.value) return 'Reading pull requests…'
  const times = (list.value?.clients ?? []).map((status) => status.refreshedAt)
  if (times.length === 0) return ''
  if (times.some((time) => !time)) return 'Not read yet'
  const oldest = times.reduce((left, right) => (left! < right! ? left : right))
  return `Updated ${relativeTime(oldest, clock.value)}`
})

const emptyTitle = computed(() => (refreshing.value && total.value === 0 && !hasFilters.value ? 'Reading pull requests' : 'No pull requests'))
const emptyDescription = computed(() => {
  if (clientStatuses.value.length === 0 && loaded.value) {
    return 'You have no access to a client. A client administrator adds you to a client.'
  }
  if (refreshing.value && !hasFilters.value) {
    return 'ProPR reads the pull requests of your clients from the source control hosts. The list fills in a moment.'
  }
  return hasFilters.value ? 'No pull request matches the filters.' : 'The repositories of your clients have no pull requests in these states.'
})

function setIdOf(value: unknown): string | null {
  const raw = Array.isArray(value) ? value[0] : value
  return typeof raw === 'string' && raw.length > 0 ? raw : null
}

function withSelected(options: string[], selected: string): string[] {
  return selected && !options.includes(selected) ? [...options, selected] : options
}

function countLabel(count: number): string {
  return count === 1 ? '1 pull request' : `${count} pull requests`
}

function canInspect(targetClientId: string): boolean {
  return hasClientRole(targetClientId, RoleLevel.Viewer)
}

function viewLink(item: PullRequestHubItem): RouteLocationRaw | null {
  return pullRequestViewLink(item, canInspect)
}

function jobStatusLabel(status: JobStatus): string {
  switch (status) {
    case 'processing': return 'Reviewing'
    case 'completed': return 'Reviewed'
    case 'pending': return 'Queued'
    case 'failed': return 'Failed'
    case 'stopped': return 'Stopped'
    case 'cancelled': return 'Cancelled'
    case 'superseded': return 'Superseded'
    case 'budgetHeld': return 'Budget held'
    case 'budgetExceeded': return 'Budget stopped'
    case 'admissionRefused': return 'Not started'
    case 'admissionHeld': return 'Waiting'
    default: return status
  }
}

function removeMoreFilter(key: string) {
  if (key === 'provider') provider.value = ''
  else if (key === 'owner') owner.value = ''
  else if (key === 'vote') vote.value = ''
  else if (key === 'areaPath') areaPath.value = ''
  else if (key === 'team') team.value = ''
}

// The second line of a row is cut at the width of the column, so its tooltip holds the whole line.
function metaTitle(item: PullRequestHubItem): string {
  const parts = [item.repositoryPath]
  if (item.sourceBranch && item.targetBranch) parts.push(`${item.sourceBranch} → ${item.targetBranch}`)
  if (item.clients.length > 1 || (!clientId.value && clientStatuses.value.length > 1)) {
    parts.push(item.clients.map((client) => client.clientName).join(', '))
  }
  return parts.join(' · ')
}

// A click anywhere on a row opens the PR view. A click on a link, a button, a checkbox or the actions of the row does
// what that control does, and a click that ends a text selection keeps the selection.
function openRow(item: PullRequestHubItem, event: MouseEvent) {
  const link = viewLink(item)
  const target = event.target as Element | null
  if (!link || target?.closest('a, button, input, select, label, .pr-actions, .pr-select')) return
  if (window.getSelection()?.toString()) return
  void router.push(link)
}

function reviewTitle(review: NonNullable<PullRequestHubItem['latestReview']>): string {
  return `ProPR review: ${jobStatusLabel(review.status)}, submitted ${new Date(review.submittedAt).toLocaleString()}`
}

function jobStatusIcon(status: JobStatus): string {
  switch (status) {
    case 'processing': return 'fi fi-rr-spinner'
    case 'completed': return 'fi fi-rr-comment-alt-check'
    case 'pending':
    case 'admissionHeld': return 'fi fi-rr-hourglass-end'
    case 'failed': return 'fi fi-rr-triangle-warning'
    case 'stopped':
    case 'cancelled': return 'fi fi-rr-stop-circle'
    case 'superseded': return 'fi fi-rr-rotate-right'
    case 'budgetHeld':
    case 'budgetExceeded': return 'fi fi-rr-coins'
    case 'admissionRefused': return 'fi fi-rr-ban'
    default: return 'fi fi-rr-info'
  }
}

function selectClient(id: string | null) {
  clientId.value = id
  owner.value = ''
  repositories.value = []
  authors.value = []
  areaPath.value = ''
  team.value = ''
}

// The last selected state stays selected, because a list without a state would be read as a list of every state.
function toggleState(state: CodeReviewState) {
  if (states.value.includes(state)) {
    if (states.value.length === 1) return
    states.value = states.value.filter((candidate) => candidate !== state)
    return
  }
  states.value = STATES.filter((candidate) => candidate === state || states.value.includes(candidate))
}

function clearFilters() {
  search.value = ''
  states.value = ['open', 'draft']
  provider.value = ''
  owner.value = ''
  repositories.value = []
  authors.value = []
  vote.value = ''
  areaPath.value = ''
  team.value = ''
}

function setFilters(filters: PullRequestFilters) {
  clientId.value = filters.clientId
  search.value = filters.search
  states.value = filters.states
  provider.value = filters.provider
  owner.value = filters.owner
  repositories.value = filters.repositories
  authors.value = filters.authors
  vote.value = filters.vote
  areaPath.value = filters.areaPath
  team.value = filters.team
}

function openSetMenu() {
  filterSets.clearError()
  void filterSets.load()
}

function applySet(set: PullRequestFilterSet) {
  selectedSetId.value = set.id
  setFilters(fromFilterSetFilters(set.filters))
}

async function createSet(name: string): Promise<boolean> {
  const set = await filterSets.create(name, currentFilters())
  if (set) selectedSetId.value = set.id
  return set !== null
}

async function renameSet(name: string): Promise<boolean> {
  const set = selectedSet.value
  return set !== null && (await filterSets.save(set, name, fromFilterSetFilters(set.filters))) !== null
}

async function overwriteSet(): Promise<boolean> {
  const set = selectedSet.value
  return set !== null && (await filterSets.save(set, set.name, currentFilters())) !== null
}

async function removeSet(): Promise<boolean> {
  const set = selectedSet.value
  if (!set || !(await filterSets.remove(set))) return false
  selectedSetId.value = null
  return true
}

// The latest review of a client can have finished while an older review still runs, so the list reports the running
// reviews of each client apart from the latest one.
function hasRunningReview(item: PullRequestHubItem): boolean {
  return item.clients.some((client) =>
    client.hasRunningReview || (client.latestReview !== null && RUNNING_REVIEW_STATUSES.has(client.latestReview.status)))
}

function stopPolling() {
  if (pollTimer) clearTimeout(pollTimer)
  pollTimer = null
  idlePollPending = false
}

function schedulePoll(delay: number, idle = false) {
  stopPolling()
  idlePollPending = idle
  pollTimer = setTimeout(() => {
    pollTimer = null
    idlePollPending = false
    void load(true, idle)
  }, delay)
}

function pageVisible(): boolean {
  return document.visibilityState !== 'hidden'
}

function scheduleIdlePoll() {
  if (pageVisible()) schedulePoll(IDLE_POLL_INTERVAL_MS, true)
}

function handleVisibilityChange() {
  if (!pageVisible()) {
    if (idlePollPending) stopPolling()
    return
  }
  if (!pollTimer && !loading.value && loaded.value) void load()
}

async function load(fromPoll = false, idle = false) {
  if (unmounted) return
  const sequence = ++requestSequence
  if (!fromPoll) {
    polls = 0
    stopPolling()
  }
  loading.value = true
  try {
    const result = await listPullRequests({
      clientId: clientId.value,
      states: states.value,
      providers: provider.value ? [provider.value] : [],
      owner: owner.value,
      repositories: repositories.value,
      authors: authors.value,
      votes: vote.value ? [vote.value] : [],
      search: search.value,
      areaPath: areaPath.value,
      team: team.value,
    })
    if (unmounted || sequence !== requestSequence) return
    list.value = result
    error.value = null
    if (!clientId.value) {
      clientStatuses.value = result.clients
    } else if (clientStatuses.value.length === 0) {
      // The page opened with a client in its query, so the list names only that client. The client list of the
      // sidebar is read once without the client.
      clientStatuses.value = result.clients
      void loadClientStatuses()
    } else {
      clientStatuses.value = clientStatuses.value.map((status) => result.clients.find((current) => current.clientId === status.clientId) ?? status)
    }
    loaded.value = true
    if (result.clients.some((status) => status.refreshing)) {
      polls += 1
      schedulePoll(polls <= MAX_POLLS ? POLL_INTERVAL_MS : SLOW_POLL_INTERVAL_MS)
    } else if (result.items.some(hasRunningReview)) {
      schedulePoll(REVIEW_POLL_INTERVAL_MS)
    } else {
      scheduleIdlePoll()
    }
  } catch (err) {
    if (unmounted || sequence !== requestSequence) return
    error.value = err instanceof Error ? err.message : 'Could not load the pull requests.'
    // A failed read while a refresh runs is tried again, so the view still shows the list when the refresh has
    // completed. Another failed read is tried again at the idle interval.
    if (refreshing.value || (fromPoll && !idle)) {
      polls += 1
      schedulePoll(SLOW_POLL_INTERVAL_MS)
    } else {
      scheduleIdlePoll()
    }
  } finally {
    if (sequence === requestSequence) loading.value = false
  }
}

let clientStatusesRequested = false

async function loadClientStatuses() {
  if (clientStatusesRequested) return
  clientStatusesRequested = true
  try {
    const all = await listPullRequests({ states: states.value, limit: 1 })
    if (unmounted) return
    clientStatuses.value = all.clients.map((status) => clientStatuses.value.find((current) => current.clientId === status.clientId) ?? status)
  } catch {
    // The sidebar keeps the selected client; the next visit of the page without a client lists every client.
  }
}

function secondsUntil(time: string): string {
  const seconds = Math.max(1, Math.ceil((new Date(time).getTime() - Date.now()) / 1000))
  return seconds === 1 ? '1 second' : `${seconds} seconds`
}

function joinNames(names: string[]): string {
  return names.length <= 1 ? (names[0] ?? '') : `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`
}

function clientName(id: string): string {
  return (clientStatuses.value.find((status) => status.clientId === id) ??
    list.value?.clients.find((status) => status.clientId === id))?.clientName ?? id
}

// ProPR refuses a forced refresh of a client that was forced less than 30 seconds ago. When every client was
// refused, the notice names the latest time a refresh is possible again; when only some were refused, it names
// those clients with their times, because the others are being refreshed.
function refusalNotice(results: PullRequestHubRefresh[]): string | null {
  const refused = results.filter((result): result is PullRequestHubRefresh & { retryAt: string } => !result.forced && Boolean(result.retryAt))
  if (refused.length === 0) return null
  if (refused.length === results.length) {
    const latest = refused.map((result) => result.retryAt).reduce((left, right) => (new Date(left) > new Date(right) ? left : right))
    return `The pull requests were refreshed a moment ago. Refresh again in ${secondsUntil(latest)}.`
  }
  const names = refused.map((result) => clientName(result.clientId))
  const times = refused.map((result, index) => `${names[index]} ${index === 0 ? 'again ' : ''}in ${secondsUntil(result.retryAt)}`)
  return `${joinNames(names)} ${refused.length === 1 ? 'was' : 'were'} refreshed a moment ago and ${refused.length === 1 ? 'was' : 'were'} not refreshed now. ` +
    `Refresh ${joinNames(times)}.`
}

async function forceRefresh() {
  forcing.value = true
  notice.value = null
  try {
    const results = await refreshPullRequests(clientId.value)
    if (unmounted) return
    notice.value = refusalNotice(results)
    await load()
  } catch (err) {
    if (unmounted) return
    notice.value = err instanceof Error ? err.message : 'The pull requests could not be refreshed.'
  } finally {
    forcing.value = false
  }
}

function currentFilters(): PullRequestFilters {
  return {
    clientId: clientId.value,
    search: search.value,
    states: states.value,
    provider: provider.value,
    owner: owner.value,
    repositories: repositories.value,
    authors: authors.value,
    vote: vote.value,
    areaPath: areaPath.value,
    team: team.value,
  }
}

// A navigation that leaves the list, such as a click on PR View, waits until the code of the next view has loaded. The
// router cancels a running navigation when another one starts, also one that only replaces the query of the list, so
// the list leaves its address alone while a navigation away from it runs. Otherwise the filter sets that load after
// the page opened, or a filter set that the server returns after a save or a deletion, would change the address in
// that time and keep the user on the list. When the navigation ends without leaving the list, for example because the
// code of the next view did not load, the address follows the filters again.
const leavingTo = shallowRef<RouteLocationNormalized | null>(null)
onBeforeRouteLeave((to) => {
  leavingTo.value = to
})
// A navigation to the list with other filters, such as the Pull Requests link of the header, replaces the navigation
// that left the list.
onBeforeRouteUpdate(() => {
  leavingTo.value = null
})
const removeAfterEach = router.afterEach((to) => {
  if (to === leavingTo.value) leavingTo.value = null
})
// The router passes the error of a navigation only to its error handlers and logs it only when it has none, so this
// handler logs the error.
const removeOnError = router.onError((navigationError, to) => {
  if (to === leavingTo.value) leavingTo.value = null
  console.error(navigationError)
})

// The view stays mounted for a moment after a navigation to another route has completed. The list therefore writes its
// address only while the list route is current, and it names the route, so it never changes the query of another route.
function writeAddress() {
  if (leavingTo.value || route.name !== 'pull-requests') return
  const filters = currentFilters()
  if (sameFilters(filters, readPullRequestFilters(route.query)) && setIdOf(route.query.set) === selectedSetId.value) return
  const query = pullRequestFilterQuery(filters)
  if (selectedSetId.value) query.set = selectedSetId.value
  void router.replace({ name: 'pull-requests', query })
}

watch([clientId, states, provider, owner, repositories, authors, vote, areaPath, team], () => void load())
watch([clientId, search, states, provider, owner, repositories, authors, vote, areaPath, team, selectedSetId, leavingTo], writeAddress)

// A navigation to the list with other filters, such as the Pull Requests link of the header, reuses this view. The
// filters follow the address. Filters that already match it are left alone, so the address written by the watcher
// above does not set them again.
watch(
  () => route.query,
  (query) => {
    if (route.name !== 'pull-requests') return
    selectedSetId.value = setIdOf(query.set)
    const next = readPullRequestFilters(query)
    if (sameFilters(next, currentFilters())) return
    setFilters(next)
  },
)

// A set that the address names but the user no longer has, for example one deleted in another tab, is left.
watch(filterSets.loaded, (loaded) => {
  if (loaded && selectedSetId.value && !selectedSet.value) selectedSetId.value = null
})
watch(search, () => {
  if (searchTimer) clearTimeout(searchTimer)
  searchTimer = setTimeout(() => void load(), SEARCH_DELAY_MS)
})

onMounted(() => {
  document.addEventListener('visibilitychange', handleVisibilityChange)
  clockTimer = setInterval(() => {
    clock.value = new Date()
  }, CLOCK_INTERVAL_MS)
  void load()
  void filterSets.load()
})
onBeforeUnmount(() => {
  unmounted = true
  removeAfterEach()
  removeOnError()
  document.removeEventListener('visibilitychange', handleVisibilityChange)
  stopPolling()
  if (searchTimer) clearTimeout(searchTimer)
  if (clockTimer) clearInterval(clockTimer)
  requestSequence += 1
})
</script>

<style scoped>
.view-header {
    display: flex;
    align-items: center;
    gap: 1rem;
    margin-bottom: 1.25rem;
}

.view-title {
    margin: 0;
    flex: 1;
}

.refresh-state {
    color: var(--color-text-muted);
    font-size: 0.8rem;
    white-space: nowrap;
}

.btn-primary {
    display: inline-flex;
    align-items: center;
    gap: 0.5rem;
    flex-shrink: 0;
}

.client-link {
    align-items: flex-start;
}

.client-link-text {
    display: flex;
    flex-direction: column;
    min-width: 0;
}

.client-link-name {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

.client-link-meta {
    color: var(--color-text-muted);
    font-size: 0.72rem;
    font-weight: 400;
}

.client-link-failure {
    color: var(--color-warning);
}

.pr-filter-row {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.4rem 0.6rem;
    padding: 0.4rem 0.6rem;
    margin-bottom: 1rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
}

.pr-search {
    flex: 1 1 16rem;
    min-width: 12rem;
    min-height: 1.85rem;
    padding: 0.2rem 0.5rem;
    font-size: 0.82rem;
}

.state-toggles {
    display: inline-flex;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-xs);
    overflow: hidden;
}

.state-toggle {
    padding: 0.25rem 0.6rem;
    border: none;
    border-right: 1px solid var(--color-border);
    background: transparent;
    color: var(--color-text-muted);
    font-size: 0.78rem;
    cursor: pointer;
}

.state-toggle:last-child {
    border-right: none;
}

.state-toggle.active {
    background: var(--surface-active);
    color: var(--color-text);
    font-weight: 600;
}

.pr-filter {
    display: flex;
    align-items: center;
    gap: 0.35rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.72rem;
    white-space: nowrap;
}

.pr-filter select {
    width: auto;
    max-width: 14rem;
    min-height: 1.85rem;
    padding: 0.2rem 1.5rem 0.2rem 0.45rem;
    border-radius: var(--radius-xs);
    background-position: right 0.4rem center;
    font-size: 0.78rem;
}

.link-button {
    border: none;
    background: transparent;
    color: var(--color-accent);
    font-size: 0.78rem;
    cursor: pointer;
    padding: 0.2rem;
}

.pr-notice {
    margin: 0 0 0.75rem;
    color: var(--color-text-muted);
    font-size: 0.85rem;
}


.pr-failure {
    display: flex;
    flex-wrap: wrap;
    gap: 0.25rem 0.5rem;
    margin: 0 0 0.75rem;
    padding: 0.5rem 0.75rem;
    border-radius: var(--radius-md);
    background: var(--color-danger-surface, rgba(192, 57, 43, 0.08));
    font-size: 0.82rem;
}

.pr-failure-line {
    color: var(--color-text-muted);
}

.pr-table-frame {
    container-type: inline-size;
}

.pr-table {
    width: 100%;
    border-collapse: collapse;
    font-size: 0.85rem;
}

/* The columns need 46rem. In a narrower frame, for example beside the open chat, the table scrolls sideways. */
@container (max-width: 46rem) {
    .pr-table {
        display: block;
        overflow-x: auto;
    }

    /* The table also cuts off what lies below it, so it grows while the menu of a row is open. */
    .pr-table:has(.action-menu-list) {
        padding-bottom: 12rem;
    }
}

.pr-table th {
    padding: 0.5rem 0.6rem;
    border-bottom: 1px solid var(--color-border);
    color: var(--color-text-muted);
    font-size: 0.72rem;
    font-weight: 600;
    text-align: left;
    text-transform: uppercase;
    letter-spacing: 0.04em;
}

.pr-table td {
    padding: 0.55rem 0.6rem;
    border-bottom: 1px solid var(--color-border);
    vertical-align: middle;
}

/* The checkbox of a row that a batch can change. */
.pr-table .pr-select {
    width: 2rem;
    padding-right: 0;
}

.pr-select input {
    display: block;
    margin: 0;
    cursor: pointer;
}

/*
 * The pull request column takes the width that the other columns leave. Its two lines never wrap: the title and the
 * second line end with an ellipsis, and their tooltips hold the whole text. Every row therefore has the same height.
 */
.pr-main {
    width: 100%;
    max-width: 0;
    min-width: 16rem;
}

.pr-row-link {
    cursor: pointer;
}

.pr-title-line {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    min-width: 0;
}

.pr-title {
    min-width: 0;
    font-weight: 600;
    color: var(--color-text);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
}

a.pr-title:hover {
    color: var(--color-accent);
}

.pr-number {
    flex-shrink: 0;
    min-width: 3rem;
    color: var(--color-text-muted);
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
}

.pr-meta {
    display: flex;
    align-items: baseline;
    gap: 0.35rem;
    min-width: 0;
    margin-top: 0.15rem;
    overflow: hidden;
    color: var(--color-text-muted);
    font-size: 0.75rem;
    white-space: nowrap;
}

.pr-repo {
    flex-shrink: 0;
}

.pr-branch {
    min-width: 2.5rem;
    max-width: 14rem;
    overflow: hidden;
    text-overflow: ellipsis;
    font-family: var(--font-mono, monospace);
}

.pr-arrow,
.pr-separator {
    flex-shrink: 0;
}

.pr-clients {
    flex-shrink: 0;
}

.pr-filter-note {
    max-width: 18rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.72rem;
    white-space: normal;
}

/* The state chip has one width, so the numbers and titles of all rows start at the same position. */
.state-badge {
    flex-shrink: 0;
    min-width: 4rem;
    text-align: center;
    padding: 0.05rem 0.45rem;
    border-radius: var(--radius-pill);
    font-size: 0.68rem;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.03em;
    background: var(--surface-active);
    color: var(--color-text-muted);
}

.state-open {
    background: var(--color-success-soft);
    color: var(--color-success);
}

.state-merged {
    background: var(--color-pull-request-merged-soft);
    color: var(--color-pull-request-merged);
}

.state-closed {
    background: var(--color-danger-soft);
    color: var(--color-danger);
}

/* Build, votes and the ProPR review stand as icons side by side. Each icon has a tooltip with its state. */
.pr-status {
    white-space: nowrap;
}

.status-cell {
    display: inline-flex;
    align-items: center;
    gap: 0.55rem;
}

.status-icon {
    display: inline-flex;
    font-size: 1rem;
    line-height: 1;
}

/* A review icon that links to the protocol of the review keeps the colour of its status. */
a.status-icon {
    color: var(--color-text);
}

a.status-icon:hover,
a.status-icon:focus-visible {
    color: var(--color-accent);
}

.status-icon.review-completed {
    color: var(--color-success);
}

.status-icon.review-failed,
.status-icon.review-budgetExceeded,
.status-icon.review-admissionRefused {
    color: var(--color-danger);
}

.status-icon.review-processing,
.status-icon.review-pending,
.status-icon.review-budgetHeld,
.status-icon.review-admissionHeld {
    color: var(--color-warning);
}

.status-icon.review-stopped,
.status-icon.review-cancelled,
.status-icon.review-superseded {
    color: var(--color-text-muted);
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

.build-none {
    color: var(--color-text-muted);
}


.votes-approved {
    color: var(--color-success);
}

.votes-changesRequested {
    color: var(--color-danger);
}

.votes-waitingForAuthor {
    color: var(--color-warning);
}

.votes-none,
.muted {
    color: var(--color-text-muted);
}

.pr-updated {
    white-space: nowrap;
}

/*
 * The actions column has one width in every row and in every state of a row: it holds the Stop and Start icon buttons
 * with their client choice and the link to the provider on one line. The link to the provider therefore keeps its
 * position when a review starts or stops. The actions appear while the pointer is over the row or the focus is in the
 * row, so the keyboard reaches them with Tab. A device without a pointer that hovers shows them in every row.
 */
.pr-actions {
    width: 7rem;
    min-width: 7rem;
    max-width: 7rem;
    text-align: right;
    white-space: nowrap;
}

.pr-actions :deep(.row-actions) {
    opacity: 0;
    transition: opacity 0.1s ease-in;
}

.pr-table tr:hover .pr-actions :deep(.row-actions),
.pr-table tr:focus-within .pr-actions :deep(.row-actions),
.pr-actions:has(.action-menu-list) :deep(.row-actions) {
    opacity: 1;
}

@media (hover: none) {
    .pr-actions :deep(.row-actions) {
        opacity: 1;
    }
}

.row-icon-link {
    padding: 0.25rem 0.4rem;
    border-color: var(--color-border);
    font-size: 0.8rem;
    line-height: 1;
}

/*
 * The author name stays on one line. A name longer than the column ends with an ellipsis, and its tooltip shows the
 * whole name.
 */
.pr-author-name {
    display: inline-block;
    max-width: 9rem;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    vertical-align: middle;
}

/*
 * A row with a message shares its bottom border with the message line below it, and the two lines are highlighted
 * together when the pointer is over either of them.
 */
.pr-table tr.has-message td {
    border-bottom: none;
}

.pr-table tr.has-message:hover + .pr-message-row td,
.pr-table tr.has-message:has(+ .pr-message-row:hover) td {
    background: var(--color-border);
}

.pr-table .pr-message-row td {
    padding: 0 0.6rem 0.45rem;
}

.pr-message {
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.75rem;
    text-align: right;
}

.pr-message-error {
    color: var(--color-danger);
}

.empty-title {
    display: block;
    margin-bottom: 0.25rem;
}

.empty-description {
    color: var(--color-text-muted);
}

.empty-link-line {
    display: block;
    margin-top: 0.5rem;
}

.pr-count {
    margin-top: 0.75rem;
    color: var(--color-text-muted);
    font-size: 0.8rem;
}

.visually-hidden {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
}
</style>
