// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onBeforeUnmount, onMounted, ref, watch, type ComputedRef, type InjectionKey, type Ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { createAdminClient } from '@/services/api'
import { useSession } from '@/composables/useSession'
import { RoleLevel } from '@/composables/roles'
import type { components } from '@/services/generated/openapi'
import {
  applyRowDestinations,
  rowDestinations,
  rowDestinationsChanged,
  type FindingPostDestination,
  type FindingTypeDestinations,
} from './findingTypeDestinations'

const detailTabs = [
  'config',
  'crawl-configs',
  'mention-configs',
  'webhooks',
  'providers',
  'procursor',
  'ai',
  'chat',
  'chat-agents',
  'budget',
  'code-insights',
  'history',
  'dismissals',
  'prompt-overrides',
  'usage',
  'spend',
  'code-quality',
] as const

export type DetailTab = (typeof detailTabs)[number]

/** The language tag a client falls back to when none is stored. Mirrors the backend default. */
export const DEFAULT_OUTPUT_LANGUAGE = 'en'
const DEFAULT_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS = 80_000
export const MIN_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS = 1_000
export const MAX_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS = 100_000
export type ReviewPassEntry = components['schemas']['ReviewPassEntry']
export type CommentResolutionBehavior = components['schemas']['CommentResolutionBehavior']
export type BudgetConfig = components['schemas']['BudgetConfigDto']
export type ReviewAdmissionPolicy = components['schemas']['ReviewAdmissionPolicyDto']
export type CommentSeverity = components['schemas']['CommentSeverity']
export type FindingRiskSeverity = components['schemas']['FindingRiskSeverity']
export type FindingBadgeStyle = components['schemas']['FindingBadgeStyle']
export type { FindingPostDestination, FindingTypeDestinations } from './findingTypeDestinations'

type CopiedClientSettings = Pick<
  components['schemas']['ClientConfigurationCopyRequest'],
  'clientSettings' | 'budgetSettings' | 'codeInsightsSettings'
>

export interface ClientDetailDto {
  id: string
  displayName: string
  isActive: boolean
  createdAt: string
  defaultReviewPipelineProfileId?: string | null
  defaultReviewPipelineProfileUpdatedAtUtc?: string | null
  scmCommentPostingEnabled: boolean
  enableMultiPassUnion: boolean
  groupFileReviews?: boolean
  groupFileReviewMaxInputTokens?: number
  reviewEveryIncrementEnabled: boolean
  commentResolutionBehavior?: CommentResolutionBehavior | null
  includeLinkedItemsInContext: boolean
  outputLanguage?: string | null
  reviewPasses?: ReviewPassEntry[] | null
  /** The reasoning level of the baseline review pass, or null when none is set. */
  baselineReasoningLevel?: string | null
  budgetConfig?: BudgetConfig | null
  admissionPolicy?: ReviewAdmissionPolicy | null
  findingBadgeStyle?: FindingBadgeStyle | null
  minimumSeverityToPost?: CommentSeverity | null
  autoResolveSeverities?: CommentSeverity[] | null
  withholdOutOfScopeFindings?: boolean | null
  /** The lowest assessed risk a finding needs to be posted. Findings without a risk assessment are posted. */
  minimumRiskSeverityToPost?: FindingRiskSeverity | null
  /**
   * The destination per finding type, keyed by core type slug or by core type slug with a qualifier. A type without an
   * entry is posted as a comment.
   */
  findingTypeDestinations?: FindingTypeDestinations | null
  /** The largest number of findings posted as comments on one pull request, or null when the client has no limit. */
  maximumFindingsToPost?: number | null
  /** Core finding types whose key alone has the destination `reviewOnly`. Read only; the view writes the map. */
  withheldFindingTypes?: string[] | null
  codeInsightsCollectionEnabled?: boolean | null
  /** The tenant of the client; a platform administrator reads its content only during an elevation. */
  tenantId?: string | null
  tenantDisplayName?: string | null
}

export interface ReviewProfileCatalogItemDto {
  profileId: string
  displayName: string
  isDefault: boolean
}

export interface ClientReviewProfileDto {
  clientId: string
  defaultReviewPipelineProfileId: string
  source: 'systemDefault' | 'clientDefault'
  updatedAtUtc?: string | null
}

export interface ClientDetailViewModel {
  readonly name: 'useClientDetailViewModel'
  clientId: string
  client: Ref<ClientDetailDto | null>
  loading: Ref<boolean>
  notFound: Ref<boolean>
  loadError: Ref<boolean>
  saving: Ref<boolean>
  saveError: Ref<string>
  reviewPassesSaveError: Ref<string>
  admissionSaveError: Ref<string>
  showDeleteDialog: Ref<boolean>
  /** Seconds until the deletion is requested again while ProPR stops the work of the client, or null. */
  deletionWaitSeconds: Ref<number | null>
  deleteError: Ref<string>
  editedDisplayName: Ref<string>
  editedDefaultReviewPipelineProfileId: Ref<string>
  editedScmCommentPostingEnabled: Ref<boolean>
  editedEnableMultiPassUnion: Ref<boolean>
  editedGroupFileReviews: Ref<boolean>
  editedGroupFileReviewMaxInputTokens: Ref<number | string>
  groupFileReviewMaxInputTokensError: ComputedRef<string>
  editedReviewEveryIncrementEnabled: Ref<boolean>
  editedCommentResolutionBehavior: Ref<CommentResolutionBehavior>
  editedIncludeLinkedItemsInContext: Ref<boolean>
  editedOutputLanguage: Ref<string>
  editedReviewPasses: Ref<ReviewPassEntry[]>
  /** The edited baseline reasoning level, or null for none. */
  editedBaselineReasoningLevel: Ref<string | null>
  editedFindingBadgeStyle: Ref<FindingBadgeStyle>
  editedMinimumSeverityToPost: Ref<CommentSeverity>
  editedAutoResolveSeverities: Ref<CommentSeverity[]>
  editedWithholdOutOfScopeFindings: Ref<boolean>
  editedMinimumRiskSeverityToPost: Ref<FindingRiskSeverity>
  /** The edited destination of each row of the destination setting, keyed by the key the row writes. */
  editedFindingTypeDestinations: Ref<Record<string, FindingPostDestination>>
  /** The edited maximum number of findings to post. An empty field means no limit. */
  editedMaximumFindingsToPost: Ref<string>
  /** Why the edited maximum number of findings to post cannot be saved, or an empty string. */
  maximumFindingsToPostError: ComputedRef<string>
  editedCodeInsightsCollectionEnabled: Ref<boolean>
  editedMonthlyBudgetSoftCapUsd: Ref<string>
  editedMonthlyBudgetHardCapUsd: Ref<string>
  editedPullRequestBudgetSoftCapUsd: Ref<string>
  editedPullRequestBudgetHardCapUsd: Ref<string>
  editedIncrementBudgetSoftCapUsd: Ref<string>
  editedIncrementBudgetHardCapUsd: Ref<string>
  editedAdmissionMaxChangedFiles: Ref<string>
  editedAdmissionMaxChangedLines: Ref<string>
  editedAdmissionMaxDiffBytes: Ref<string>
  editedAdmissionMaxReviewsPerPullRequestPerHour: Ref<string>
  editedAdmissionMaxRepositoryMegabytes: Ref<string>
  reviewProfiles: Ref<ReviewProfileCatalogItemDto[]>
  clientReviewProfile: Ref<ClientReviewProfileDto | null>
  isProviderDetailOpen: Ref<boolean>
  isWebhookDetailOpen: Ref<boolean>
  isAiDetailOpen: Ref<boolean>
  canManageClient: ComputedRef<boolean>
  canViewClient: ComputedRef<boolean>
  availableTabs: ComputedRef<DetailTab[]>
  activeTab: Ref<DetailTab>
  providerUpgradeMessage: ComputedRef<string>
  isCrawlConfigsAvailable: ComputedRef<boolean>
  isBudgetingAvailable: ComputedRef<boolean>
  budgetingUpgradeMessage: ComputedRef<string>
  isCodeInsightsAvailable: ComputedRef<boolean>
  codeInsightsUpgradeMessage: ComputedRef<string>
  isUsageTabAvailable: ComputedRef<boolean>
  isProCursorAvailable: ComputedRef<boolean>
  loadClient: (copied?: CopiedClientSettings) => Promise<void>
  saveDisplayName: () => Promise<void>
  toggleStatus: () => Promise<void>
  saveAdvancedSettings: () => Promise<void>
  saveReviewPasses: () => Promise<void>
  saveReviewProfile: () => Promise<void>
  saveBudgetConfig: () => Promise<void>
  saveAdmissionPolicy: () => Promise<void>
  savePostConfiguration: () => Promise<void>
  saveCodeInsightsCollection: () => Promise<void>
  isAdvancedSettingsButtonEnabled: () => boolean
  isReviewPassesButtonEnabled: () => boolean
  isBudgetButtonEnabled: () => boolean
  isAdmissionButtonEnabled: () => boolean
  admissionPolicyError: ComputedRef<string>
  isReviewProfileButtonEnabled: () => boolean
  isPostConfigButtonEnabled: () => boolean
  handleDelete: () => Promise<void>
  handleOverviewNavigate: (tab: string) => void
}

