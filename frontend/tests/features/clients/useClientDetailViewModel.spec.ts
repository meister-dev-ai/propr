// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent } from 'vue'

const mockGet = vi.fn()
const mockPatch = vi.fn()
const mockPut = vi.fn()
const mockDelete = vi.fn()
const mockRouterPush = vi.fn()
const mockRouterReplace = vi.fn()
const mockRoute = {
  params: { id: 'client-1' },
  query: {} as Record<string, string>,
}
const hasClientRoleMock = vi.fn((_clientId: string, minRole: 0 | 1) => minRole <= 1)
const getCapabilityMock = vi.fn((key: string) => ({ key, isAvailable: true, message: null }))
const sessionState = vi.hoisted(() => ({ proCursorConfigured: true }))

vi.mock('vue-router', () => ({
  useRouter: () => ({ push: mockRouterPush, replace: mockRouterReplace }),
  useRoute: () => mockRoute,
}))

vi.mock('@/services/api', () => ({
  createAdminClient: () => ({ GET: mockGet, PATCH: mockPatch, PUT: mockPut, DELETE: mockDelete }),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: hasClientRoleMock,
    getCapability: getCapabilityMock,
    isProCursorConfigured: {
      get value() {
        return sessionState.proCursorConfigured
      },
    },
  }),
}))

import { useClientDetailViewModel } from '@/features/clients/view-models/useClientDetailViewModel'

const sampleClient = {
  id: 'client-1',
  displayName: 'Acme Review Team',
  isActive: true,
  createdAt: '2026-04-25T10:00:00Z',
  defaultReviewPipelineProfileId: 'file-by-file-balanced',
  defaultReviewPipelineProfileUpdatedAtUtc: null,
  scmCommentPostingEnabled: true,
  enableMultiPassUnion: false,
  reviewEveryIncrementEnabled: false,
  includeLinkedItemsInContext: true,
}

const sampleReviewProfiles = {
  profiles: [
    { profileId: 'file-by-file-calm', displayName: 'Calm', isDefault: false },
    { profileId: 'file-by-file-balanced', displayName: 'Balanced', isDefault: true },
    { profileId: 'file-by-file-assertive', displayName: 'Assertive', isDefault: false },
  ],
}

const sampleClientReviewProfile = {
  clientId: 'client-1',
  defaultReviewPipelineProfileId: 'file-by-file-balanced',
  source: 'systemDefault' as const,
  updatedAtUtc: null,
}

