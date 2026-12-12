<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div class="reviews-tab" data-testid="pr-reviews-tab">
        <p v-if="loading && !reviews" class="loading">Loading…</p>
        <ElevationRequiredNotice
            v-else-if="elevationRequired"
            :requirement="elevationRequired"
            subject="the reviews of this pull request"
            @started="load"
        />
        <template v-else>
        <!-- A failed read keeps the jobs read before and the pager, so a failed page change can be retried or left. -->
        <div v-if="error" class="error-row" role="alert">
            <p class="error">{{ error }}</p>
            <button type="button" class="btn-ghost" :disabled="loading" data-testid="pr-reviews-retry" @click="load">Retry</button>
        </div>

        <template v-if="reviews">
            <div class="pr-header-card">
                <div class="pr-stat-strip">
                    <div class="stat-pill">
                        <span class="stat-label">Jobs</span>
                        <span class="stat-value" data-testid="pr-reviews-total">{{ reviews.totalJobs }}</span>
                    </div>
                    <div class="stat-pill">
                        <span class="stat-label">In Tokens</span>
                        <span class="stat-value fat-tokens">{{ formatTokens(reviews.totalInputTokens) }}</span>
                    </div>
                    <div class="stat-pill">
                        <span class="stat-label">Out Tokens</span>
                        <span class="stat-value fat-tokens">{{ formatTokens(reviews.totalOutputTokens) }}</span>
                    </div>
                    <div class="stat-pill">
                        <span class="stat-label">Est. Job Cost</span>
                        <span class="stat-value" data-testid="pr-reviews-job-cost">{{ formatCost(reviews.totalEstimatedCostUsd, reviews.costIsApproximate) }}</span>
                    </div>
                    <div v-if="reviews.totalThreadPasses > 0" class="stat-pill">
                        <span class="stat-label">Est. Thread Pass Cost</span>
                        <span class="stat-value" data-testid="pr-reviews-thread-pass-cost">
                            {{ formatCost(reviews.threadPassTotalEstimatedCostUsd, reviews.threadPassCostIsApproximate) }}
                        </span>
                    </div>
                    <div class="stat-pill">
                        <span class="stat-label">Memories</span>
                        <span class="stat-value">{{ reviews.memories?.originatedMemoryCount ?? 0 }}</span>
                    </div>
                </div>
                <p v-if="showClients" class="clients-hint">
                    The jobs and thread passes of {{ clientNames }} are listed. The memory records belong to {{ selectedClientName }}.
                </p>
            </div>

            <div v-if="reviews.aggregatedTokenBreakdown.length > 0" class="breakdown-section">
                <TokenBreakdownTable
                    :breakdown="reviews.aggregatedTokenBreakdown"
                    :breakdown-consistent="reviews.breakdownConsistent"
                />
            </div>

            <section class="section-card">
                <h3 class="section-title">Review Jobs</h3>
                <p v-if="reviews.jobs.length === 0" class="empty-state">No review jobs found for this pull request.</p>
                <div v-else class="jobs-list">
                    <details
                        v-for="job in reviews.jobs"
                        :key="job.jobId"
                        class="job-detail-item"
                        data-testid="pr-review-job"
                    >
                        <summary class="job-summary-row">
                            <span :class="statusBadgeClass(job.status)">{{ statusLabel(job.status) }}</span>
                            <span v-if="showClients" class="client-cell" data-testid="pr-review-job-client">{{ clientName(job.clientId) }}</span>
                            <span class="job-date">{{ formatDate(job.submittedAt) }}</span>
                            <span v-if="job.findingCount != null" class="job-tokens">{{ findingLabel(job.findingCount) }}</span>
                            <span v-if="job.totalInputTokens != null" class="job-tokens">
                                {{ formatTokens(job.totalInputTokens) }} in / {{ formatTokens(job.totalOutputTokens ?? 0) }} out
                            </span>
                            <RouterLink
                                v-if="jobLinksProtocol(job)"
                                :to="protocolLink(job.jobId, job.clientId)"
                                class="btn-ghost protocol-btn"
                                @click.stop
                            >
                                Protocol ↗
                            </RouterLink>
                            <template v-else>
                                <span
                                    class="protocol-missing"
                                    :title="NO_JOB_PROTOCOL"
                                    data-testid="pr-review-job-no-protocol"
                                >
                                    No protocol
                                </span>
                                <RouterLink
                                    :to="protocolLink(job.jobId, job.clientId)"
                                    class="btn-ghost details-btn"
                                    :title="JOB_DETAILS"
                                    data-testid="pr-review-job-details"
                                    @click.stop
                                >
                                    Details ↗
                                </RouterLink>
                            </template>
                        </summary>
                        <div class="job-breakdown-content">
                            <TokenBreakdownTable
                                v-if="job.tokenBreakdown.length > 0"
                                :breakdown="job.tokenBreakdown"
                            />
                            <p v-else class="empty-state-small">No per-tier breakdown available.</p>
                        </div>
                    </details>
                </div>
                <div v-if="pageCount > 1" class="pager" data-testid="pr-reviews-pager">
                    <button type="button" class="btn-ghost" :disabled="page <= 1 || loading" @click="goToPage(page - 1)">← Newer</button>
                    <span class="pager-label">Page {{ page }} of {{ pageCount }}</span>
                    <button type="button" class="btn-ghost" :disabled="page >= pageCount || loading" @click="goToPage(page + 1)">Older →</button>
                </div>
            </section>

            <section class="section-card">
                <h3 class="section-title">Thread Passes</h3>
                <p class="section-hint">
                    Answers to the developer's replies, and thread resolutions. These run on their own cadence
                    beside the file reviews, and their spend counts toward the same budgets.
                </p>
                <p v-if="reviews.threadPasses.length === 0" class="empty-state">No thread passes have run for this pull request.</p>
                <div v-else class="jobs-list">
                    <div
                        v-for="pass in reviews.threadPasses"
                        :key="pass.threadPassId"
                        class="job-summary-row thread-pass-row"
                    >
                        <span :class="threadPassBadgeClass(pass.status)">{{ threadPassStatusLabel(pass.status) }}</span>
                        <span v-if="showClients" class="client-cell">{{ clientName(pass.clientId) }}</span>
                        <span class="job-date">{{ formatDate(pass.createdAt) }}</span>
                        <span class="job-tokens">{{ pass.threadCount }} thread(s)</span>
                        <span class="job-tokens">
                            {{ formatTokens(pass.totalInputTokens) }} in / {{ formatTokens(pass.totalOutputTokens) }} out
                        </span>
                        <span class="job-tokens">
                            {{ formatCost(pass.totalEstimatedCostUsd, pass.costIsApproximate) }}
                        </span>
                        <RouterLink v-if="pass.hasProtocol" :to="protocolLink(pass.threadPassId, pass.clientId)" class="btn-ghost protocol-btn">
                            Protocol ↗
                        </RouterLink>
                        <span
                            v-else
                            class="protocol-missing"
                            :title="threadPassRuns(pass) ? THREAD_PASS_PROTOCOL_PENDING : NO_THREAD_PASS_PROTOCOL"
                            data-testid="pr-reviews-thread-pass-no-protocol"
                        >
                            {{ threadPassRuns(pass) ? 'No protocol yet' : 'No protocol' }}
                        </span>
                        <!-- One restart runs at a time, so every Restart button waits for the running one. -->
                        <button
                            v-if="canRestartThreadPass(pass)"
                            class="btn-ghost protocol-btn"
                            :disabled="restartingThreadPassId !== null"
                            @click="restartThreadPass(pass.threadPassId)"
                        >
                            {{ restartingThreadPassId === pass.threadPassId ? 'Restarting…' : 'Restart ↻' }}
                        </button>
                        <span v-if="threadPassBlockReason(pass)" class="thread-pass-note">
                            {{ threadPassBlockReason(pass) }}
                        </span>
                        <!-- A pass that failed before it recorded a protocol has no trace, so its error is shown here. -->
                        <span v-if="pass.status === 'failed' && pass.errorMessage" class="thread-pass-note" data-testid="pr-reviews-thread-pass-error">
                            {{ pass.errorMessage }}
                        </span>
                    </div>
                </div>
                <p v-if="olderThreadPasses > 0" class="section-hint" data-testid="pr-reviews-older-passes">
                    {{ olderThreadPasses === 1 ? '1 older thread pass is' : `${olderThreadPasses} older thread passes are` }}
                    not listed. The thread pass cost includes them.
                </p>
                <p v-if="threadPassError" class="empty-state-small">{{ threadPassError }}</p>
            </section>

            <section class="section-card">
                <h3 class="section-title">Memory Records</h3>
                <p class="section-hint" data-testid="pr-reviews-memory-client">The memory records of {{ selectedClientName }}.</p>
                <div class="detail-tabs">
                    <button
                        class="tab-btn"
                        :class="{ 'tab-active': memoryTab === 'originated' }"
                        @click="memoryTab = 'originated'"
                    >
                        Originated ({{ memories?.originatedMemoryCount ?? 0 }})
                    </button>
                    <button
                        class="tab-btn"
                        :class="{ 'tab-active': memoryTab === 'contributed' }"
                        @click="memoryTab = 'contributed'"
                    >
                        Contributing External ({{ memories?.contributedMemoryCount ?? 0 }})
                    </button>
                </div>

                <div v-if="memoryTab === 'originated'">
                    <p v-if="originatedLeftOut > 0" class="section-hint" data-testid="pr-reviews-originated-limit">
                        The table shows the newest {{ memories?.originatedMemories.length }} of {{ memories?.originatedMemoryCount }} memory
                        records that originated from this pull request.
                    </p>
                    <p v-if="(memories?.originatedMemories.length ?? 0) === 0" class="empty-state">
                        No memory records originated from this pull request.
                    </p>
                    <table v-else class="memory-table">
                        <thead>
                            <tr>
                                <th>Thread</th>
                                <th>File</th>
                                <th>Outcome</th>
                                <th>Source</th>
                                <th>Summary</th>
                                <th>Stored At</th>
                            </tr>
                        </thead>
                        <tbody>
                            <tr v-for="mem in memories?.originatedMemories ?? []" :key="mem.memoryRecordId">
                                <td class="monospace-value">#{{ mem.threadId }}</td>
                                <td class="file-cell">{{ mem.filePath ?? '—' }}</td>
                                <td>
                                    <span
                                        class="outcome-badge"
                                        :class="'outcome-' + outcomeOf(mem).tone"
                                        :title="outcomeOf(mem).description"
                                    >
                                        {{ outcomeOf(mem).label }}
                                    </span>
                                </td>
                                <td>
                                    <span class="source-badge" :class="isDismissed(mem.source) ? 'source-dismissed' : 'source-resolved'">
                                        {{ isDismissed(mem.source) ? 'Admin Dismissed' : 'Thread Resolved' }}
                                    </span>
                                </td>
                                <td class="summary-cell">{{ mem.resolutionSummaryExcerpt }}</td>
                                <td class="date-cell">{{ formatDate(mem.storedAt) }}</td>
                            </tr>
                        </tbody>
                    </table>
                </div>

                <div v-if="memoryTab === 'contributed'">
                    <p v-if="memories?.contributionsLimitedToNewestJobs" class="section-hint" data-testid="pr-reviews-contribution-limit">
                        The external memory records come from the newest {{ memories.contributionsLimitedToNewestJobs }} reviews
                        of {{ selectedClientName }}. Older reviews are not included.
                    </p>
                    <p v-if="(memories?.contributedMemories.length ?? 0) === 0" class="empty-state">
                        No external memory records contributed to reviews in this pull request.
                    </p>
                    <table v-else class="memory-table">
                        <thead>
                            <tr>
                                <th>Repository</th>
                                <th>Origin PR</th>
                                <th>File</th>
                                <th>Source</th>
                                <th>Summary</th>
                                <th>Max Similarity</th>
                            </tr>
                        </thead>
                        <tbody>
                            <tr v-for="mem in memories?.contributedMemories ?? []" :key="mem.memoryRecordId">
                                <td class="monospace-value">{{ mem.originRepositoryId ?? '—' }}</td>
                                <td>{{ mem.originPullRequestId != null ? '#' + mem.originPullRequestId : '—' }}</td>
                                <td class="file-cell">{{ mem.filePath ?? '—' }}</td>
                                <td>
                                    <span class="source-badge" :class="isDismissed(mem.source) ? 'source-dismissed' : 'source-resolved'">
                                        {{ isDismissed(mem.source) ? 'Admin Dismissed' : 'Thread Resolved' }}
                                    </span>
                                </td>
                                <td class="summary-cell">{{ mem.resolutionSummaryExcerpt }}</td>
                                <td>{{ mem.maxSimilarityScore != null ? (mem.maxSimilarityScore * 100).toFixed(1) + '%' : '—' }}</td>
                            </tr>
                        </tbody>
                    </table>
                </div>
            </section>
        </template>
        </template>
    </div>