/** Injection key so sub-tab components (e.g. ClientSystemTab) share the parent
 * view's single view-model instance instead of re-instantiating it. */
export const ClientDetailVmKey: InjectionKey<ClientDetailViewModel> = Symbol('clientDetailVm')

export interface ClientDetailService {
  getClient: (clientId: string) => Promise<{ data: ClientDetailDto | null; response?: Response | { status?: number; ok?: boolean } }>
  patchClient: (clientId: string, body: Record<string, unknown>) => Promise<{ data?: ClientDetailDto | null; error?: unknown; response?: Response | { status?: number; ok?: boolean } }>
  getReviewProfiles: () => Promise<{ data: { profiles: ReviewProfileCatalogItemDto[] } | null }>
  getClientReviewProfile: (clientId: string) => Promise<{ data: ClientReviewProfileDto | null }>
  putClientReviewProfile: (clientId: string, body: { defaultReviewPipelineProfileId: string | null }) => Promise<{ data: ClientReviewProfileDto }>
  deleteClient: (clientId: string) => Promise<ClientDeletionResponse>
}

/** The parts of the answer to a client deletion request that decide what the page does next. */
export interface ClientDeletionResponse {
  error?: unknown
  response?: { status?: number; headers?: { get: (name: string) => string | null } }
}

/** What the page does after a client deletion request. */
export type ClientDeletionStep =
  | { kind: 'deleted' }
  | { kind: 'waiting'; seconds: number }
  | { kind: 'failed'; message: string }

/** The wait before the next deletion request when a 409 answer names no wait. */
const DEFAULT_DELETION_WAIT_SECONDS = 60

/**
 * Reads the answer to a client deletion request. While ProPR stops the work of the client, the API answers 409
 * with the seconds to wait, and the page requests the deletion again after that time. A client that no longer
 * exists counts as deleted.
 */
export function clientDeletionStep(answer: ClientDeletionResponse): ClientDeletionStep {
  const status = answer.response?.status
  if (status === 204 || status === 404) {
    return { kind: 'deleted' }
  }

  if (status === 409) {
    const body = answer.error as { retryAfterSeconds?: unknown } | undefined
    const header = Number(answer.response?.headers?.get('Retry-After'))
    const seconds = [body?.retryAfterSeconds, header].find(isPositiveSeconds) ?? DEFAULT_DELETION_WAIT_SECONDS
    return { kind: 'waiting', seconds: Math.max(1, Math.ceil(seconds)) }
  }

  return { kind: 'failed', message: 'The client could not be deleted. Try again later.' }
}

/** Whether a wait from the body or the header of a deletion answer is a finite, positive number of seconds. */
function isPositiveSeconds(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value) && value > 0
}

export interface UseClientDetailViewModelOptions {
  clientDetailService?: Partial<ClientDetailService>
  autoLoad?: boolean
}

async function defaultGetClient(clientId: string) {
  return createAdminClient().GET('/clients/{clientId}', {
    params: { path: { clientId } },
  })
}

async function defaultPatchClient(clientId: string, body: Record<string, unknown>) {
  return createAdminClient().PATCH('/clients/{clientId}', {
    params: { path: { clientId } },
    body,
  })
}

async function defaultGetReviewProfiles() {
  return createAdminClient().GET('/admin/review-profiles', {})
}

async function defaultGetClientReviewProfile(clientId: string) {
  return createAdminClient().GET('/admin/clients/{clientId}/review-profile', {
    params: { path: { clientId } },
  })
}

async function defaultPutClientReviewProfile(clientId: string, body: { defaultReviewPipelineProfileId: string | null }) {
  return createAdminClient().PUT('/admin/clients/{clientId}/review-profile', {
    params: { path: { clientId } },
    body,
  })
}

async function defaultDeleteClient(clientId: string) {
  return createAdminClient().DELETE('/clients/{clientId}', {
    params: { path: { clientId } },
  })
}

function isDetailTab(value: string): value is DetailTab {
  return (detailTabs as readonly string[]).includes(value)
}

/** Normalizes a persisted review-pass list into a stable, ordinal-sorted list with
 * contiguous zero-based ordinals so the edited list and the server echo compare cleanly.
 * Each pass keeps its optional lens (null is an ordinary resample pass), optional scope
 * (null is the per-file default), and shadow flag so all three are sent to the server and
 * count toward the dirty check. Entries with an empty/missing configuredModelId are dropped
 * — a half-configured row is never sent to the server (which would reject it) and never
 * counts toward the dirty check. */