describe('useClientDetailViewModel (FR-007, FR-008, FR-012)', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    mockRoute.query = {}
    sessionState.proCursorConfigured = true
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: 0 | 1) => minRole <= 1)
    getCapabilityMock.mockImplementation((key: string) => ({ key, isAvailable: true, message: null }))
    mockGet.mockReset()
    mockGet
      .mockResolvedValueOnce({ data: sampleClient, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
    mockPatch.mockResolvedValue({ data: sampleClient, response: { ok: true } })
    mockPut.mockResolvedValue({ data: sampleClientReviewProfile, response: { ok: true } })
    mockDelete.mockResolvedValue({ response: { ok: true } })
  })

  it('loads the client on mount and initializes editable fields', async () => {
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    expect(mockGet).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
    })
    expect(vm.client.value?.displayName).toBe('Acme Review Team')
    expect(vm.editedDisplayName.value).toBe('Acme Review Team')
    expect(vm.reviewProfiles.value).toHaveLength(3)
    expect(vm.clientReviewProfile.value?.defaultReviewPipelineProfileId).toBe('file-by-file-balanced')
    expect(vm.activeTab.value).toBe('config')
  })

  it('refreshes copied settings without discarding unrelated edits', async () => {
    const vm = useClientDetailViewModel({
      autoLoad: false,
      clientDetailService: {
        getClient: vi.fn()
          .mockResolvedValueOnce({ data: { ...sampleClient, codeInsightsCollectionEnabled: false } })
          .mockResolvedValueOnce({ data: { ...sampleClient, codeInsightsCollectionEnabled: true } }),
      },
    })
    await vm.loadClient()
    vm.editedMonthlyBudgetSoftCapUsd.value = '250'
    vm.editedDisplayName.value = 'Unsaved name'
    vm.editedOutputLanguage.value = 'de'
    vm.editedGroupFileReviews.value = true
    vm.editedGroupFileReviewMaxInputTokens.value = 25_000

    await vm.loadClient({ codeInsightsSettings: true })

    expect(vm.editedCodeInsightsCollectionEnabled.value).toBe(true)
    expect(vm.editedMonthlyBudgetSoftCapUsd.value).toBe('250')
    expect(vm.editedDisplayName.value).toBe('Unsaved name')
    expect(vm.editedOutputLanguage.value).toBe('de')
    expect(vm.editedGroupFileReviews.value).toBe(true)
    expect(vm.editedGroupFileReviewMaxInputTokens.value).toBe(25_000)
  })

  it('refreshes the grouping settings when client settings are copied', async () => {
    const vm = useClientDetailViewModel({
      autoLoad: false,
      clientDetailService: {
        getClient: vi.fn()
          .mockResolvedValueOnce({ data: sampleClient })
          .mockResolvedValueOnce({
            data: { ...sampleClient, groupFileReviews: true, groupFileReviewMaxInputTokens: 25_000 },
          }),
      },
    })
    await vm.loadClient()

    await vm.loadClient({ clientSettings: true })

    expect(vm.editedGroupFileReviews.value).toBe(true)
    expect(vm.editedGroupFileReviewMaxInputTokens.value).toBe(25_000)
  })

  it('keeps data loading under the explicit loadClient seam when autoLoad is disabled', () => {
    useClientDetailViewModel({ autoLoad: false })

    expect(mockGet).not.toHaveBeenCalled()
  })

  it('honors a direct tab query when the tab is available', async () => {
    mockRoute.query = { tab: 'procursor' }
    const vm = useClientDetailViewModel({ autoLoad: false })

    expect(vm.activeTab.value).toBe('procursor')
  })

  it('offers no ProCursor tab and opens the default tab for a ProCursor link while ProCursor is not configured', async () => {
    sessionState.proCursorConfigured = false
    mockRoute.query = { tab: 'procursor' }
    const vm = useClientDetailViewModel({ autoLoad: false })

    expect(vm.isProCursorAvailable.value).toBe(false)
    expect(vm.availableTabs.value).not.toContain('procursor')
    expect(vm.availableTabs.value).toContain('providers')
    expect(vm.activeTab.value).toBe('config')
    // The System tab has no query parameter, so the address loses the tab and gains no history entry.
    expect(mockRouterReplace).toHaveBeenCalledWith({ query: {} })
    expect(mockRouterPush).not.toHaveBeenCalled()
  })

  it('names the shown tab in the address when a link names a tab the caller is not offered', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: 0 | 1) => minRole === 0)
    mockRoute.query = { tab: 'config' }
    const vm = useClientDetailViewModel({ autoLoad: false })

    expect(vm.activeTab.value).toBe('history')
    expect(mockRouterReplace).toHaveBeenCalledWith({ query: { tab: 'history' } })
    expect(mockRouterPush).not.toHaveBeenCalled()
  })

  it('limits available tabs for read-only client users', async () => {
    hasClientRoleMock.mockImplementation((_clientId: string, minRole: 0 | 1) => minRole === 0)
    const vm = useClientDetailViewModel({ autoLoad: false })

    expect(vm.availableTabs.value).toContain('history')
    expect(vm.availableTabs.value).toContain('usage')
    expect(vm.availableTabs.value).not.toContain('config')
    expect(vm.activeTab.value).toBe('history')
  })

  it('saves the display name through the patch endpoint', async () => {
    mockPatch.mockResolvedValue({ data: { ...sampleClient, displayName: 'New Name' }, response: { ok: true } })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()
    vm.editedDisplayName.value = 'New Name'

    await vm.saveDisplayName()

    expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: { displayName: 'New Name' },
    })
    expect(vm.client.value?.displayName).toBe('New Name')
  })

  it('saves advanced settings with scm posting state', async () => {
    mockGet.mockReset()
    mockGet
      .mockResolvedValueOnce({ data: sampleClient, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
    mockPatch.mockResolvedValue({
      data: { ...sampleClient, scmCommentPostingEnabled: false },
      response: { ok: true },
    })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()
    vm.editedScmCommentPostingEnabled.value = false

    await vm.saveAdvancedSettings()

    // The pass list was not touched, so it is omitted from the patch — saving System-tab toggles must not
    // clobber a concurrently-edited (or still-loading) review-pass list.
    expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: {
        scmCommentPostingEnabled: false,
        enableMultiPassUnion: false,
        reviewEveryIncrementEnabled: false,
        commentResolutionBehavior: 'silent',
        includeLinkedItemsInContext: true,
        outputLanguage: 'en',
      },
    })
  })

  it('saves the group limit independently of a review-pass draft', async () => {
    const vm = await loadClientWith({ ...sampleClient, groupFileReviewMaxInputTokens: 25_000 })
    const reviewPasses = [{ ordinal: 0, logicalModelName: 'Quality' }]
    vm.editedReviewPasses.value = reviewPasses
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(false)

    vm.editedGroupFileReviewMaxInputTokens.value = 30_000
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(true)
    mockPatch.mockResolvedValue({
      data: { ...sampleClient, groupFileReviewMaxInputTokens: 30_000 },
      response: { ok: true },
    })

    await vm.saveAdvancedSettings()

    const body = mockPatch.mock.calls[0][1].body as Record<string, unknown>
    expect(body.groupFileReviewMaxInputTokens).toBe(30_000)
    expect(body).not.toHaveProperty('reviewPasses')
    expect(vm.editedReviewPasses.value).toEqual(reviewPasses)
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(false)
  })

  it('adopts concurrent settings on a pass save and retains a local draft', async () => {
    const vm = await loadClientWith(sampleClient)
    const reviewPasses = [{ ordinal: 0, logicalModelName: 'Quality' }]
    vm.editedReviewPasses.value = reviewPasses
    vm.editedOutputLanguage.value = 'de'
    const updatedClient = {
      ...sampleClient,
      groupFileReviews: true,
      groupFileReviewMaxInputTokens: 25_000,
      outputLanguage: 'fr',
      reviewPasses,
    }
    mockPatch
      .mockResolvedValueOnce({ data: updatedClient, response: { ok: true } })
      .mockResolvedValueOnce({ data: { ...updatedClient, outputLanguage: 'de' }, response: { ok: true } })

    await vm.saveReviewPasses()

    expect(vm.editedGroupFileReviews.value).toBe(true)
    expect(vm.editedGroupFileReviewMaxInputTokens.value).toBe(25_000)
    expect(vm.editedOutputLanguage.value).toBe('de')
    expect(vm.isReviewPassesButtonEnabled()).toBe(false)

    await vm.saveAdvancedSettings()

    const body = mockPatch.mock.calls[1][1].body as Record<string, unknown>
    expect(body.outputLanguage).toBe('de')
    expect(body).not.toHaveProperty('groupFileReviews')
    expect(body).not.toHaveProperty('groupFileReviewMaxInputTokens')
  })

  it('adopts concurrent review passes when the System save leaves the pass list untouched', async () => {
    const vm = await loadClientWith(sampleClient)
    vm.editedGroupFileReviews.value = true
    mockPatch.mockResolvedValue({
      data: { ...sampleClient, groupFileReviews: true, reviewPasses: [{ ordinal: 0, logicalModelName: 'Quality' }] },
      response: { ok: true },
    })

    await vm.saveAdvancedSettings()

    expect(vm.editedReviewPasses.value[0]?.logicalModelName).toBe('Quality')
    expect(vm.isReviewPassesButtonEnabled()).toBe(false)
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(false)
  })

  it('preserves a System draft edited while saving an earlier value', async () => {
    const vm = await loadClientWith(sampleClient)
    vm.editedGroupFileReviewMaxInputTokens.value = 25_000
    const response = { data: { ...sampleClient, groupFileReviewMaxInputTokens: 25_000 }, response: { ok: true } }
    let finishSave!: (saved: typeof response) => void
    mockPatch.mockReturnValueOnce(new Promise<typeof response>(resolve => { finishSave = resolve }))

    const save = vm.saveAdvancedSettings()
    vm.editedGroupFileReviewMaxInputTokens.value = 30_000
    finishSave(response)
    await save

    expect(vm.client.value?.groupFileReviewMaxInputTokens).toBe(25_000)
    expect(vm.editedGroupFileReviewMaxInputTokens.value).toBe(30_000)
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(true)
  })

  it('uses the default output language when a legacy value is blank or a save clears it', async () => {
    const vm = await loadClientWith({ ...sampleClient, outputLanguage: '' })
    expect(vm.editedOutputLanguage.value).toBe('en')

    vm.editedOutputLanguage.value = ''
    mockPatch.mockResolvedValue({
      data: { ...sampleClient, outputLanguage: 'en' },
      response: { ok: true },
    })

    await vm.saveAdvancedSettings()

    expect(vm.editedOutputLanguage.value).toBe('en')
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(false)
  })

  async function loadClientWith(client: Record<string, unknown>) {
    mockGet.mockReset()
    mockGet
      .mockResolvedValueOnce({ data: client, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()
    return vm
  }

  it('saves a chosen baseline reasoning level', async () => {
    const vm = await loadClientWith(sampleClient)
    expect(vm.editedBaselineReasoningLevel.value).toBeNull()
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(false)

    vm.editedBaselineReasoningLevel.value = 'high'
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(true)

    await vm.saveAdvancedSettings()

    const body = mockPatch.mock.calls[0][1].body as Record<string, unknown>
    expect(body.baselineReasoningLevel).toBe('high')
  })

  // The patch leaves the stored level as it is when the field is absent, so a removed level is sent as an empty value.
  it('clears a stored baseline reasoning level with an empty value', async () => {
    const vm = await loadClientWith({ ...sampleClient, baselineReasoningLevel: 'medium' })
    expect(vm.editedBaselineReasoningLevel.value).toBe('medium')

    vm.editedBaselineReasoningLevel.value = null
    expect(vm.isAdvancedSettingsButtonEnabled()).toBe(true)

    await vm.saveAdvancedSettings()

    const body = mockPatch.mock.calls[0][1].body as Record<string, unknown>
    expect(body.baselineReasoningLevel).toBe('')
  })

  it('keeps sending a stored baseline reasoning level when another setting is saved', async () => {
    const vm = await loadClientWith({ ...sampleClient, baselineReasoningLevel: 'medium' })
    vm.editedEnableMultiPassUnion.value = true

    await vm.saveAdvancedSettings()

    const body = mockPatch.mock.calls[0][1].body as Record<string, unknown>
    expect(body.baselineReasoningLevel).toBe('medium')
  })

  it('sends reviewPasses only when the pass list changed, dropping empty entries', async () => {
    mockGet.mockReset()
    mockGet
      .mockResolvedValueOnce({ data: sampleClient, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    // A newly chosen pass plus a half-configured (empty-model) row that must be dropped before sending.
    vm.editedReviewPasses.value = [
      { ordinal: 0, configuredModelId: 'model-x' },
      { ordinal: 1, configuredModelId: '' },
    ]

    await vm.saveReviewPasses()

    const body = mockPatch.mock.calls[0][1].body as Record<string, unknown>
    expect(body.reviewPasses).toEqual([
      { ordinal: 0, configuredModelId: 'model-x', logicalModelName: null, lens: null, scope: null, shadow: false, reasoningLevel: null },
    ])
  })

  it('saves review aggressiveness through the dedicated review-profile endpoint', async () => {
    mockGet.mockReset()
    mockGet
      .mockResolvedValueOnce({ data: sampleClient, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
    mockPut.mockResolvedValue({
      data: {
        clientId: 'client-1',
        defaultReviewPipelineProfileId: 'file-by-file-assertive',
        source: 'clientDefault',
        updatedAtUtc: '2026-05-31T12:00:00Z',
      },
      response: { ok: true },
    })

    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()
    vm.editedDefaultReviewPipelineProfileId.value = 'file-by-file-assertive'

    await vm.saveReviewProfile()

    expect(mockPut).toHaveBeenCalledWith('/admin/clients/{clientId}/review-profile', {
      params: { path: { clientId: 'client-1' } },
      body: { defaultReviewPipelineProfileId: 'file-by-file-assertive' },
    })
    expect(vm.clientReviewProfile.value?.source).toBe('clientDefault')
  })

  it('navigates back to clients when the detail record is not found', async () => {
    mockGet.mockReset()
    mockGet.mockResolvedValueOnce({ data: null, response: { status: 404, ok: false } })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    expect(vm.notFound.value).toBe(true)
    expect(mockRouterPush).toHaveBeenCalledWith({ name: 'clients' })
  })

  it('surfaces a load error (not "not found") for a non-404 error response and stays on the page', async () => {
    mockGet.mockReset()
    mockRouterPush.mockClear()
    mockGet.mockResolvedValueOnce({ data: undefined, response: { status: 500, ok: false } })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    expect(vm.loadError.value).toBe(true)
    expect(vm.notFound.value).toBe(false)
    expect(mockRouterPush).not.toHaveBeenCalledWith({ name: 'clients' })
  })

  // While ProPR stops the work of the client, the deletion answers 409 with the seconds to wait. The page shows the
  // wait, requests the deletion again after it and returns to the client list once the client is deleted.
  it('repeats the deletion after the wait that a 409 answer names and then returns to the client list', async () => {
    vi.useFakeTimers()
    try {
      mockDelete
        .mockResolvedValueOnce({
          error: { error: 'client_work_running', retryAfterSeconds: 60 },
          response: { status: 409, headers: new Headers({ 'Retry-After': '60' }) },
        })
        .mockResolvedValueOnce({ response: { status: 204, headers: new Headers() } })
      const vm = useClientDetailViewModel({ autoLoad: false })
      vm.showDeleteDialog.value = true

      await vm.handleDelete()

      expect(vm.showDeleteDialog.value).toBe(false)
      expect(vm.deletionWaitSeconds.value).toBe(60)
      expect(mockRouterPush).not.toHaveBeenCalled()

      await vi.advanceTimersByTimeAsync(60_000)

      expect(mockDelete).toHaveBeenCalledTimes(2)
      expect(vm.deletionWaitSeconds.value).toBeNull()
      expect(mockRouterPush).toHaveBeenCalledWith({ name: 'clients' })
    } finally {
      vi.useRealTimers()
    }
  })

  it('starts no further deletion request and does not navigate once the page was closed', async () => {
    vi.useFakeTimers()
    try {
      let answer!: (value: unknown) => void
      mockDelete.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
      let vm!: ReturnType<typeof useClientDetailViewModel>
      const wrapper = mount(defineComponent({
        setup() {
          vm = useClientDetailViewModel({ autoLoad: false })
          return () => null
        },
      }))

      const deletion = vm.handleDelete()
      wrapper.unmount()
      answer({
        error: { error: 'client_work_running', retryAfterSeconds: 60 },
        response: { status: 409, headers: new Headers({ 'Retry-After': '60' }) },
      })
      await deletion
      await vi.advanceTimersByTimeAsync(120_000)

      expect(mockDelete).toHaveBeenCalledTimes(1)
      expect(mockRouterPush).not.toHaveBeenCalled()
    } finally {
      vi.useRealTimers()
    }
  })

  it('stays on the page and reports a deletion that failed', async () => {
    mockDelete.mockResolvedValueOnce({ error: {}, response: { status: 500, headers: new Headers() } })
    const vm = useClientDetailViewModel({ autoLoad: false })

    await vm.handleDelete()

    expect(vm.deleteError.value).toContain('could not be deleted')
    expect(vm.deletionWaitSeconds.value).toBeNull()
    expect(mockRouterPush).not.toHaveBeenCalled()
  })

  it('surfaces a load error when the request throws and does not redirect', async () => {
    mockGet.mockReset()
    mockRouterPush.mockClear()
    mockGet.mockRejectedValueOnce(new Error('network down'))
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    expect(vm.loadError.value).toBe(true)
    expect(vm.notFound.value).toBe(false)
    expect(mockRouterPush).not.toHaveBeenCalledWith({ name: 'clients' })
  })

  it('defaults omitted badge style to images and saves a plain badge choice', async () => {
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()
    expect(vm.editedFindingBadgeStyle.value).toBe('shieldsIo')
    expect(vm.isPostConfigButtonEnabled()).toBe(false)
    vm.editedFindingBadgeStyle.value = 'plain'
    expect(vm.isPostConfigButtonEnabled()).toBe(true)
    mockPatch.mockResolvedValue({ data: { ...sampleClient, findingBadgeStyle: 'plain' }, response: { ok: true } })
    await vm.savePostConfiguration()
    expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', expect.objectContaining({
      body: expect.objectContaining({ findingBadgeStyle: 'plain' }),
    }))
    expect(vm.editedFindingBadgeStyle.value).toBe('plain')
    expect(vm.isPostConfigButtonEnabled()).toBe(false)
    mockGet.mockResolvedValueOnce({ data: { ...sampleClient, findingBadgeStyle: 'plain' } })
    await vm.loadClient()
    expect(vm.editedFindingBadgeStyle.value).toBe('plain')
  })

  it('sends the whole post configuration, out-of-scope withholding included', async () => {
    mockPatch.mockResolvedValue({
      data: { ...sampleClient, withholdOutOfScopeFindings: true },
      response: { ok: true },
    })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()
    vm.editedWithholdOutOfScopeFindings.value = true

    await vm.savePostConfiguration()

    // The three controls share one Save, so the body carries all of them. A field missing here is a setting
    // the user can tick and never persist.
    expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', {
      params: { path: { clientId: 'client-1' } },
      body: {
        findingBadgeStyle: 'shieldsIo',
        minimumSeverityToPost: 'info',
        autoResolveSeverities: [],
        withholdOutOfScopeFindings: true,
        minimumRiskSeverityToPost: 'low',
        findingTypeDestinations: { 'documentation-tests:missing': 'comment' },
      },
    })
  })

  it('saves the minimum risk and the destination of finding types', async () => {
    mockPatch.mockResolvedValue({
      data: {
        ...sampleClient,
        minimumRiskSeverityToPost: 'high',
        findingTypeDestinations: { 'documentation-tests:missing': 'comment', 'naming-clarity': 'reviewOnly' },
      },
      response: { ok: true },
    })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    // A client read without these fields posts everything as a comment.
    expect(vm.editedMinimumRiskSeverityToPost.value).toBe('low')
    expect(vm.editedFindingTypeDestinations.value['naming-clarity']).toBe('comment')
    expect(vm.isPostConfigButtonEnabled()).toBe(false)

    vm.editedMinimumRiskSeverityToPost.value = 'high'
    vm.editedFindingTypeDestinations.value = { ...vm.editedFindingTypeDestinations.value, 'naming-clarity': 'reviewOnly' }
    expect(vm.isPostConfigButtonEnabled()).toBe(true)

    await vm.savePostConfiguration()

    // A type row set to a comment has no entry, and the row with a qualifier is written so that it does not follow
    // the row of its type.
    expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', expect.objectContaining({
      body: expect.objectContaining({
        minimumRiskSeverityToPost: 'high',
        findingTypeDestinations: { 'documentation-tests:missing': 'comment', 'naming-clarity': 'reviewOnly' },
      }),
    }))
    expect(vm.isPostConfigButtonEnabled()).toBe(false)
  })

  it('reads the default destinations and keeps keys that no row shows', async () => {
    mockGet.mockReset()
    mockGet
      .mockResolvedValueOnce({
        data: {
          ...sampleClient,
          findingTypeDestinations: { 'documentation-tests:missing': 'summary', 'security:missing': 'summary' },
        },
        response: { status: 200, ok: true },
      })
      .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
      .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
    mockPatch.mockResolvedValue({ data: sampleClient, response: { ok: true } })
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    expect(vm.editedFindingTypeDestinations.value['documentation-tests:missing']).toBe('summary')
    expect(vm.editedFindingTypeDestinations.value['documentation-tests']).toBe('comment')
    expect(vm.isPostConfigButtonEnabled()).toBe(false)

    vm.editedFindingTypeDestinations.value = { ...vm.editedFindingTypeDestinations.value, 'documentation-tests': 'reviewOnly' }
    await vm.savePostConfiguration()

    expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', expect.objectContaining({
      body: expect.objectContaining({
        findingTypeDestinations: {
          'documentation-tests:missing': 'summary',
          'documentation-tests': 'reviewOnly',
          'security:missing': 'summary',
        },
      }),
    }))
  })

  describe('maximum findings to post', () => {
    async function loadClientWithLimit(maximumFindingsToPost: number | null) {
      mockGet.mockReset()
      mockGet
        .mockResolvedValueOnce({ data: { ...sampleClient, maximumFindingsToPost }, response: { status: 200, ok: true } })
        .mockResolvedValueOnce({ data: sampleReviewProfiles, response: { status: 200, ok: true } })
        .mockResolvedValueOnce({ data: sampleClientReviewProfile, response: { status: 200, ok: true } })
      const vm = useClientDetailViewModel({ autoLoad: false })
      await vm.loadClient()
      return vm
    }

    it('saves a changed limit', async () => {
      mockPatch.mockResolvedValue({ data: { ...sampleClient, maximumFindingsToPost: 10 }, response: { ok: true } })
      const vm = await loadClientWithLimit(20)

      expect(vm.editedMaximumFindingsToPost.value).toBe('20')
      expect(vm.isPostConfigButtonEnabled()).toBe(false)

      vm.editedMaximumFindingsToPost.value = '10'
      expect(vm.isPostConfigButtonEnabled()).toBe(true)
      await vm.savePostConfiguration()

      expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', expect.objectContaining({
        body: expect.objectContaining({ maximumFindingsToPost: 10 }),
      }))
      expect(vm.editedMaximumFindingsToPost.value).toBe('10')
      expect(vm.isPostConfigButtonEnabled()).toBe(false)
    })

    it('removes the limit when the field is emptied', async () => {
      mockPatch.mockResolvedValue({ data: { ...sampleClient, maximumFindingsToPost: null }, response: { ok: true } })
      const vm = await loadClientWithLimit(20)

      vm.editedMaximumFindingsToPost.value = ''
      await vm.savePostConfiguration()

      expect(mockPatch).toHaveBeenCalledWith('/clients/{clientId}', expect.objectContaining({
        body: expect.objectContaining({ maximumFindingsToPost: null }),
      }))
      expect(vm.editedMaximumFindingsToPost.value).toBe('')
    })

    it('leaves an unchanged limit out of the request', async () => {
      mockPatch.mockResolvedValue({ data: { ...sampleClient, maximumFindingsToPost: 20 }, response: { ok: true } })
      const vm = await loadClientWithLimit(20)

      vm.editedMinimumRiskSeverityToPost.value = 'high'
      await vm.savePostConfiguration()

      const body = mockPatch.mock.calls[0]?.[1]?.body as Record<string, unknown>
      expect(body).not.toHaveProperty('maximumFindingsToPost')
    })

    it.each(['0', '-3', '2.5'])('refuses the limit %s and keeps Save disabled', async (value) => {
      const vm = await loadClientWithLimit(20)

      vm.editedMaximumFindingsToPost.value = value

      expect(vm.maximumFindingsToPostError.value).toContain('Maximum findings to post must be a whole number')
      expect(vm.isPostConfigButtonEnabled()).toBe(false)
    })
  })

  it('activates the post-configuration Save when only out-of-scope withholding changed', async () => {
    const vm = useClientDetailViewModel({ autoLoad: false })
    await vm.loadClient()

    // The loaded client carries no such field, which is what a client saved before the setting existed looks
    // like. Hydration has to read that as off, or every one of them would show the box ticked.
    expect(vm.editedWithholdOutOfScopeFindings.value).toBe(false)
    expect(vm.isPostConfigButtonEnabled()).toBe(false)

    vm.editedWithholdOutOfScopeFindings.value = true

    expect(vm.isPostConfigButtonEnabled()).toBe(true)
  })
})