</template>

<script lang="ts" setup>
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { RouterLink } from 'vue-router'
import TokenBreakdownTable from '@/components/usage/TokenBreakdownTable.vue'
import ElevationRequiredNotice from '@/features/elevations/components/ElevationRequiredNotice.vue'
import { describeMemoryOutcome } from '@/features/thread-memory/memoryOutcome'
import { REVIEW_POLL_INTERVAL_MS, RUNNING_REVIEW_STATUSES } from '@/features/pull-requests/reviewPolling'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'
import { RoleLevel } from '@/composables/roles'
import { useSession } from '@/composables/useSession'
import { ElevationRequiredError, type ElevationRequirement } from '@/services/elevationRequirement'
import { restartJob } from '@/services/jobsService'
import type { JobStatus } from '@/services/pullRequestHubService'
import { isFinishedReviewStatus } from '@/utils/reviewProgress'
import {
    listPullRequestViewReviews,
    type PullRequestViewJob,
    type PullRequestViewReviews,
    type PullRequestViewThreadPass,
    type ThreadPassJobStatus,
} from '@/services/pullRequestViewService'

const props = withDefaults(defineProps<{
    identity: PullRequestViewIdentity
    /** The selected client, whose memory records the tab shows. */
    clientId: string
    /** The display name of the selected client. */
    clientName: string
    /** A changed value reads the reviews again, for example after a review was requested. */
    refreshKey?: number
    /** Whether the tab is shown. The view keeps the tab mounted while another tab is shown. */
    active?: boolean
}>(), { refreshKey: 0, active: true })