/** The all-zeros id the API sends for a pass that runs on a role: storage holds null, the contract cannot. */
const NO_CONFIGURED_MODEL_ID = '00000000-0000-0000-0000-000000000000'

function configuredModelIdOf(pass: ReviewPassEntry): string | undefined {
  const id = pass.configuredModelId ?? ''
  return id === '' || id === NO_CONFIGURED_MODEL_ID ? undefined : id
}

export function normalizeReviewPasses(passes: ReviewPassEntry[] | null | undefined): ReviewPassEntry[] {
  // A pass runs on EITHER a named logical model or a configured model, and a logical-model pass carries no
  // configured-model id at all. Keeping only the latter dropped every role-based pass on the way in and again on
  // the way out, so saving one looked like it worked and left the list empty.
  //
  // The id is omitted rather than sent empty when there is none: the field is a uuid on the wire, and an empty
  // string fails to parse as one — which rejects the WHOLE request body, surfacing as "The request field is
  // required" with nothing to say which field was at fault.
  return [...(passes ?? [])]
    .filter((pass) => configuredModelIdOf(pass) !== undefined || (pass.logicalModelName ?? '') !== '')
    .sort((left, right) => (left.ordinal ?? 0) - (right.ordinal ?? 0))
    .map((pass, index) => ({
      ordinal: index,
      configuredModelId: configuredModelIdOf(pass),
      logicalModelName: pass.logicalModelName ?? null,
      lens: pass.lens ?? null,
      scope: pass.scope ?? null,
      shadow: pass.shadow ?? false,
      reasoningLevel: pass.reasoningLevel ?? null,
    }))
}

/** Pulls a human-readable message out of an ASP.NET ValidationProblem body, preferring the specific
 * field error (e.g. the review-pass validation message) over the generic problem title. Falls back to
 * the supplied default when the body carries nothing useful. */
function extractValidationMessage(error: unknown, fallback: string): string {
  if (!error || typeof error !== 'object') {
    return fallback
  }

  const problem = error as { detail?: unknown; title?: unknown; errors?: Record<string, unknown> }

  if (typeof problem.detail === 'string' && problem.detail.trim().length > 0) {
    return problem.detail
  }

  if (problem.errors && typeof problem.errors === 'object') {
    for (const value of Object.values(problem.errors)) {
      if (Array.isArray(value) && typeof value[0] === 'string' && value[0].trim().length > 0) {
        return value[0]
      }
    }
  }

  if (typeof problem.title === 'string' && problem.title.trim().length > 0) {
    return problem.title
  }

  return fallback
}

/** True when a patch response did not yield a client to apply (network error, 4xx, or empty body).
 * Typed loosely so it accepts both the service-interface shape and openapi-fetch's raw response. */
function isFailedPatch(result: { data?: unknown; error?: unknown; response?: Response | { status?: number; ok?: boolean } }): boolean {
  return !!result.error || !result.data || result.response?.ok === false
}

/** Formats a stored numeric USD cap for a text input: null/undefined becomes an empty field ("no limit"). */
export function capToInput(value: number | null | undefined): string {
  return value == null ? '' : String(value)
}

/**
 * Parses a USD cap input back to a number, or null when blank ("no limit"). Accepts a number as well as a
 * string because a `<input type="number">` bound with v-model coerces its value to a number in the browser, so
 * an edited cap arrives here as a number rather than the string it started as.
 */
export function capFromInput(value: string | number | null | undefined): number | null {
  if (typeof value === 'number') {
    return Number.isFinite(value) ? value : null
  }
  const trimmed = (value ?? '').trim()
  return trimmed === '' ? null : Number(trimmed)
}

/** The largest review-admission bound the backend can store: the columns are nullable 32-bit integers. */
export const MAX_ADMISSION_BOUND = 2_147_483_647

/**
 * The message for the first review-admission bound the backend would refuse, or an empty string when every
 * bound is fine. A bound is a whole number between 1 and the largest 32-bit integer, and a blank field means no
 * bound. The number input's min and step attributes are hints the browser applies to a submitted form, and this
 * editor saves through a button, so a decimal or a negative value typed by hand reaches here. A value above the
 * 32-bit range is refused too: the backend rejects it, and one beyond JavaScript's safe-integer range would be
 * rounded before it is even sent.
 */
export function admissionBoundsError(bounds: readonly (readonly [string, string])[]): string {
  const invalid = bounds.find(([, value]) => {
    const bound = capFromInput(value)
    return bound !== null && (!Number.isSafeInteger(bound) || bound < 1 || bound > MAX_ADMISSION_BOUND)
  })
  return invalid === undefined
    ? ''
    : `${invalid[0]} must be a whole number between 1 and ${MAX_ADMISSION_BOUND}, or blank for no bound.`
}

/** The largest maximum number of findings to post that the backend can store: the column is a nullable 32-bit integer. */
export const MAX_FINDINGS_TO_POST = 2_147_483_647

/**
 * The message when the edited maximum number of findings to post is a value the backend refuses, or an empty string
 * when it can be saved. The limit is a whole number of at least 1, and an empty field means no limit.
 */
export function maximumFindingsToPostError(value: string | number | null | undefined): string {
  const limit = capFromInput(value)
  return limit !== null && (!Number.isSafeInteger(limit) || limit < 1 || limit > MAX_FINDINGS_TO_POST)
    ? `Maximum findings to post must be a whole number between 1 and ${MAX_FINDINGS_TO_POST}, or empty for no limit.`
    : ''
}

/** Two pass lists are equal when they carry the same ordered (configured-model id, logical model, lens, scope,
 * shadow, reasoning level) tuples. */
export function reviewPassesEqual(left: ReviewPassEntry[], right: ReviewPassEntry[]): boolean {
  if (left.length !== right.length) {
    return false
  }

  return left.every(
    (pass, index) =>
      (configuredModelIdOf(pass) ?? '') === (configuredModelIdOf(right[index] ?? {}) ?? '') &&
      (pass.logicalModelName ?? '') === (right[index]?.logicalModelName ?? '') &&
      (pass.lens ?? null) === (right[index]?.lens ?? null) &&
      (pass.scope ?? null) === (right[index]?.scope ?? null) &&
      (pass.shadow ?? false) === (right[index]?.shadow ?? false) &&
      (pass.reasoningLevel ?? null) === (right[index]?.reasoningLevel ?? null),
  )
}

/**
 * The baseline reasoning level for a client patch, or undefined to leave the field out. The patch keeps the stored
 * level when the field is absent and clears it for an empty value. A removed level is therefore sent as an empty
 * value, and the field is left out when no level is chosen and none is stored.
 */
export function baselineReasoningLevelPatch(edited: string | null, stored: string | null | undefined): string | undefined {
  if (edited) {
    return edited
  }

  return stored ? '' : undefined
}

/** Two severity sets are equal when they contain the same severities regardless of order (and ignoring duplicates). */
export function severitySetsEqual(left: CommentSeverity[], right: CommentSeverity[]): boolean {
  return stringSetsEqual(left, right)
}

/** Two sets are equal when they contain the same values regardless of order (and ignoring duplicates). */
export function stringSetsEqual(left: readonly string[], right: readonly string[]): boolean {
  const leftSet = new Set(left)
  const rightSet = new Set(right)
  if (leftSet.size !== rightSet.size) {
    return false
  }
  for (const value of leftSet) {
    if (!rightSet.has(value)) {
      return false
    }
  }
  return true
}

export function useClientDetailViewModel(options: UseClientDetailViewModelOptions = {}): ClientDetailViewModel {
  const router = useRouter()
  const route = useRoute()
  const { getCapability, hasClientRole, isProCursorConfigured } = useSession()
  const clientId = route.params.id as string
  const getClientFn = options.clientDetailService?.getClient ?? defaultGetClient
  const patchClientFn = options.clientDetailService?.patchClient ?? defaultPatchClient
  const getReviewProfilesFn = options.clientDetailService?.getReviewProfiles ?? defaultGetReviewProfiles
  const getClientReviewProfileFn = options.clientDetailService?.getClientReviewProfile ?? defaultGetClientReviewProfile
  const putClientReviewProfileFn = options.clientDetailService?.putClientReviewProfile ?? defaultPutClientReviewProfile
  const deleteClientFn = options.clientDetailService?.deleteClient ?? defaultDeleteClient
  const autoLoad = options.autoLoad ?? true

  const isProviderDetailOpen = ref(false)
  const isWebhookDetailOpen = ref(false)
  // True while the AI Providers tab owns the client sidebar; the tab emits it (see ClientAiConnectionsTab), so the
  // detail view hides its default navigation without checking which tab is active.
  const isAiDetailOpen = ref(false)
  const client = ref<ClientDetailDto | null>(null)
  const loading = ref(false)
  const notFound = ref(false)
  const loadError = ref(false)
  const saving = ref(false)
  const saveError = ref('')
  const reviewPassesSaveError = ref('')
  // The admission save has its own error because saveError is written by every other save on this page, and
  // reporting that shared value beside the admission fields attributes those failures to the review limits.
  const admissionSaveError = ref('')
  const showDeleteDialog = ref(false)
  const deletionWaitSeconds = ref<number | null>(null)
  const deleteError = ref('')
  let deletionRetry: ReturnType<typeof setTimeout> | undefined
  let unmounted = false
  const editedDisplayName = ref('')
  const editedDefaultReviewPipelineProfileId = ref('file-by-file-balanced')
  const editedScmCommentPostingEnabled = ref(true)
  const editedEnableMultiPassUnion = ref(false)
  const editedGroupFileReviews = ref(false)
  const editedGroupFileReviewMaxInputTokens = ref<number | string>(DEFAULT_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS)
  const groupFileReviewMaxInputTokensError = computed(() => {
    const limit = Number(editedGroupFileReviewMaxInputTokens.value)
    return Number.isInteger(limit)
      && limit >= MIN_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS
      && limit <= MAX_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS
      ? ''
      : 'Enter a whole number from 1,000 to 100,000.'
  })
  const editedReviewEveryIncrementEnabled = ref(false)
  const editedCommentResolutionBehavior = ref<CommentResolutionBehavior>('silent')
  const editedIncludeLinkedItemsInContext = ref(true)
  const editedOutputLanguage = ref(DEFAULT_OUTPUT_LANGUAGE)
  const editedReviewPasses = ref<ReviewPassEntry[]>([])
  const editedBaselineReasoningLevel = ref<string | null>(null)
  const editedFindingBadgeStyle = ref<FindingBadgeStyle>('shieldsIo')
  const editedMinimumSeverityToPost = ref<CommentSeverity>('info')
  const editedAutoResolveSeverities = ref<CommentSeverity[]>([])
  const editedWithholdOutOfScopeFindings = ref(false)
  const editedMinimumRiskSeverityToPost = ref<FindingRiskSeverity>('low')
  const editedFindingTypeDestinations = ref<Record<string, FindingPostDestination>>(rowDestinations({}))
  const editedMaximumFindingsToPost = ref('20')
  const editedCodeInsightsCollectionEnabled = ref(false)
  const editedMonthlyBudgetSoftCapUsd = ref('')
  const editedMonthlyBudgetHardCapUsd = ref('')
  const editedPullRequestBudgetSoftCapUsd = ref('')
  const editedPullRequestBudgetHardCapUsd = ref('')
  const editedIncrementBudgetSoftCapUsd = ref('')
  const editedIncrementBudgetHardCapUsd = ref('')
  const editedAdmissionMaxChangedFiles = ref('')
  const editedAdmissionMaxChangedLines = ref('')
  const editedAdmissionMaxDiffBytes = ref('')
  const editedAdmissionMaxReviewsPerPullRequestPerHour = ref('')
  const editedAdmissionMaxRepositoryMegabytes = ref('')
  const reviewProfiles = ref<ReviewProfileCatalogItemDto[]>([])
  const clientReviewProfile = ref<ClientReviewProfileDto | null>(null)

  const canManageClient = computed(() => hasClientRole(clientId, 1))
  const canViewClient = computed(() => hasClientRole(clientId, RoleLevel.Viewer))
  const isProCursorTokenUsageReportingEnabled =
    import.meta.env.VITE_FEATURE_PROCURSOR_TOKEN_USAGE_REPORTING !== 'false'
  const providerUpgradeMessage = computed(
    () => getCapability('multiple-scm-providers')?.message ?? '',
  )
  const crawlConfigsCapability = computed(() => getCapability('crawl-configs'))
  const isCrawlConfigsAvailable = computed(
    () => crawlConfigsCapability.value?.isAvailable === true,
  )
  const budgetingCapability = computed(() => getCapability('budgeting'))
  const isBudgetingAvailable = computed(() => budgetingCapability.value?.isAvailable === true)
  const budgetingUpgradeMessage = computed(() => budgetingCapability.value?.message ?? '')
  const codeInsightsCapability = computed(() => getCapability('code-insights'))
  const isCodeInsightsAvailable = computed(
    () => codeInsightsCapability.value?.isAvailable === true,
  )
  const codeInsightsUpgradeMessage = computed(() => codeInsightsCapability.value?.message ?? '')
  const isUsageTabAvailable = computed(() => isProCursorTokenUsageReportingEnabled)
  // An installation without ProCursor has no ProCursor tab. A link to that tab opens the default tab of the page.
  const isProCursorAvailable = computed(() => isProCursorConfigured.value)
  const availableTabs = computed<DetailTab[]>(() => {
    const tabs: DetailTab[] = ['history']

    if (canManageClient.value) {
      return detailTabs.filter((tab) => tab !== 'procursor' || isProCursorAvailable.value)
    }

    if (isUsageTabAvailable.value) {
      tabs.push('usage')
    }

    return tabs
  })
  const defaultDetailTab = computed<DetailTab>(() =>
    canManageClient.value ? 'config' : 'history',
  )
  const activeTab = ref<DetailTab>(defaultDetailTab.value)

  function applyClient(
    nextClient: ClientDetailDto | null | undefined,
    copied?: CopiedClientSettings,
    compareWith?: ClientDetailDto,
  ): void {
    // A failed save (e.g. a 400) resolves with `data === undefined` under openapi-fetch. Never assign a
    // falsy client: doing so corrupts `client.value` and the next render dereferences `client.value.…`,
    // blanking the whole page. Callers that see no data surface an error and skip this apply.
    if (!nextClient) {
      return
    }

    // A save compares drafts with the values already stored or sent in that request.
    // Drafts that differ represent edits that this response should preserve.
    const applyDraft = <T>(
      edited: Ref<T>,
      read: (source: ClientDetailDto) => T,
      equal: (left: T, right: T) => boolean = Object.is,
    ): void => {
      if (!compareWith || equal(edited.value, read(compareWith))) {
        edited.value = read(nextClient)
      }
    }

    client.value = nextClient
    if (!copied) {
      applyDraft(editedDisplayName, source => source.displayName)
    }
    if (!copied || copied.clientSettings) {
      if (!compareWith) {
        editedDefaultReviewPipelineProfileId.value = nextClient.defaultReviewPipelineProfileId ?? 'file-by-file-balanced'
      }
      applyDraft(editedScmCommentPostingEnabled, source => Boolean(source.scmCommentPostingEnabled))
      applyDraft(editedEnableMultiPassUnion, source => Boolean(source.enableMultiPassUnion))
      applyDraft(editedGroupFileReviews, source => Boolean(source.groupFileReviews))
      applyDraft(
        editedGroupFileReviewMaxInputTokens,
        source => source.groupFileReviewMaxInputTokens ?? DEFAULT_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS,
        (edited, expected) => Number(edited) === expected,
      )
      applyDraft(editedReviewEveryIncrementEnabled, source => Boolean(source.reviewEveryIncrementEnabled))
      applyDraft(editedCommentResolutionBehavior, source => source.commentResolutionBehavior ?? 'silent')
      applyDraft(editedIncludeLinkedItemsInContext, source => Boolean(source.includeLinkedItemsInContext))
      applyDraft(
        editedOutputLanguage,
        source => source.outputLanguage || DEFAULT_OUTPUT_LANGUAGE,
        (edited, expected) => {
          const language = edited.trim()
          return language === expected || (language === '' && compareWith?.outputLanguage === '')
        },
      )
      applyDraft(editedBaselineReasoningLevel, source => source.baselineReasoningLevel || null)
      applyDraft(
        editedReviewPasses,
        source => normalizeReviewPasses(source.reviewPasses),
        (edited, expected) => reviewPassesEqual(normalizeReviewPasses(edited), expected),
      )
      applyDraft(editedFindingBadgeStyle, source => source.findingBadgeStyle ?? 'shieldsIo')
      applyDraft(editedMinimumSeverityToPost, source => source.minimumSeverityToPost ?? 'info')
      applyDraft(editedAutoResolveSeverities, source => [...(source.autoResolveSeverities ?? [])], severitySetsEqual)
      applyDraft(editedWithholdOutOfScopeFindings, source => Boolean(source.withholdOutOfScopeFindings))
      applyDraft(editedMinimumRiskSeverityToPost, source => source.minimumRiskSeverityToPost ?? 'low')
      applyDraft(
        editedFindingTypeDestinations,
        source => rowDestinations(source.findingTypeDestinations),
        (edited, expected) => !rowDestinationsChanged(expected, edited),
      )
      applyDraft(editedMaximumFindingsToPost, source => capToInput(source.maximumFindingsToPost))
      applyDraft(editedAdmissionMaxChangedFiles, source => capToInput(source.admissionPolicy?.maxChangedFiles))
      applyDraft(editedAdmissionMaxChangedLines, source => capToInput(source.admissionPolicy?.maxChangedLines))
      applyDraft(editedAdmissionMaxDiffBytes, source => capToInput(source.admissionPolicy?.maxDiffBytes))
      applyDraft(editedAdmissionMaxReviewsPerPullRequestPerHour, source => capToInput(source.admissionPolicy?.maxReviewsPerPullRequestPerHour))
      applyDraft(editedAdmissionMaxRepositoryMegabytes, source => capToInput(source.admissionPolicy?.maxRepositoryMegabytes))
    }
    if (!copied || copied.budgetSettings) {
      applyDraft(editedMonthlyBudgetSoftCapUsd, source => capToInput(source.budgetConfig?.monthlySoftCapUsd))
      applyDraft(editedMonthlyBudgetHardCapUsd, source => capToInput(source.budgetConfig?.monthlyHardCapUsd))
      applyDraft(editedPullRequestBudgetSoftCapUsd, source => capToInput(source.budgetConfig?.pullRequestSoftCapUsd))
      applyDraft(editedPullRequestBudgetHardCapUsd, source => capToInput(source.budgetConfig?.pullRequestHardCapUsd))
      applyDraft(editedIncrementBudgetSoftCapUsd, source => capToInput(source.budgetConfig?.incrementSoftCapUsd))
      applyDraft(editedIncrementBudgetHardCapUsd, source => capToInput(source.budgetConfig?.incrementHardCapUsd))
    }
    if (!copied || copied.codeInsightsSettings) {
      applyDraft(editedCodeInsightsCollectionEnabled, source => Boolean(source.codeInsightsCollectionEnabled))
    }
  }

  function applyClientReviewProfile(nextProfile: ClientReviewProfileDto): void {
    clientReviewProfile.value = nextProfile
    editedDefaultReviewPipelineProfileId.value = nextProfile.defaultReviewPipelineProfileId
  }

  function syncActiveTabFromRoute() {
    const requestedTab =
      typeof route.query?.tab === 'string' ? route.query.tab : null
    if (
      requestedTab &&
      isDetailTab(requestedTab) &&
      availableTabs.value.includes(requestedTab)
    ) {
      activeTab.value = requestedTab
      return
    }

    // A link to a tab the page does not offer, such as the ProCursor tab of an installation without ProCursor, opens
    // the default tab, and the address then names the tab that is shown.
    activeTab.value = defaultDetailTab.value
    if (requestedTab) {
      syncRouteToTab(activeTab.value)
    }
  }

  // Writes the shown tab into the address. The System tab has no query parameter. Replacing the address adds no
  // history entry.
  function syncRouteToTab(tab: DetailTab) {
    const nextTab = tab === 'config' ? undefined : tab
    const currentTab =
      typeof route.query?.tab === 'string' ? route.query.tab : undefined

    if (currentTab === nextTab) {
      return
    }

    const nextQuery = { ...(route.query ?? {}) }
    if (nextTab) {
      nextQuery.tab = nextTab
    } else {
      delete nextQuery.tab
    }

    if (typeof router.replace === 'function') {
      router.replace({ query: nextQuery })
      return
    }

    router.push({ query: nextQuery })
  }

  syncActiveTabFromRoute()

  async function loadClient(copied?: CopiedClientSettings): Promise<void> {
    loading.value = true
    notFound.value = false
    loadError.value = false
    try {
      const { data, response } = await getClientFn(clientId)
      if (response && (response as Response).status === 404) {
        notFound.value = true
        router.push({ name: 'clients' })
        return
      }
      if (!data) {
        // A non-404 error response — openapi-fetch resolves non-2xx with data: undefined rather than
        // throwing — is a load failure, not a missing record. Surface it and keep the user on the page
        // instead of masquerading as "not found" and redirecting away.
        loadError.value = true
        return
      }
      applyClient(data as ClientDetailDto, copied)
      if (copied && !copied.clientSettings) {
        return
      }

      const [catalogResult, profileResult] = await Promise.allSettled([
        getReviewProfilesFn(),
        getClientReviewProfileFn(clientId),
      ])

      reviewProfiles.value = catalogResult.status === 'fulfilled'
        ? (catalogResult.value.data?.profiles ?? []) as ReviewProfileCatalogItemDto[]
        : []

      if (profileResult.status === 'fulfilled' && profileResult.value.data) {
        applyClientReviewProfile(profileResult.value.data as ClientReviewProfileDto)
      }
    } catch {
      // Network/transport failure (or a thrown non-2xx) — a load error, not a missing record. Do not
      // redirect: keep the user on the page so a retry is possible.
      loadError.value = true
    } finally {
      loading.value = false
    }
  }

  if (autoLoad) {
    onMounted(loadClient)
  }

  watch(
    () => route.query?.tab,
    () => {
      syncActiveTabFromRoute()
    },
  )

  watch(availableTabs, () => {
    if (!availableTabs.value.includes(activeTab.value)) {
      activeTab.value = defaultDetailTab.value
    }
  })

  watch(activeTab, syncRouteToTab)

  function handleOverviewNavigate(tab: string) {
    if (!isDetailTab(tab)) {
      return
    }

    if (
      !availableTabs.value.includes(tab) ||
      (tab === 'usage' && !isUsageTabAvailable.value)
    ) {
      return
    }

    activeTab.value = tab
  }

  async function saveDisplayName() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    saveError.value = ''
    try {
      const result = await patchClientFn(clientId, { displayName: editedDisplayName.value })
      if (isFailedPatch(result)) {
        saveError.value = extractValidationMessage(result.error, 'Failed to save.')
        return
      }
      applyClient(result.data as ClientDetailDto | null | undefined)
    } catch {
      saveError.value = 'Failed to save.'
    } finally {
      saving.value = false
    }
  }

  async function toggleStatus() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    saveError.value = ''
    try {
      const result = await patchClientFn(clientId, { isActive: !client.value.isActive })
      if (isFailedPatch(result)) {
        saveError.value = extractValidationMessage(result.error, 'Failed to update status.')
        return
      }
      applyClient(result.data as ClientDetailDto | null | undefined)
    } catch {
      saveError.value = 'Failed to update status.'
    } finally {
      saving.value = false
    }
  }

  async function saveReviewSettings(
    previousClient: ClientDetailDto,
    patchBody: Partial<ClientDetailDto>,
    settingsError: Ref<string>,
  ): Promise<void> {
    const saveFailed = 'Failed to save the client settings.'
    const compareWith = { ...previousClient, ...patchBody }
    saving.value = true
    settingsError.value = ''
    try {
      const result = await patchClientFn(clientId, { ...patchBody })
      if (isFailedPatch(result)) {
        settingsError.value = extractValidationMessage(result.error, saveFailed)
        return
      }

      applyClient(result.data as ClientDetailDto, undefined, compareWith)
    } catch (error) {
      console.error('Saving the client settings failed before the request completed.', error)
      settingsError.value = saveFailed
    } finally {
      saving.value = false
    }
  }

  async function saveAdvancedSettings() {
    if (!canManageClient.value || !client.value || saving.value || groupFileReviewMaxInputTokensError.value) return

    const patchBody: Partial<ClientDetailDto> = {
      scmCommentPostingEnabled: editedScmCommentPostingEnabled.value,
      enableMultiPassUnion: editedEnableMultiPassUnion.value,
      reviewEveryIncrementEnabled: editedReviewEveryIncrementEnabled.value,
      commentResolutionBehavior: editedCommentResolutionBehavior.value,
      includeLinkedItemsInContext: editedIncludeLinkedItemsInContext.value,
      outputLanguage: editedOutputLanguage.value.trim(),
    }

    if (editedGroupFileReviews.value !== Boolean(client.value.groupFileReviews)) {
      patchBody.groupFileReviews = editedGroupFileReviews.value
    }

    const groupFileReviewMaxInputTokens = Number(editedGroupFileReviewMaxInputTokens.value)
    if (groupFileReviewMaxInputTokens !== (client.value.groupFileReviewMaxInputTokens ?? DEFAULT_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS)) {
      patchBody.groupFileReviewMaxInputTokens = groupFileReviewMaxInputTokens
    }

    const baselineReasoningLevel = baselineReasoningLevelPatch(
      editedBaselineReasoningLevel.value,
      client.value.baselineReasoningLevel,
    )
    if (baselineReasoningLevel !== undefined) {
      patchBody.baselineReasoningLevel = baselineReasoningLevel
    }

    await saveReviewSettings(client.value, patchBody, saveError)
  }

  async function saveReviewPasses() {
    if (!canManageClient.value || !client.value || saving.value) return

    const reviewPasses = normalizeReviewPasses(editedReviewPasses.value)
    if (reviewPassesEqual(reviewPasses, normalizeReviewPasses(client.value.reviewPasses))) return

    await saveReviewSettings(client.value, { reviewPasses }, reviewPassesSaveError)
  }

  function currentEditedBudgetConfig(): BudgetConfig {
    return {
      monthlySoftCapUsd: capFromInput(editedMonthlyBudgetSoftCapUsd.value),
      monthlyHardCapUsd: capFromInput(editedMonthlyBudgetHardCapUsd.value),
      pullRequestSoftCapUsd: capFromInput(editedPullRequestBudgetSoftCapUsd.value),
      pullRequestHardCapUsd: capFromInput(editedPullRequestBudgetHardCapUsd.value),
      incrementSoftCapUsd: capFromInput(editedIncrementBudgetSoftCapUsd.value),
      incrementHardCapUsd: capFromInput(editedIncrementBudgetHardCapUsd.value),
    }
  }

  function currentEditedAdmissionPolicy(): ReviewAdmissionPolicy {
    return {
      maxChangedFiles: capFromInput(editedAdmissionMaxChangedFiles.value),
      maxChangedLines: capFromInput(editedAdmissionMaxChangedLines.value),
      maxDiffBytes: capFromInput(editedAdmissionMaxDiffBytes.value),
      maxReviewsPerPullRequestPerHour: capFromInput(editedAdmissionMaxReviewsPerPullRequestPerHour.value),
      maxRepositoryMegabytes: capFromInput(editedAdmissionMaxRepositoryMegabytes.value),
    }
  }

  async function saveAdmissionPolicy() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    admissionSaveError.value = ''
    try {
      // Patched as a whole, so a blank field clears that bound.
      const result = await patchClientFn(clientId, { admissionPolicy: currentEditedAdmissionPolicy() })
      if (isFailedPatch(result)) {
        admissionSaveError.value = extractValidationMessage(result.error, 'Failed to save the review limits.')
        return
      }
      applyClient(result.data as ClientDetailDto | null | undefined)
    } catch {
      admissionSaveError.value = 'Failed to save the review limits.'
    } finally {
      saving.value = false
    }
  }

  const admissionPolicyError = computed(() =>
    admissionBoundsError([
      ['Changed files per review', editedAdmissionMaxChangedFiles.value],
      ['Changed lines per review', editedAdmissionMaxChangedLines.value],
      ['Diff size per review', editedAdmissionMaxDiffBytes.value],
      ['Reviews per pull request per hour', editedAdmissionMaxReviewsPerPullRequestPerHour.value],
      ['Repository size', editedAdmissionMaxRepositoryMegabytes.value],
    ]),
  )

  function isAdmissionButtonEnabled(): boolean {
    if (saving.value || client.value === null || !canManageClient.value || admissionPolicyError.value !== '') {
      return false
    }
    const stored = client.value.admissionPolicy ?? {}
    const edited = currentEditedAdmissionPolicy()
    return (
      edited.maxChangedFiles !== (stored.maxChangedFiles ?? null) ||
      edited.maxChangedLines !== (stored.maxChangedLines ?? null) ||
      edited.maxDiffBytes !== (stored.maxDiffBytes ?? null) ||
      edited.maxReviewsPerPullRequestPerHour !== (stored.maxReviewsPerPullRequestPerHour ?? null) ||
      edited.maxRepositoryMegabytes !== (stored.maxRepositoryMegabytes ?? null)
    )
  }

  async function saveBudgetConfig() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    saveError.value = ''
    try {
      // The budget config is patched as a whole, so a blank field (null) clears that individual cap.
      const result = await patchClientFn(clientId, { budgetConfig: currentEditedBudgetConfig() })
      if (isFailedPatch(result)) {
        saveError.value = extractValidationMessage(result.error, 'Failed to save budget.')
        return
      }
      applyClient(result.data as ClientDetailDto | null | undefined)
    } catch {
      saveError.value = 'Failed to save budget.'
    } finally {
      saving.value = false
    }
  }

  async function savePostConfiguration() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    saveError.value = ''
    try {
      // All publication controls share one save operation.
      const result = await patchClientFn(clientId, {
        findingBadgeStyle: editedFindingBadgeStyle.value,
        minimumSeverityToPost: editedMinimumSeverityToPost.value,
        autoResolveSeverities: editedAutoResolveSeverities.value,
        withholdOutOfScopeFindings: editedWithholdOutOfScopeFindings.value,
        minimumRiskSeverityToPost: editedMinimumRiskSeverityToPost.value,
        findingTypeDestinations: applyRowDestinations(
          client.value.findingTypeDestinations,
          editedFindingTypeDestinations.value,
        ),
        // The limit is sent only when it changed, because the value null removes the limit and a client read without
        // the field would otherwise lose its limit on every save. An empty field is sent as null.
        ...(maximumFindingsToPostChanged(client.value)
          ? { maximumFindingsToPost: capFromInput(editedMaximumFindingsToPost.value) }
          : {}),
      })
      if (isFailedPatch(result)) {
        saveError.value = extractValidationMessage(result.error, 'Failed to save post configuration.')
        return
      }
      applyClient(result.data as ClientDetailDto | null | undefined)
    } catch {
      saveError.value = 'Failed to save post configuration.'
    } finally {
      saving.value = false
    }
  }

  async function saveCodeInsightsCollection() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    saveError.value = ''
    try {
      // Opting in starts forward-only collection; opting out stops further collection and leaves what was
      // already collected to the retention window. The commercial gate is enforced server-side regardless of
      // this flag, so a client on Community can hold it set and still collect nothing.
      const result = await patchClientFn(clientId, {
        codeInsightsCollectionEnabled: editedCodeInsightsCollectionEnabled.value,
      })
      if (isFailedPatch(result)) {
        saveError.value = extractValidationMessage(result.error, 'Failed to save the Code Insights setting.')
        return
      }
      applyClient(result.data as ClientDetailDto | null | undefined)
    } catch {
      saveError.value = 'Failed to save the Code Insights setting.'
    } finally {
      saving.value = false
    }
  }

  async function saveReviewProfile() {
    if (!canManageClient.value || !client.value) return
    saving.value = true
    saveError.value = ''
    try {
      const requestedProfileId = reviewProfiles.value.some((profile) => profile.profileId === editedDefaultReviewPipelineProfileId.value)
        ? editedDefaultReviewPipelineProfileId.value
        : null
      const { data } = await putClientReviewProfileFn(clientId, {
        defaultReviewPipelineProfileId: requestedProfileId,
      })
      applyClientReviewProfile(data as ClientReviewProfileDto)
      client.value = {
        ...client.value,
        defaultReviewPipelineProfileId: (data as ClientReviewProfileDto).defaultReviewPipelineProfileId,
        defaultReviewPipelineProfileUpdatedAtUtc: (data as ClientReviewProfileDto).updatedAtUtc ?? null,
      }
    } catch {
      saveError.value = 'Failed to save review profile.'
    } finally {
      saving.value = false
    }
  }

  function isAdvancedSettingsButtonEnabled(): boolean {
    return (
      !saving.value &&
      client.value !== null &&
      !groupFileReviewMaxInputTokensError.value &&
      (
        editedScmCommentPostingEnabled.value !== Boolean(client.value.scmCommentPostingEnabled) ||
        editedEnableMultiPassUnion.value !== Boolean(client.value.enableMultiPassUnion) ||
        editedGroupFileReviews.value !== Boolean(client.value.groupFileReviews) ||
        Number(editedGroupFileReviewMaxInputTokens.value) !== (client.value.groupFileReviewMaxInputTokens ?? DEFAULT_GROUP_FILE_REVIEW_MAX_INPUT_TOKENS) ||
        editedReviewEveryIncrementEnabled.value !== Boolean(client.value.reviewEveryIncrementEnabled) ||
        editedCommentResolutionBehavior.value !== (client.value.commentResolutionBehavior ?? 'silent') ||
        editedIncludeLinkedItemsInContext.value !== Boolean(client.value.includeLinkedItemsInContext) ||
        editedOutputLanguage.value.trim() !== (client.value.outputLanguage || DEFAULT_OUTPUT_LANGUAGE) ||
        editedBaselineReasoningLevel.value !== (client.value.baselineReasoningLevel ?? null)
      )
    )
  }

  function isReviewPassesButtonEnabled(): boolean {
    return !saving.value && client.value !== null
      && !reviewPassesEqual(
        normalizeReviewPasses(editedReviewPasses.value),
        normalizeReviewPasses(client.value.reviewPasses),
      )
  }

  function isBudgetButtonEnabled(): boolean {
    if (saving.value || client.value === null) {
      return false
    }
    const stored = client.value.budgetConfig ?? {}
    const edited = currentEditedBudgetConfig()
    return (
      edited.monthlySoftCapUsd !== (stored.monthlySoftCapUsd ?? null) ||
      edited.monthlyHardCapUsd !== (stored.monthlyHardCapUsd ?? null) ||
      edited.pullRequestSoftCapUsd !== (stored.pullRequestSoftCapUsd ?? null) ||
      edited.pullRequestHardCapUsd !== (stored.pullRequestHardCapUsd ?? null) ||
      edited.incrementSoftCapUsd !== (stored.incrementSoftCapUsd ?? null) ||
      edited.incrementHardCapUsd !== (stored.incrementHardCapUsd ?? null)
    )
  }

  function isReviewProfileButtonEnabled(): boolean {
    return (
      !saving.value &&
      clientReviewProfile.value !== null &&
      editedDefaultReviewPipelineProfileId.value !== clientReviewProfile.value.defaultReviewPipelineProfileId
    )
  }

  const maximumFindingsToPostErrorMessage = computed(() => maximumFindingsToPostError(editedMaximumFindingsToPost.value))

  function maximumFindingsToPostChanged(stored: ClientDetailDto): boolean {
    return capFromInput(editedMaximumFindingsToPost.value) !== (stored.maximumFindingsToPost ?? null)
  }

  function isPostConfigButtonEnabled(): boolean {
    return (
      !saving.value &&
      client.value !== null &&
      maximumFindingsToPostErrorMessage.value === '' &&
      (
        editedFindingBadgeStyle.value !== (client.value.findingBadgeStyle ?? 'shieldsIo') ||
        editedMinimumSeverityToPost.value !== (client.value.minimumSeverityToPost ?? 'info') ||
        !severitySetsEqual(editedAutoResolveSeverities.value, client.value.autoResolveSeverities ?? []) ||
        editedWithholdOutOfScopeFindings.value !== Boolean(client.value.withholdOutOfScopeFindings) ||
        editedMinimumRiskSeverityToPost.value !== (client.value.minimumRiskSeverityToPost ?? 'low') ||
        rowDestinationsChanged(client.value.findingTypeDestinations, editedFindingTypeDestinations.value) ||
        maximumFindingsToPostChanged(client.value)
      )
    )
  }

  async function handleDelete() {
    if (!canManageClient.value) return
    showDeleteDialog.value = false
    deleteError.value = ''
    clearTimeout(deletionRetry)
    let step: ClientDeletionStep
    try {
      step = clientDeletionStep(await deleteClientFn(clientId))
    } catch {
      step = clientDeletionStep({})
    }

    // An answer that arrives after the page was closed starts no further request and does not navigate.
    if (unmounted) return

    if (step.kind === 'deleted') {
      deletionWaitSeconds.value = null
      router.push({ name: 'clients' })
    } else if (step.kind === 'waiting') {
      deletionWaitSeconds.value = step.seconds
      deletionRetry = setTimeout(() => void handleDelete(), step.seconds * 1000)
    } else {
      deletionWaitSeconds.value = null
      deleteError.value = step.message
    }
  }

  // The page requests the deletion again only while it is open. A client left behind stays deactivated, and the
  // next deletion request continues where this one stopped.
  onBeforeUnmount(() => {
    unmounted = true
    clearTimeout(deletionRetry)
  })

  return {
    name: 'useClientDetailViewModel',
    clientId,
    client,
    loading,
    notFound,
    loadError,
    saving,
    saveError,
    reviewPassesSaveError,
    admissionSaveError,
    showDeleteDialog,
    deletionWaitSeconds,
    deleteError,
    editedDisplayName,
    editedDefaultReviewPipelineProfileId,
    editedScmCommentPostingEnabled,
    editedEnableMultiPassUnion,
    editedGroupFileReviews,
    editedGroupFileReviewMaxInputTokens,
    groupFileReviewMaxInputTokensError,
    editedReviewEveryIncrementEnabled,
    editedCommentResolutionBehavior,
    editedIncludeLinkedItemsInContext,
    editedOutputLanguage,
    editedReviewPasses,
    editedBaselineReasoningLevel,
    editedFindingBadgeStyle,
    editedMinimumSeverityToPost,
    editedAutoResolveSeverities,
    editedWithholdOutOfScopeFindings,
    editedMinimumRiskSeverityToPost,
    editedFindingTypeDestinations,
    editedMaximumFindingsToPost,
    maximumFindingsToPostError: maximumFindingsToPostErrorMessage,
    editedCodeInsightsCollectionEnabled,
    editedMonthlyBudgetSoftCapUsd,
    editedMonthlyBudgetHardCapUsd,
    editedPullRequestBudgetSoftCapUsd,
    editedPullRequestBudgetHardCapUsd,
    editedIncrementBudgetSoftCapUsd,
    editedIncrementBudgetHardCapUsd,
    editedAdmissionMaxChangedFiles,
    editedAdmissionMaxChangedLines,
    editedAdmissionMaxDiffBytes,
    editedAdmissionMaxReviewsPerPullRequestPerHour,
    editedAdmissionMaxRepositoryMegabytes,
    reviewProfiles,
    clientReviewProfile,
    isProviderDetailOpen,
    isWebhookDetailOpen,
    isAiDetailOpen,
    canManageClient,
    canViewClient,
    availableTabs,
    activeTab,
    providerUpgradeMessage,
    isCrawlConfigsAvailable,
    isBudgetingAvailable,
    isCodeInsightsAvailable,
    codeInsightsUpgradeMessage,
    budgetingUpgradeMessage,
    isUsageTabAvailable,
    isProCursorAvailable,
    loadClient,
    saveDisplayName,
    toggleStatus,
    saveAdvancedSettings,
    saveReviewPasses,
    saveReviewProfile,
    saveBudgetConfig,
    saveAdmissionPolicy,
    savePostConfiguration,
    saveCodeInsightsCollection,
    isAdvancedSettingsButtonEnabled,
    isReviewPassesButtonEnabled,
    isBudgetButtonEnabled,
    isAdmissionButtonEnabled,
    admissionPolicyError,
    isReviewProfileButtonEnabled,
    isPostConfigButtonEnabled,
    handleDelete,
    handleOverviewNavigate,
  }
}