const PAGE_SIZE = 20
// A thread pass in one of these statuses changes without an action in this tab, as a review job in one of
// RUNNING_REVIEW_STATUSES does.
const RUNNING_THREAD_PASS_STATUSES: ReadonlySet<ThreadPassJobStatus> = new Set<ThreadPassJobStatus>(['pending', 'processing'])

const { hasClientRole } = useSession()

const reviews = ref<PullRequestViewReviews | null>(null)
const loading = ref(false)
const error = ref('')
const elevationRequired = ref<ElevationRequirement | null>(null)
// The page on screen, and the page the last read asked for. A page becomes the page on screen once its read succeeds,
// so a failed page change leaves the pager on the page that is shown.
const page = ref(1)
const requestedPage = ref(1)
const memoryTab = ref<'originated' | 'contributed'>('originated')
const restartingThreadPassId = ref<string | null>(null)
const threadPassError = ref('')
let sequence = 0
// Counts the pull requests and clients the tab has shown. A restart started for an earlier one shows no result.
let selection = 0
let pollTimer: ReturnType<typeof setTimeout> | null = null
let unmounted = false

const memories = computed(() => reviews.value?.memories ?? null)
// The client column appears when a listed job or pass can belong to a client other than the selected one. The answer
// lists only the clients with a job or a pass, so a single listed client can be another client.
const showClients = computed(() => (reviews.value?.clients ?? []).some((client) => client.clientId !== props.clientId))
const clientNames = computed(() => {
    const names = (reviews.value?.clients ?? []).map((client) => client.clientName)
    return names.length <= 1 ? (names[0] ?? '') : `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`
})
const selectedClientName = computed(() => props.clientName || clientName(props.clientId))
const pageCount = computed(() => Math.max(1, Math.ceil((reviews.value?.totalJobs ?? 0) / PAGE_SIZE)))
const olderThreadPasses = computed(() => Math.max(0, (reviews.value?.totalThreadPasses ?? 0) - (reviews.value?.threadPasses.length ?? 0)))
// The answer lists the newest originated records up to a limit, while the count covers all of them.
const originatedLeftOut = computed(() =>
    Math.max(0, (memories.value?.originatedMemoryCount ?? 0) - (memories.value?.originatedMemories.length ?? 0)))

function clientName(id: string): string {
    const listed = reviews.value?.clients.find((client) => client.clientId === id)?.clientName
    return listed ?? (id === props.clientId && props.clientName ? props.clientName : 'the selected client')
}

async function load(): Promise<void> {
    if (unmounted) return
    const request = ++sequence
    stopPolling()
    loading.value = true
    error.value = ''
    elevationRequired.value = null
    const target = requestedPage.value
    try {
        const result = await listPullRequestViewReviews(props.identity, { clientId: props.clientId, page: target, pageSize: PAGE_SIZE })
        if (request !== sequence) return
        reviews.value = result
        page.value = target
    } catch (err) {
        if (request !== sequence) return
        if (err instanceof ElevationRequiredError) {
            elevationRequired.value = err.requirement
        } else {
            error.value = err instanceof Error ? err.message : 'The reviews of the pull request could not be loaded.'
        }
    } finally {
        if (request === sequence) {
            loading.value = false
            schedulePoll()
        }
    }
}

// While the tab is shown and lists a queued or running review or thread pass, it reads the shown page again at the
// interval of the pull request list, so a finished review does not stay listed as running. A hidden tab and a hidden
// page read nothing; opening the tab again reads the requested page at once.
function hasRunningReview(): boolean {
    const current = reviews.value
    return current !== null && (current.jobs.some((job) => RUNNING_REVIEW_STATUSES.has(job.status)) ||
        current.threadPasses.some((pass) => RUNNING_THREAD_PASS_STATUSES.has(pass.status)))
}

// A page that failed to load keeps its error and its Retry button until the user retries it or opens another page, so
// the poll of the shown page waits meanwhile. The poll also waits while the reviews require an elevation.
function pollSuspended(): boolean {
    return (error.value !== '' && requestedPage.value !== page.value) || elevationRequired.value !== null
}

function stopPolling(): void {
    if (pollTimer) clearTimeout(pollTimer)
    pollTimer = null
}

function schedulePoll(): void {
    stopPolling()
    if (unmounted || !props.active || document.visibilityState === 'hidden' || pollSuspended() || !hasRunningReview()) return
    pollTimer = setTimeout(() => {
        pollTimer = null
        reloadShownPage()
    }, REVIEW_POLL_INTERVAL_MS)
}

function reloadShownPage(): void {
    requestedPage.value = page.value
    void load()
}

function handleVisibilityChange(): void {
    if (document.visibilityState === 'hidden') {
        stopPolling()
    } else if (props.active && !pollTimer && !loading.value && !pollSuspended() && hasRunningReview()) {
        reloadShownPage()
    }
}

onMounted(() => document.addEventListener('visibilitychange', handleVisibilityChange))
onBeforeUnmount(() => {
    unmounted = true
    document.removeEventListener('visibilitychange', handleVisibilityChange)
    stopPolling()
    sequence += 1
})

function goToPage(target: number): void {
    requestedPage.value = Math.min(Math.max(1, target), pageCount.value)
    void load()
}

watch(
    () => [props.identity.provider, props.identity.host, props.identity.repository, props.identity.number, props.clientId].join('|'),
    () => {
        selection += 1
        page.value = 1
        requestedPage.value = 1
        reviews.value = null
        threadPassError.value = ''
        restartingThreadPassId.value = null
        void load()
    },
    { immediate: true },
)
watch(() => props.refreshKey, reloadShownPage)
watch(() => props.active, (active) => {
    if (active) {
        void load()
    } else {
        stopPolling()
    }
})

function protocolLink(jobId: string, clientId: string): object {
    return { name: 'job-protocol', params: { id: jobId }, query: { clientId } }
}

const NO_JOB_PROTOCOL = 'ProPR recorded no protocol for this review, because the review ended before it reached its first file.'
const JOB_DETAILS = 'Open the job page of this review. The page shows the status, the reason for a refusal and, for a failed or refused review, the restart action.'
const NO_THREAD_PASS_PROTOCOL = 'ProPR recorded no protocol for this thread pass, because the pass did not evaluate a thread.'
const THREAD_PASS_PROTOCOL_PENDING = 'ProPR records the protocol of this thread pass when the pass evaluates its first thread.'

// A review that has not finished, also one held for budget or admission, records its protocol once it reaches its
// first file, and the job page shows the protocol from then on, so the protocol link stays for such a review. A
// finished review without a protocol links to the same job page as Details, because the page shows the status of the
// review, the reason for a refusal and, for a failed or refused review, the restart action.
function jobLinksProtocol(job: PullRequestViewJob): boolean {
    return job.hasProtocol || !isFinishedReviewStatus(job.status)
}

// The job page shows no thread pass that has not recorded a protocol, so a queued or running pass has no link yet.
function threadPassRuns(pass: PullRequestViewThreadPass): boolean {
    return pass.status === 'pending' || pass.status === 'processing'
}

function findingLabel(count: number): string {
    return count === 1 ? '1 finding' : `${count} findings`
}

function formatTokens(n: number | null | undefined): string {
    if (n == null) return '—'
    if (n >= 1_000_000) return (n / 1_000_000).toFixed(1) + 'M'
    if (n >= 1_000) return (n / 1_000).toFixed(1) + 'K'
    return String(n)
}

const usdFormatter = new Intl.NumberFormat('en-US', {
    style: 'currency',
    currency: 'USD',
    minimumFractionDigits: 2,
    maximumFractionDigits: 2,
})

// Two decimals show a cost below one cent as $0.00, so such an amount reads "< $0.01". A spent amount and a cap
// below one cent then also stay apart from zero.
function formatCost(value: number | null | undefined, approximate: boolean | null | undefined): string {
    if (value == null) return '—'
    const amount = value > 0 && value < 0.01 ? '< $0.01' : usdFormatter.format(value)
    return `${approximate ? '≈' : ''}${amount}`
}

function formatDate(iso: string): string {
    if (!iso) return '—'
    const d = new Date(iso)
    return d.toLocaleDateString() + ' ' + d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
}

function outcomeOf(mem: { source: string; resolutionIntent?: string | null; resolutionClarity?: string | null }) {
    return describeMemoryOutcome(mem.source, mem.resolutionIntent, mem.resolutionClarity)
}

function isDismissed(source: string | number): boolean {
    return source === 'adminDismissed' || source === 1
}

function statusLabel(status: JobStatus): string {
    switch (status) {
        case 'pending': return 'Pending'
        case 'processing': return 'Processing'
        case 'completed': return 'Completed'
        case 'failed': return 'Failed'
        case 'cancelled': return 'Cancelled'
        case 'stopped': return 'Stopped'
        case 'superseded': return 'Superseded'
        case 'budgetHeld': return 'Budget held'
        case 'budgetExceeded': return 'Budget exceeded'
        case 'admissionRefused': return 'Not started'
        case 'admissionHeld': return 'Waiting'
        default: return status
    }
}

function statusBadgeClass(status: JobStatus): string {
    switch (status) {
        case 'pending':
        case 'admissionHeld': return 'badge badge-pending'
        case 'processing': return 'badge badge-processing'
        case 'completed': return 'badge badge-completed'
        case 'failed':
        case 'budgetHeld':
        case 'budgetExceeded':
        case 'admissionRefused': return 'badge badge-failed'
        default: return 'badge badge-cancelled'
    }
}

function threadPassStatusLabel(status: ThreadPassJobStatus): string {
    switch (status) {
        case 'budgetHeld': return 'Budget held'
        case 'budgetExceeded': return 'Budget exceeded'
        case 'skipped': return 'Nothing to do'
        default: return statusLabel(status as JobStatus)
    }
}

function threadPassBadgeClass(status: ThreadPassJobStatus): string {
    if (status === 'skipped') return 'badge badge-cancelled'
    return statusBadgeClass(status as JobStatus)
}

/** A budget-blocked or exhausted pass waits for an operator; nothing resumes it on its own. */
function canRestartThreadPass(pass: PullRequestViewThreadPass): boolean {
    return hasClientRole(pass.clientId, RoleLevel.User) &&
        (pass.status === 'failed' || pass.status === 'budgetHeld' || pass.status === 'budgetExceeded')
}

function threadPassBlockReason(pass: PullRequestViewThreadPass): string {
    if (pass.budgetBlockThresholdUsd == null) {
        // A refusal relayed from another replica names the stop without naming the cap behind it. The pass still
        // shows why it ended, because the row is terminal and only an operator restarts it.
        return pass.budgetBlockCapKind == null
            ? ''
            : 'A budget cap was reached; the cap details are unavailable. Restart it after freeing budget.'
    }

    const spent = formatCost(pass.budgetBlockSpentUsd, false)
    const cap = formatCost(pass.budgetBlockThresholdUsd, false)
    return `Stopped at ${spent} of a ${cap} cap. Restart it after freeing budget.`
}

// A restart belongs to the pull request and the client it was started for. When the tab shows another one before the
// restart answers, the answer changes nothing on screen.
async function restartThreadPass(threadPassId: string): Promise<void> {
    if (restartingThreadPassId.value) return
    const started = selection
    restartingThreadPassId.value = threadPassId
    threadPassError.value = ''
    try {
        await restartJob(threadPassId)
        if (started === selection) await load()
    } catch (err) {
        if (started === selection) threadPassError.value = err instanceof Error ? err.message : 'Failed to restart the thread pass.'
    } finally {
        if (started === selection) restartingThreadPassId.value = null
    }
}

defineExpose({ load })
</script>

<style scoped>
.reviews-tab {
    display: flex;
    flex-direction: column;
}

.clients-hint {
    margin: 0.75rem 0 0;
    color: var(--color-text-muted);
    font-size: 0.85rem;
}

.client-cell {
    font-weight: 600;
    font-size: 0.85rem;
}

.protocol-btn {
    margin-left: auto;
}

.protocol-missing {
    margin-left: auto;
    color: var(--color-text-muted);
    font-size: 0.85rem;
    cursor: help;
}

.details-btn {
    flex-shrink: 0;
}

.pager {
    display: flex;
    align-items: center;
    justify-content: flex-end;
    gap: 0.75rem;
    margin-top: 0.75rem;
}

.pager-label {
    color: var(--color-text-muted);
    font-size: 0.85rem;
}

.pr-header-card {
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: 0.5rem;
    padding: 1rem 1.25rem;
    margin-bottom: 1.25rem;
}

.pr-stat-strip {
    display: flex;
    flex-wrap: wrap;
    gap: 0.75rem;
}

.stat-pill {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    background: var(--color-surface-raised);
    border-radius: 0.375rem;
    padding: 0.35rem 0.75rem;
    font-size: 0.85rem;
}

.stat-label {
    color: var(--color-text-muted);
    font-size: 0.8rem;
}

.stat-value {
    font-weight: 600;
}

.fat-tokens {
    font-family: monospace;
}

.breakdown-section {
    margin-bottom: 1.25rem;
}

.section-card {
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: 0.5rem;
    padding: 1.25rem;
    margin-bottom: 1.25rem;
}

.section-title {
    margin: 0 0 1rem 0;
    font-size: 1rem;
    font-weight: 600;
}

.empty-state,
.empty-state-small,
.loading {
    color: var(--color-text-muted);
}

.jobs-list {
    display: flex;
    flex-direction: column;
    gap: 0.75rem;
}

.job-detail-item {
    border: 1px solid var(--color-border);
    border-radius: 0.5rem;
    overflow: hidden;
}

.job-summary-row {
    display: flex;
    align-items: center;
    gap: 0.75rem;
    padding: 0.75rem 1rem;
    cursor: pointer;
    list-style: none;
}

.job-summary-row::-webkit-details-marker {
    display: none;
}

.job-date,
.job-tokens,
.monospace-value,
.file-cell,
.date-cell {
    font-family: monospace;
}

.job-breakdown-content {
    padding: 0 1rem 1rem;
}

.section-hint {
    margin: -0.5rem 0 1rem 0;
    color: var(--color-text-muted);
    font-size: 0.85rem;
}

.thread-pass-row {
    border: 1px solid var(--color-border);
    border-radius: 0.5rem;
    cursor: default;
    flex-wrap: wrap;
}

.thread-pass-note {
    color: var(--color-text-muted);
    font-size: 0.85rem;
}

.detail-tabs {
    display: flex;
    gap: 0.5rem;
    margin-bottom: 1rem;
    flex-wrap: wrap;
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

.memory-table {
    width: 100%;
    border-collapse: collapse;
}

.memory-table th,
.memory-table td {
    padding: 0.65rem 0.5rem;
    border-bottom: 1px solid var(--color-border);
    text-align: left;
    vertical-align: top;
}

.summary-cell {
    max-width: 32rem;
}

.source-badge {
    display: inline-flex;
    align-items: center;
    padding: 0.2rem 0.5rem;
    border-radius: var(--radius-pill);
    font-size: 0.8rem;
}

.source-dismissed {
    background: var(--color-warning-soft);
    color: var(--color-warning);
}

.source-resolved {
    background: rgba(34, 197, 94, 0.15);
    color: var(--color-success);
}

.outcome-badge {
    display: inline-flex;
    align-items: center;
    padding: 0.2rem 0.5rem;
    border-radius: var(--radius-pill);
    font-size: 0.8rem;
    white-space: nowrap;
}

.outcome-rejected {
    background: var(--color-warning-soft);
    color: var(--color-warning);
}

.outcome-fixed {
    background: rgba(34, 197, 94, 0.15);
    color: var(--color-success);
}

.outcome-dismissed {
    background: rgba(139, 92, 246, 0.15);
    color: var(--color-outcome-dismissed);
}

.outcome-unknown {
    background: rgba(148, 163, 184, 0.15);
    color: var(--color-text-muted);
}

.error {
    color: var(--color-danger, var(--color-danger));
}

.error-row {
    display: flex;
    align-items: center;
    gap: 0.75rem;
    margin-bottom: 0.75rem;
}

.error-row .error {
    margin: 0;
}
</style>
