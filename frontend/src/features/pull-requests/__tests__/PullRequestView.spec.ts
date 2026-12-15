// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { DOMWrapper, flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { createMemoryHistory, createRouter, type Router } from 'vue-router'
import { chatPullRequestContext } from '@/features/chat/chatPullRequestContext'
import { ElevationRequiredError } from '@/services/elevationRequirement'
import type { PullRequestActionAccess } from '@/services/pullRequestActionsService'
import type {
  PullRequestViewClient,
  PullRequestViewCommits,
  PullRequestViewConversation,
  PullRequestViewFiles,
  PullRequestViewOverview,
} from '@/services/pullRequestViewService'

const listClients = vi.fn()
const resolveView = vi.fn()
const getOverview = vi.fn()
const getThreads = vi.fn()
const getState = vi.fn()
const refreshView = vi.fn()
const getFiles = vi.fn()
const getFileDiff = vi.fn()
const getRevisions = vi.fn()
const getCommits = vi.fn()
const getMarks = vi.fn()
const setMarks = vi.fn()
const refreshList = vi.fn()
const listPullRequests = vi.fn()
const blockPr = vi.fn()
const unblockPr = vi.fn()
const submitReview = vi.fn()
const useRetained = vi.fn()
const getCommentAccess = vi.fn()
const postComment = vi.fn()
const getActionAccess = vi.fn()
const castVote = vi.fn()
const mergePullRequest = vi.fn()
const changeState = vi.fn()
const roles = new Map<string, number>()
let codeInsights = true

vi.mock('@/services/pullRequestViewService', () => ({
  listPullRequestViewClients: (...args: unknown[]) => listClients(...args),
  resolvePullRequestView: (...args: unknown[]) => resolveView(...args),
  getPullRequestViewOverview: (...args: unknown[]) => getOverview(...args),
  getPullRequestViewThreads: (...args: unknown[]) => getThreads(...args),
  getPullRequestViewState: (...args: unknown[]) => getState(...args),
  refreshPullRequestView: (...args: unknown[]) => refreshView(...args),
  getPullRequestViewFiles: (...args: unknown[]) => getFiles(...args),
  getPullRequestViewFileDiff: (...args: unknown[]) => getFileDiff(...args),
  getPullRequestViewRevisions: (...args: unknown[]) => getRevisions(...args),
  getPullRequestViewCommits: (...args: unknown[]) => getCommits(...args),
  getPullRequestReviewMarks: (...args: unknown[]) => getMarks(...args),
  setPullRequestReviewMarks: (...args: unknown[]) => setMarks(...args),
}))

vi.mock('@/services/pullRequestCommentsService', () => ({
  getPullRequestCommentAccess: (...args: unknown[]) => getCommentAccess(...args),
  postPullRequestComment: (...args: unknown[]) => postComment(...args),
  replyToPullRequestThread: vi.fn(),
  setPullRequestThreadStatus: vi.fn(),
}))

vi.mock('@/services/pullRequestActionsService', () => ({
  getPullRequestActionAccess: (...args: unknown[]) => getActionAccess(...args),
  castPullRequestVote: (...args: unknown[]) => castVote(...args),
  mergePullRequest: (...args: unknown[]) => mergePullRequest(...args),
  changePullRequestState: (...args: unknown[]) => changeState(...args),
}))

vi.mock('@/services/jobsService', () => ({
  blockPr: (...args: unknown[]) => blockPr(...args),
  unblockPr: (...args: unknown[]) => unblockPr(...args),
  submitReviewByCoordinates: (...args: unknown[]) => submitReview(...args),
}))

vi.mock('@/services/pullRequestHubService', () => ({
  startPullRequestReview: vi.fn(),
  stopPullRequestReview: vi.fn(),
  refreshPullRequests: (...args: unknown[]) => refreshList(...args),
  listPullRequests: (...args: unknown[]) => listPullRequests(...args),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    hasClientRole: (clientId: string, minRole: number) => (roles.get(clientId) ?? -99) >= minRole,
    isCapabilityAvailable: () => codeInsights,
  }),
}))

vi.mock('@/features/reviews/composables/useRetainedPrData', () => ({
  useRetainedPrData: (...args: unknown[]) => useRetained(...args),
}))

vi.mock('@/features/reviews/composables/usePrFindingMetadata', () => ({
  usePrFindingMetadata: () => ({ findings: ref([]), loading: ref(false), error: ref(''), load: vi.fn() }),
}))

import PullRequestView from '@/features/pull-requests/views/PullRequestView.vue'

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }
const identityQuery = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }

function client(overrides: Partial<PullRequestViewClient> = {}): PullRequestViewClient {
  return {
    clientId: 'client-a',
    clientName: 'Acme Corp',
    role: 'clientUser',
    providerScopePath: 'https://git.example.com',
    providerProjectKey: 'acme',
    repositoryId: '7',
    indexed: true,
    liveReadable: true,
    contentReadable: true,
    ...overrides,
  }
}

function overview(overrides: Partial<PullRequestViewOverview> = {}): PullRequestViewOverview {
  return {
    identity,
    clientId: 'client-a',
    clientName: 'Acme Corp',
    providerScopePath: 'https://git.example.com',
    providerProjectKey: 'acme',
    clientRepositoryId: '7',
    source: 'index',
    owner: 'acme',
    repositoryPath: 'acme/shop',
    repositoryName: 'shop',
    title: 'Validate the cart total',
    state: 'open',
    author: { login: 'alice', displayName: 'Alice Example' },
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-04T10:00:00Z',
    closedAt: null,
    sourceBranch: 'feature/cart',
    targetBranch: 'main',
    headSha: 'a1',
    webUrl: 'https://git.example.com/acme/shop/pulls/42',
    buildStatus: 'succeeded',
    reviewers: [],
    votes: 'approved',
    latestReview: null,
    blocked: false,
    blockedCoordinates: [],
    automaticReviewsSuppressed: false,
    pendingReview: null,
    reviewProviderScopePath: 'https://git.example.com',
    reviewProviderProjectKey: 'acme',
    reviewRepositoryId: 'acme/shop',
    description: 'Checks the total.',
    linkedItems: [],
    contentSource: 'live',
    contentReadAt: '2026-12-04T10:00:00Z',
    liveFailure: null,
    hasActiveReview: false,
    hasRunningReview: false,
    ...overrides,
  }
}

function conversation(body = 'Looks good.'): PullRequestViewConversation {
  return {
    source: 'live',
    readAt: '2026-12-04T10:00:00Z',
    liveFailure: null,
    threads: [{
      threadId: 'comment-1', kind: 'general', filePath: null, line: null, status: null, updatedAt: null, reviewState: null,
      comments: [{
        commentId: '1', authorIdentity: 'bob', authorDisplayName: 'Bob', isAiAuthored: false, isSystem: false,
        publishedAt: '2026-12-04T09:00:00Z', editedAt: null, body, originatingJobId: null,
      }],
    }],
  }
}

function files(overrides: Partial<PullRequestViewFiles> = {}): PullRequestViewFiles {
  return {
    source: 'live',
    readAt: '2026-12-04T10:00:00Z',
    liveFailure: null,
    liveFailureMessage: null,
    revision: { key: 'a1:b1:', headSha: 'a1', baseSha: 'b1', iteration: null },
    compareTo: null,
    lastReviewedHeadSha: null,
    files: [{ filePath: 'src/cart.ts', originalPath: null, changeType: 'Modified', revisionKey: 'a1:b1:', additions: 2, deletions: 1 }],
    commit: null,
    commitParent: null,
    ...overrides,
  }
}

const NEWER_COMMIT = 'c2'.repeat(20)
const OLDER_COMMIT = 'c1'.repeat(20)

function commitList(overrides: Partial<PullRequestViewCommits> = {}): PullRequestViewCommits {
  return {
    source: 'live',
    liveFailure: null,
    liveFailureMessage: null,
    revision: { key: 'a1:b1:', headSha: 'a1', baseSha: 'b1', iteration: null },
    commits: [
      {
        sha: NEWER_COMMIT, parents: [OLDER_COMMIT], subject: 'Apply the discount', message: 'Apply the discount', messageTruncated: false,
        authorName: 'Alice Example', authoredAt: '2026-12-04T09:00:00Z',
      },
      {
        sha: OLDER_COMMIT, parents: ['b1'.repeat(20)], subject: 'Add discount codes', message: 'Add discount codes', messageTruncated: false,
        authorName: 'Alice Example', authoredAt: '2026-12-04T08:00:00Z',
      },
    ],
    truncated: false,
    limit: 250,
    ...overrides,
  }
}

// The access of alice to bob's pull request on Forgejo: Approve and a change request with a text, blocked by a check.
function actionAccess(overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
  return {
    provider: 'forgejo',
    token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
    code: null,
    message: null,
    isAuthor: false,
    currentVote: null,
    votes: [
      { name: 'approve', label: 'Approve', available: true, code: null, message: null, requiresText: false },
      { name: 'requestChanges', label: 'Request changes', available: true, code: null, message: null, requiresText: true },
    ],
    readiness: {
      state: 'open',
      revision: { key: 'r1:b1:', headSha: 'r1', baseSha: 'b1', iteration: null },
      authorLogin: 'bob',
      reviewers: [],
      mergeability: 'blocked',
      blockers: [{ kind: 'checks', name: 'ci/build', status: 'failure' }],
      sourceIsFork: false,
      completionQueued: false,
      autoCompleteSetBy: null,
      mergeFailureMessage: null,
      authorApprovalCounts: null,
      checksState: 'failure',
      mergeOptions: null,
    },
    readinessReadAt: '2026-12-04T10:00:00Z',
    readinessFailure: null,
    actions: [],
    bypass: null,
    ...overrides,
  }
}

// The access of alice to a pull request that she can merge, at the head commit r1.
function mergeableAccess(overrides: Partial<PullRequestActionAccess> = {}): PullRequestActionAccess {
  return actionAccess({
    readiness: {
      ...actionAccess().readiness!,
      mergeability: 'mergeable',
      blockers: [],
      checksState: 'success',
      mergeOptions: {
        strategies: [{ name: 'merge', label: 'Create merge commit' }, { name: 'squash', label: 'Create squash commit' }],
        defaultStrategy: 'merge',
        squash: null,
        deleteSourceBranch: { available: true, default: false, fixed: false },
        takesMessage: true,
        transitionWorkItems: false,
        note: null,
      },
    },
    actions: [{ name: 'merge', label: 'Merge', available: true, code: null, message: null }],
    ...overrides,
  })
}

function mergedAccess(): PullRequestActionAccess {
  const mergeable = mergeableAccess()
  return actionAccess({
    readiness: { ...mergeable.readiness!, state: 'merged', mergeability: 'unknown' },
    actions: [{ name: 'merge', label: 'Merge', available: false, code: 'state_changed', message: 'This pull request is already merged.' }],
  })
}

function mergeDialog(): DOMWrapper<Element> {
  return new DOMWrapper(document.body.querySelector('[data-testid="pr-merge-dialog"]')!)
}

const Empty = { template: '<div />' }
const stubs = {
  // The stub shows the first comment it receives and emits the location of a file thread the way the tab does.
  PullRequestConversationTab: {
    props: ['conversation', 'imageBase', 'error', 'comments'],
    emits: ['locate', 'retry'],
    template:
      '<div class="conversation-stub"><span class="conversation-body">{{ conversation?.threads[0]?.comments[0]?.body }}</span>'
      + '<span class="conversation-error-text">{{ error }}</span>'
      + '<span class="conversation-can-comment">{{ comments?.canComment.value }}</span>'
      + '<button type="button" class="conversation-post" @click="comments.open({ threadId: null }); comments.setDraft(\'Ready.\'); comments.submit()">Post</button>'
      + '<span class="conversation-image-base">{{ JSON.stringify(imageBase) }}</span>'
      + '<button type="button" class="conversation-locate" @click="$emit(\'locate\', { filePath: \'src/cart.ts\', line: 40 })">Locate</button></div>',
  },
  // The stub shows the focus request, the new commits, the source and head commit of the changes and the comments notice
  // it receives.
  // Its buttons load the new commits, select the changes since the last review of the user, and mark a file.
  PullRequestChangesTab: {
    props: ['focus', 'changes', 'commentsError', 'commentsShown', 'marks'],
    emits: ['retry-comments'],
    template: '<div class="changes-stub"><span class="changes-focus">{{ focus ? focus.path + ":" + focus.line : "" }}</span>'
      + '<span class="changes-new-commits">{{ changes.newCommits.value }}</span>'
      + '<span class="changes-source">{{ changes.source.value }}</span>'
      + '<span class="changes-head">{{ changes.revision.value?.headSha }}</span>'
      + '<span class="changes-last-review">{{ changes.lastReviewedHeadSha.value }}</span>'
      + '<span class="changes-comments-error">{{ commentsError }}|{{ commentsShown }}</span>'
      + '<span class="changes-last-marked">{{ marks?.lastMarkedHeadSha.value }}</span>'
      + '<button type="button" class="changes-comments-retry" @click="$emit(\'retry-comments\')">Retry</button>'
      + '<button type="button" class="changes-load-new" @click="changes.loadNewCommits()">Load</button>'
      + '<button type="button" class="changes-my-review" @click="changes.setComparison({ kind: \'myReview\' })">Mine</button>'
      + '<button type="button" class="changes-mark" @click="marks.toggle([\'src/cart.ts\'], true)">Mark</button></div>',
  },
  // The stub reports a started review the way the row actions do: a message, then a change.
  PullRequestRowActions: {
    props: ['item'],
    emits: ['message', 'changed'],
    template:
      '<div class="row-actions-stub"><span class="row-actions-client">{{ item.clients[0].clientId }}</span>'
      + '<button type="button" class="row-actions-start" @click="$emit(\'message\', { text: \'Review started.\', isError: false }); $emit(\'changed\')">Start</button></div>',
  },
  PullRequestPausedMarker: Empty,
  ElevationRequiredNotice: {
    emits: ['started'],
    template: '<div class="elevation-stub"><button type="button" class="elevation-start" @click="$emit(\'started\')">Start elevation</button></div>',
  },
  OverflowMenu: { template: '<div><slot :close="() => {}" /></div>' },
  PullRequestReviewsTab: { props: ['identity', 'clientId'], template: '<div class="reviews-stub">{{ clientId }}</div>' },
  // The stub shows the selected commit and the number of commits it receives, and selects a commit or the list.
  PullRequestCommitsTab: {
    props: ['commits', 'commit'],
    emits: ['select'],
    template: '<div class="commits-stub"><span class="commits-stub-commit">{{ commit }}</span>'
      + '<span class="commits-stub-count">{{ commits.commits.value.length }}</span>'
      + '<button type="button" class="commits-stub-select" @click="$emit(\'select\', commits.commits.value[0].sha)">Open</button>'
      + '<button type="button" class="commits-stub-back" @click="$emit(\'select\', null)">Back</button></div>',
  },
  PrCodeQualityTab: {
    props: ['clientId', 'repositoryId', 'pullRequestId'],
    template: '<div class="code-quality-stub">{{ clientId }}|{{ repositoryId }}|{{ pullRequestId }}</div>',
  },
}

const mounted: VueWrapper[] = []
let router: Router

function createTestRouter(): Router {
  return createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/pull-requests', name: 'pull-requests', component: Empty },
      { path: '/pull-requests/view', name: 'pull-request-view', component: Empty },
      { path: '/reviews', name: 'reviews', component: Empty },
      { path: '/403', name: 'access-denied', component: Empty },
    ],
  })
}

async function open(query: Record<string, string>, before?: string, extraStubs: Record<string, unknown> = {}): Promise<VueWrapper> {
  router = createTestRouter()
  if (before) await router.push(before)
  await router.push({ name: 'pull-request-view', query })
  const wrapper = mount(PullRequestView, { global: { plugins: [router], stubs: { ...stubs, ...extraStubs } } })
  mounted.push(wrapper)
  await flushPromises()
  return wrapper
}

describe('PullRequestView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    roles.clear()
    roles.set('client-a', 0)
    codeInsights = true
    listClients.mockResolvedValue({ clients: [client()], defaultClientId: 'client-a' })
    getOverview.mockResolvedValue(overview())
    getThreads.mockResolvedValue(conversation())
    getState.mockResolvedValue({ source: 'live', liveFailure: null, stamp: 'stamp-1' })
    useRetained.mockImplementation(() => ({ load: vi.fn(), files: ref([]), error: ref(null) }))
    getFiles.mockResolvedValue(files())
    getRevisions.mockResolvedValue({ source: 'live', liveFailure: null, liveFailureMessage: null, revision: null, revisions: [], truncated: false })
    getCommits.mockResolvedValue(commitList())
    getMarks.mockResolvedValue({ lastMarkedHeadSha: null, liveFailure: null, liveFailureMessage: null, marks: [] })
    setMarks.mockResolvedValue(true)
    getActionAccess.mockResolvedValue(actionAccess())
    getCommentAccess.mockResolvedValue({
      canComment: true, code: null, message: null, provider: 'forgejo', statuses: [], statusNote: null,
      editableThreadKinds: ['general', 'file'], deletableThreadKinds: ['general', 'file'],
      token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
    })
  })

  it('reads the comment access once when the Changes tab opens and the conversation again after a comment', async () => {
    postComment.mockResolvedValue({ written: true, commentId: '2', threadKey: 'comment-2' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(getCommentAccess).toHaveBeenCalledTimes(1)
    expect(getCommentAccess).toHaveBeenCalledWith('client-a', identity)

    await wrapper.get('[data-testid="pr-tab-conversation"]').trigger('click')
    await flushPromises()
    expect(getCommentAccess).toHaveBeenCalledTimes(1)
    expect(wrapper.get('.conversation-can-comment').text()).toBe('true')
    const reads = getThreads.mock.calls.length

    getThreads.mockResolvedValue(conversation('Ready.'))
    await wrapper.get('.conversation-post').trigger('click')
    await flushPromises()

    expect(postComment).toHaveBeenCalledWith('client-a', identity, 'Ready.')
    expect(getThreads).toHaveBeenCalledTimes(reads + 1)
    expect(wrapper.get('.conversation-body').text()).toBe('Ready.')
  })

  afterEach(() => {
    for (const wrapper of mounted.splice(0)) wrapper.unmount()
    vi.useRealTimers()
  })

  it('shows the title, state, branches, votes and provider link of the pull request from the index', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(getOverview).toHaveBeenCalledWith('client-a', identity)
    expect(wrapper.get('[data-testid="pr-view-title"]').text()).toBe('Validate the cart total')
    expect(wrapper.get('[data-testid="pr-view-state"]').text()).toBe('Open')
    expect(wrapper.get('[data-testid="pr-view-branches"]').text()).toBe('feature/cart → main')
    expect(wrapper.get('[data-testid="pr-view-votes"]').text()).toBe('Approved')
    expect(wrapper.get('[data-testid="pr-view-provider-link"]').attributes('href')).toBe('https://git.example.com/acme/shop/pulls/42')
    expect(wrapper.find('[data-testid="pr-client-select"]').exists()).toBe(false)
  })

  it('leaves out the state and votes of a pull request that only a review job describes', async () => {
    getOverview.mockResolvedValue(overview({ source: 'reviewJob', state: null, votes: 'none', webUrl: null }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(wrapper.find('[data-testid="pr-view-state"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pr-view-votes"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pr-view-provider-link"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('The title and the branches come from the newest review job.')
  })

  it('adds the client the server selects to the address when the address names none', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-b' })
    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await open({ ...identityQuery })

    expect(router.currentRoute.value.query.clientId).toBe('client-b')
    expect(getOverview).toHaveBeenCalledWith('client-b', identity)
    expect(listClients).toHaveBeenCalledTimes(1)
  })

  // A shared link names the client of the sender. The recipient has no role in it, and the server lists only the
  // clients the recipient reaches, so the view opens the pull request through the client the server selects.
  it('replaces a client of a shared link that the user does not reach by the client the server selects', async () => {
    listClients.mockResolvedValue({ clients: [client()], defaultClientId: 'client-a' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-of-sender' })

    expect(router.currentRoute.value.name).toBe('pull-request-view')
    expect(router.currentRoute.value.query.clientId).toBe('client-a')
    expect(getOverview).toHaveBeenCalledWith('client-a', identity)
    expect(getOverview).not.toHaveBeenCalledWith('client-of-sender', expect.anything())
    expect(wrapper.find('[data-testid="pr-view-not-found"]').exists()).toBe(false)
  })

  it('says that no client reaches the pull request when the server lists none for a shared link', async () => {
    listClients.mockResolvedValue({ clients: [], defaultClientId: null })
    const wrapper = await open({ ...identityQuery, clientId: 'client-of-sender' })

    expect(wrapper.find('[data-testid="pr-view-not-found"]').exists()).toBe(true)
    expect(getOverview).not.toHaveBeenCalled()
  })

  // An old link is resolved through the client it names, so it needs a role in that client.
  it('refuses an old link that names a client without a role of the user', async () => {
    await open({ clientId: 'client-of-sender', scope: 'https://git.example.com', project: 'acme', repository: 'acme/shop', number: '42' })

    expect(router.currentRoute.value.name).toBe('access-denied')
    expect(resolveView).not.toHaveBeenCalled()
  })

  it('replaces the coordinates of an old link by the identity of the pull request and keeps the tab', async () => {
    resolveView.mockResolvedValue(identity)
    await open({ clientId: 'client-a', scope: 'https://git.example.com', project: 'acme', repository: 'acme/shop', number: '42', tab: 'reviews' })

    expect(resolveView).toHaveBeenCalledWith({ clientId: 'client-a', scope: 'https://git.example.com', project: 'acme', repository: 'acme/shop', number: 42 })
    expect(router.currentRoute.value.query).toEqual({ ...identityQuery, clientId: 'client-a', tab: 'reviews' })
    expect(getOverview).toHaveBeenCalledWith('client-a', identity)
  })

  it('says so when the coordinates of an old link match no pull request', async () => {
    resolveView.mockResolvedValue(null)
    const wrapper = await open({ clientId: 'client-a', repository: 'gone', number: '9' })

    expect(wrapper.get('[data-testid="pr-view-not-found"]').text()).toBe('ProPR does not know this pull request in this client.')
    expect(getOverview).not.toHaveBeenCalled()
  })

  // The elevation changes which clients the caller can read, so the client list is read again with the overview.
  it('reads the client list again after an elevation was started from the notice', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp', contentReadable: false })], defaultClientId: 'client-a' })
    getOverview.mockRejectedValueOnce(new ElevationRequiredError({ tenantId: 'tenant-1', clientId: 'client-b' }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-b' })

    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await wrapper.get('.elevation-start').trigger('click')
    await flushPromises()

    expect(listClients).toHaveBeenCalledTimes(2)
    expect(wrapper.get('[data-testid="pr-client-select"]').findAll('option').map((option) => option.text())).toEqual(['Acme Corp', 'Umbrella Corp'])
  })

  // The read of the overview through a client failed, so the view has no overview. The selector stays, and the user
  // switches back to a client that reads the pull request.
  it('keeps the client selector after the overview of the selected client could not be read', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp', contentReadable: false })], defaultClientId: 'client-a' })
    getOverview.mockRejectedValueOnce(new ElevationRequiredError({ tenantId: 'tenant-1', clientId: 'client-b' }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-b' })
    expect(wrapper.find('[data-testid="pr-view-branches"]').exists()).toBe(false)

    await wrapper.get('[data-testid="pr-client-select"]').setValue('client-a')
    await flushPromises()

    expect(getOverview).toHaveBeenLastCalledWith('client-a', identity)
    expect(wrapper.find('[data-testid="pr-view-branches"]').exists()).toBe(true)
  })

  it('switches the client through the selector and reads the overview of that client', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp', contentReadable: false })], defaultClientId: 'client-a' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    const select = wrapper.get('[data-testid="pr-client-select"]')
    expect(select.findAll('option').map((option) => option.text())).toEqual(['Acme Corp', 'Umbrella Corp (elevation required)'])
    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await select.setValue('client-b')
    await flushPromises()

    expect(router.currentRoute.value.query.clientId).toBe('client-b')
    expect(getOverview).toHaveBeenLastCalledWith('client-b', identity)
    expect(wrapper.get('.row-actions-client').text()).toBe('client-b')
  })

  it('returns to the pull request list from a view opened there', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', from: 'pull-requests' }, '/pull-requests?state=merged')

    const back = wrapper.get('[data-testid="pr-back-link"]')
    expect(back.text()).toBe('← Back to pull requests')
    expect(back.attributes('href')).toBe('/pull-requests')
    await back.trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.name).toBe('pull-requests')
  })

  // A click with a modifier key or the middle button opens the link in a new tab or window, which the browser does.
  it('leaves a back link click with a modifier key or another button to the browser', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', from: 'pull-requests' }, '/pull-requests?state=merged')
    const back = wrapper.get('[data-testid="pr-back-link"]')

    for (const init of [{ ctrlKey: true }, { metaKey: true }, { shiftKey: true }, { altKey: true }, { button: 1 }]) {
      const event = new MouseEvent('click', { bubbles: true, cancelable: true, ...init })
      back.element.dispatchEvent(event)
      await flushPromises()
      expect(event.defaultPrevented).toBe(false)
      expect(router.currentRoute.value.name).toBe('pull-request-view')
    }

    const plain = new MouseEvent('click', { bubbles: true, cancelable: true })
    back.element.dispatchEvent(plain)
    await flushPromises()
    expect(plain.defaultPrevented).toBe(true)
    expect(router.currentRoute.value.name).toBe('pull-requests')
  })

  it('returns to the review history from a view opened anywhere else', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    const back = wrapper.get('[data-testid="pr-back-link"]')
    expect(back.text()).toBe('← Back to reviews')
    await back.trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.path).toBe('/reviews')
  })

  it('keeps the selected tab in the address and opens the tab the address names', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    expect(wrapper.get('[data-testid="pr-tab-conversation"]').attributes('aria-selected')).toBe('true')
    expect(wrapper.find('.reviews-stub').exists()).toBe(false)

    await wrapper.get('[data-testid="pr-tab-reviews"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.tab).toBe('reviews')
    expect(wrapper.get('.reviews-stub').text()).toBe('client-a')

    await wrapper.get('[data-testid="pr-tab-changes"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.tab).toBe('changes')

    await wrapper.get('[data-testid="pr-tab-conversation"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.tab).toBeUndefined()
  })

  // The Changes tab reads the diffs of its files once it is mounted, so it is mounted on its first selection and then
  // stays mounted while another tab is shown.
  it('mounts the Changes tab on its first selection and keeps it mounted', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    expect(wrapper.find('[data-testid="pr-panel-changes"]').exists()).toBe(false)
    expect(getFiles).not.toHaveBeenCalled()

    await wrapper.get('[data-testid="pr-tab-changes"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="pr-tab-changes"]').text()).toBe('Changes')
    expect(wrapper.get('[data-testid="pr-panel-changes"]').attributes('style') ?? '').not.toContain('display: none')
    expect(getFiles).toHaveBeenCalledWith('client-a', identity, null)

    await wrapper.get('[data-testid="pr-tab-conversation"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="pr-panel-changes"]').attributes('style')).toContain('display: none')
    expect(getFiles).toHaveBeenCalledTimes(1)
  })

  it('reads the conversation for the file threads when the Changes tab is opened first', async () => {
    await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })

    expect(getThreads).toHaveBeenCalledWith('client-a', identity)
    expect(getFiles).toHaveBeenCalledWith('client-a', identity, null)
  })

  it('reads the retained data under the coordinates of the newest review job when ProPR cannot read the changes live', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'code-quality' })
    expect(useRetained).not.toHaveBeenCalled()
    expect(wrapper.get('.code-quality-stub').text()).toBe('client-a|acme/shop|42')

    getFiles.mockResolvedValue(files({ source: 'unavailable', liveFailure: 'notCovered', revision: null, files: [] }))
    await wrapper.get('[data-testid="pr-tab-changes"]').trigger('click')
    await flushPromises()

    expect(useRetained).toHaveBeenCalledTimes(1)
    expect(useRetained).toHaveBeenCalledWith({ clientId: 'client-a', providerScopePath: 'https://git.example.com', repositoryId: 'acme/shop', pullRequestId: 42 })
  })

  it('marks new commits when the state of the pull request has another head commit than the shown files', async () => {
    vi.useFakeTimers()
    getState.mockResolvedValue({ source: 'live', liveFailure: null, stamp: 'stamp-1', headSha: 'a1' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(wrapper.get('.changes-new-commits').text()).toBe('false')

    getState.mockResolvedValue({ source: 'live', liveFailure: null, stamp: 'stamp-2', headSha: 'c3' })
    await vi.advanceTimersByTimeAsync(60_000)
    await flushPromises()

    expect(wrapper.get('.changes-new-commits').text()).toBe('true')
    // The shown files stay until the person loads the new commits.
    expect(getFiles).toHaveBeenCalledTimes(1)
  })

  it('reads the changes from the provider again on Refresh while the Changes tab shows the retained data', async () => {
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2' } })
    getFiles.mockResolvedValue(files({ source: 'unavailable', liveFailure: 'throttled', revision: null, files: [] }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(wrapper.get('.changes-source').text()).toBe('retained')

    getFiles.mockResolvedValue(files())
    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()

    expect(getFiles).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.changes-source').text()).toBe('live')

    // With live changes on screen, Refresh leaves the shown files to the notice about new commits.
    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()
    expect(refreshView).toHaveBeenCalledTimes(2)
    expect(getFiles).toHaveBeenCalledTimes(2)
  })

  it('gives the Changes tab the error of a failed read of the conversation and reads it again on request', async () => {
    getThreads.mockRejectedValue(new Error('The provider answered with an error.'))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(wrapper.get('.changes-comments-error').text()).toBe('The provider answered with an error.|false')

    getThreads.mockResolvedValue(conversation('Read again.'))
    await wrapper.get('.changes-comments-retry').trigger('click')
    await flushPromises()

    expect(getThreads).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.changes-comments-error').text()).toBe('|true')
  })

  it('reads the head commit of a review that completes while the Changes tab is open', async () => {
    vi.useFakeTimers()
    const review = { jobId: 'job-1', clientId: 'client-a', submittedAt: '2026-12-04T09:00:00Z', headSha: 'a1' }
    getOverview.mockResolvedValue(overview({ latestReview: { ...review, status: 'processing' } }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(getFiles).toHaveBeenCalledTimes(1)
    expect(wrapper.get('.changes-last-review').text()).toBe('')

    getFiles.mockResolvedValue(files({ lastReviewedHeadSha: 'a1' }))
    getOverview.mockResolvedValue(overview({ latestReview: { ...review, status: 'completed' } }))
    await vi.advanceTimersByTimeAsync(10_000)
    await flushPromises()

    expect(getFiles).toHaveBeenCalledTimes(2)
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, null)
    expect(wrapper.get('.changes-last-review').text()).toBe('a1')
  })

  it('reads the reviewed marks of the user for each new head commit of the live changes and on Refresh', async () => {
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2' } })
    getFiles.mockResolvedValue(files({ source: 'unavailable', liveFailure: 'throttled', revision: null, files: [] }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(getMarks).not.toHaveBeenCalled()

    getFiles.mockResolvedValue(files())
    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()
    expect(getMarks).toHaveBeenCalledTimes(1)
    expect(getMarks).toHaveBeenCalledWith('client-a', identity)

    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()
    expect(getMarks).toHaveBeenCalledTimes(2)

    getFiles.mockResolvedValue(files({ revision: { key: 'c3:b1:', headSha: 'c3', baseSha: 'b1', iteration: null } }))
    await wrapper.get('.changes-load-new').trigger('click')
    await flushPromises()
    expect(getMarks).toHaveBeenCalledTimes(3)
  })

  it('compares with the newest head commit at which the user marked files while the changes since that review are shown', async () => {
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2' } })
    getMarks.mockResolvedValue({ lastMarkedHeadSha: 'm1', liveFailure: null, liveFailureMessage: null, marks: [] })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(wrapper.get('.changes-last-marked').text()).toBe('m1')

    await wrapper.get('.changes-my-review').trigger('click')
    await flushPromises()
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, 'm1')

    getMarks.mockResolvedValue({ lastMarkedHeadSha: 'm2', liveFailure: null, liveFailureMessage: null, marks: [] })
    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, 'm2')
  })

  it('stores the marks that wait for their request when the view is left', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    await wrapper.get('.changes-mark').trigger('click')
    expect(setMarks).not.toHaveBeenCalled()

    wrapper.unmount()
    mounted.splice(mounted.indexOf(wrapper), 1)
    await flushPromises()

    expect(setMarks).toHaveBeenCalledWith('client-a', identity, 'a1', [{ path: 'src/cart.ts', reviewed: true }])
  })

  it('reads the changes of the newly selected client', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(getFiles).toHaveBeenLastCalledWith('client-a', identity, null)

    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await wrapper.get('[data-testid="pr-client-select"]').setValue('client-b')
    await flushPromises()

    expect(getFiles).toHaveBeenLastCalledWith('client-b', identity, null)
    expect(getFiles).toHaveBeenCalledTimes(2)
  })

  // The tab shows the number of commits, so ProPR reads them once the view shows the pull request, and the tab panel is
  // mounted on its first selection.
  it('shows the number of commits on the Commits tab and keeps the selected commit in the address', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    expect(getCommits).toHaveBeenCalledWith('client-a', identity)
    expect(wrapper.findAll('[role="tab"]').map(tab => tab.attributes('data-testid')))
      .toEqual(['pr-tab-conversation', 'pr-tab-changes', 'pr-tab-commits', 'pr-tab-reviews', 'pr-tab-code-quality'])
    expect(wrapper.get('[data-testid="pr-tab-count"]').text()).toBe('2')
    expect(wrapper.get('[data-testid="pr-tab-count"]').attributes('title')).toBe('The pull request has 2 commits.')
    expect(wrapper.find('[data-testid="pr-panel-commits"]').exists()).toBe(false)

    await wrapper.get('[data-testid="pr-tab-commits"]').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.tab).toBe('commits')
    expect(wrapper.get('.commits-stub-commit').text()).toBe('')

    await wrapper.get('.commits-stub-select').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.commit).toBe(NEWER_COMMIT)
    expect(wrapper.get('.commits-stub-commit').text()).toBe(NEWER_COMMIT)

    await wrapper.get('.commits-stub-back').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query.commit).toBeUndefined()
    expect(router.currentRoute.value.query.tab).toBe('commits')
    expect(getCommits).toHaveBeenCalledTimes(1)
  })

  it('opens the commit that the address names in lower case and lists the commits for a malformed one', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'commits', commit: NEWER_COMMIT.toUpperCase() })
    expect(wrapper.get('.commits-stub-commit').text()).toBe(NEWER_COMMIT)

    await router.replace({ query: { ...router.currentRoute.value.query, commit: 'c2c2c2' } })
    await flushPromises()
    expect(wrapper.get('.commits-stub-commit').text()).toBe('')
  })

  it('shows the limit on the tab for a truncated list and no number when ProPR could not read the commits', async () => {
    getCommits.mockResolvedValue(commitList({ truncated: true }))
    const truncated = await open({ ...identityQuery, clientId: 'client-a' })
    expect(truncated.get('[data-testid="pr-tab-count"]').text()).toBe('2+')
    expect(truncated.get('[data-testid="pr-tab-count"]').attributes('title')).toBe('The pull request has more than 2 commits.')

    getCommits.mockResolvedValue(commitList({ source: 'unavailable', liveFailure: 'throttled', revision: null, commits: [] }))
    const failed = await open({ ...identityQuery, clientId: 'client-a' })
    expect(failed.get('[data-testid="pr-tab-commits"]').text()).toBe('Commits')
    expect(failed.find('[data-testid="pr-tab-count"]').exists()).toBe(false)
  })

  it('reads the commits once for the first overview and again when a later overview names a head for the first time', async () => {
    vi.useFakeTimers()
    const review = { jobId: 'job-1', clientId: 'client-a', submittedAt: '2026-12-04T09:00:00Z', headSha: 'a1', status: 'processing' as const }
    getOverview.mockResolvedValue(overview({ headSha: null, latestReview: review }))
    await open({ ...identityQuery, clientId: 'client-a' })
    expect(getCommits).toHaveBeenCalledTimes(1)

    getOverview.mockResolvedValue(overview({ headSha: 'a1', latestReview: review }))
    await vi.advanceTimersByTimeAsync(10_000)
    await flushPromises()

    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(getCommits).toHaveBeenCalledTimes(2)
  })

  it('reads the commits again on Refresh and for another client', async () => {
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2' } })
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()
    expect(getCommits).toHaveBeenCalledTimes(2)

    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await wrapper.get('[data-testid="pr-client-select"]').setValue('client-b')
    await flushPromises()
    expect(getCommits).toHaveBeenLastCalledWith('client-b', identity)
  })

  it('omits the Code Quality tab when the capability is unavailable', async () => {
    codeInsights = false
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'code-quality' })

    expect(wrapper.find('[data-testid="pr-tab-code-quality"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pr-tab-conversation"]').attributes('aria-selected')).toBe('true')
  })

  it('offers blocking to an administrator of the client and blocks with the coordinates of the client', async () => {
    roles.set('client-a', 2)
    blockPr.mockResolvedValue(undefined)
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    const item = wrapper.get('.pr-actions-menu .overflow-menu-item')
    expect(item.text()).toContain('Block PR')
    await item.trigger('click')
    await flushPromises()

    expect(blockPr).toHaveBeenCalledWith('client-a', { providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', pullRequestId: 42 })
    expect(getOverview).toHaveBeenCalledTimes(2)
  })

  it('offers unblocking for a blocked pull request and no menu to a user without the administrator role', async () => {
    roles.set('client-a', 2)
    getOverview.mockResolvedValue(overview({ blocked: true }))
    const admin = await open({ ...identityQuery, clientId: 'client-a' })
    expect(admin.get('.pr-actions-menu .overflow-menu-item').text()).toContain('Unblock PR')

    roles.set('client-a', 0)
    const user = await open({ ...identityQuery, clientId: 'client-a' })
    expect(user.find('.pr-actions-menu').exists()).toBe(false)
  })

  // A block made outside the view is stored under the coordinates of a review job, which spell the scope and the
  // repository differently from the index. The view lifts it under those coordinates and reads the view again.
  it('lifts a block under the coordinates where it is stored', async () => {
    roles.set('client-a', 2)
    const jobCoordinates = { providerScopePath: 'https://git.example.com/', providerProjectKey: 'Acme', repositoryId: 'acme/shop' }
    getOverview.mockResolvedValueOnce(overview({ blocked: true, blockedCoordinates: [jobCoordinates] })).mockResolvedValue(overview())
    unblockPr.mockResolvedValue(undefined)
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    const item = wrapper.get('.pr-actions-menu .overflow-menu-item')
    expect(item.text()).toContain('Unblock PR')
    await item.trigger('click')
    await flushPromises()

    expect(unblockPr).toHaveBeenCalledTimes(1)
    expect(unblockPr).toHaveBeenCalledWith('client-a', { ...jobCoordinates, pullRequestId: 42 })
    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.pr-actions-menu .overflow-menu-item').text()).toContain('Block PR')
  })

  // The second unblock request is still sent to the client of the operation when another client is selected while
  // the first one runs.
  it('lifts every block in the client the unblock started in', async () => {
    roles.set('client-a', 2)
    roles.set('client-b', 2)
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    const first = { providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7' }
    const second = { providerScopePath: 'https://git.example.com/', providerProjectKey: 'Acme', repositoryId: 'acme/shop' }
    getOverview.mockResolvedValue(overview({ blocked: true, blockedCoordinates: [first, second] }))
    let release: () => void = () => {}
    unblockPr.mockImplementationOnce(() => new Promise<void>((resolve) => { release = resolve })).mockResolvedValue(undefined)
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('.pr-actions-menu .overflow-menu-item').trigger('click')
    await router.replace({ query: { ...identityQuery, clientId: 'client-b' } })
    release()
    await flushPromises()

    expect(unblockPr.mock.calls).toEqual([
      ['client-a', { ...first, pullRequestId: 42 }],
      ['client-a', { ...second, pullRequestId: 42 }],
    ])
  })

  // After the bare view address, the same pull request is read again with its clients.
  it('reads the clients again after the address named no pull request', async () => {
    await open({ ...identityQuery, clientId: 'client-a' })
    await router.replace({ name: 'pull-request-view', query: {} })
    await flushPromises()
    await router.replace({ name: 'pull-request-view', query: { ...identityQuery, clientId: 'client-a' } })
    await flushPromises()

    expect(listClients).toHaveBeenCalledTimes(2)
    expect(getOverview).toHaveBeenCalledTimes(2)
  })

  it('offers a review of the current state when new commits wait, and reads the view again once it is queued', async () => {
    getOverview.mockResolvedValue(overview({ pendingReview: { revisionKey: 'b2', reviewedRevisionKey: null, detectedAt: null } }))
    submitReview.mockResolvedValue({ outcome: 'submitted', reason: null })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(wrapper.text()).toContain('The files have not been reviewed yet.')
    const button = wrapper.findAll('button').find((candidate) => candidate.text().includes('Review current state'))!
    await button.trigger('click')
    await flushPromises()

    expect(submitReview).toHaveBeenCalledWith('client-a', { providerScopePath: 'https://git.example.com', providerProjectKey: 'acme', repositoryId: '7', pullRequestId: 42 })
    expect(wrapper.text()).toContain('Review requested.')
    expect(getOverview).toHaveBeenCalledTimes(2)
  })

  // Starting a review reads the view again. The result of the start stays on screen during and after that read.
  it('keeps the result of a header action when the view is read again after it', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('.row-actions-start').trigger('click')
    await flushPromises()

    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.action-message').text()).toBe('Review started.')
  })

  it('clears the results of the actions when another client is selected', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    getOverview.mockResolvedValue(overview({ pendingReview: { revisionKey: 'b2', reviewedRevisionKey: null, detectedAt: null } }))
    submitReview.mockResolvedValue({ outcome: 'duplicateActiveJob', reason: null })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    await wrapper.get('.row-actions-start').trigger('click')
    await wrapper.findAll('button').find((candidate) => candidate.text().includes('Review current state'))!.trigger('click')
    await flushPromises()
    expect(wrapper.find('.action-message').exists()).toBe(true)
    expect(wrapper.text()).toContain('A review of this revision is already running.')

    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await wrapper.get('[data-testid="pr-client-select"]').setValue('client-b')
    await flushPromises()

    expect(wrapper.find('.action-message').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('A review of this revision is already running.')
  })

  it('tells a client viewer that new commits wait without offering the review', async () => {
    roles.set('client-a', -1)
    getOverview.mockResolvedValue(overview({ pendingReview: { revisionKey: 'b2', reviewedRevisionKey: 'a1', detectedAt: null } }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(wrapper.text()).toContain('The files were last reviewed at revision a1.')
    expect(wrapper.findAll('button').some((candidate) => candidate.text().includes('Review current state'))).toBe(false)
  })

  // The header shows Stop while the review of the selected client runs. The view reads the overview again at the
  // interval of the pull request list, so Stop changes to Start once the overview reports the finished review. After
  // that the view reads nothing more.
  it('reads the overview again while the review runs, so Stop changes to Start once it has finished', async () => {
    vi.useFakeTimers()
    const review = { jobId: 'job-1', clientId: 'client-a', submittedAt: '2026-12-04T09:00:00Z', headSha: 'a1' }
    getOverview.mockResolvedValue(overview({ latestReview: { ...review, status: 'processing' } }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' }, undefined, { PullRequestRowActions: false })

    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(true)

    getOverview.mockResolvedValue(overview({ latestReview: { ...review, status: 'completed' } }))
    await vi.advanceTimersByTimeAsync(10_000)
    await flushPromises()

    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pull-request-start"]').exists()).toBe(true)

    await vi.advanceTimersByTimeAsync(30_000)
    expect(getOverview).toHaveBeenCalledTimes(2)
  })

  // The newer review of the selected client completed while an older review still runs. The header shows Stop from the
  // reported unfinished review and reads the overview again until the older review has finished as well.
  it('shows Stop and reads the overview again while an older review runs after the latest review has completed', async () => {
    vi.useFakeTimers()
    const latestReview = { jobId: 'job-2', clientId: 'client-a', submittedAt: '2026-12-04T09:10:00Z', headSha: 'a1', status: 'completed' as const }
    getOverview.mockResolvedValue(overview({ latestReview, hasActiveReview: true, hasRunningReview: true }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' }, undefined, { PullRequestRowActions: false })

    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(true)

    await vi.advanceTimersByTimeAsync(10_000)
    await flushPromises()
    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(true)

    getOverview.mockResolvedValue(overview({ latestReview }))
    await vi.advanceTimersByTimeAsync(10_000)
    await flushPromises()
    expect(getOverview).toHaveBeenCalledTimes(3)
    expect(wrapper.find('[data-testid="pull-request-stop"]').exists()).toBe(false)

    await vi.advanceTimersByTimeAsync(30_000)
    expect(getOverview).toHaveBeenCalledTimes(3)
  })

  it('reads the overview again only while the page is visible and the view is mounted', async () => {
    vi.useFakeTimers()
    const latestReview = { jobId: 'job-1', clientId: 'client-a', submittedAt: '2026-12-04T09:00:00Z', headSha: 'a1', status: 'pending' as const }
    getOverview.mockResolvedValue(overview({ latestReview }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')

    document.dispatchEvent(new Event('visibilitychange'))
    await vi.advanceTimersByTimeAsync(30_000)
    expect(getOverview).toHaveBeenCalledTimes(1)

    visibility.mockReturnValue('visible')
    document.dispatchEvent(new Event('visibilitychange'))
    await flushPromises()
    expect(getOverview).toHaveBeenCalledTimes(2)

    wrapper.unmount()
    mounted.splice(mounted.indexOf(wrapper), 1)
    await vi.advanceTimersByTimeAsync(30_000)
    expect(getOverview).toHaveBeenCalledTimes(2)
    visibility.mockRestore()
  })
  it('reads the state and then the conversation of the selected client and passes the conversation to the tab', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(getState).toHaveBeenCalledWith('client-a', identity)
    expect(getThreads).toHaveBeenCalledWith('client-a', identity)
    expect(getState.mock.invocationCallOrder[0]).toBeLessThan(getThreads.mock.invocationCallOrder[0]!)
    expect(wrapper.get('.conversation-body').text()).toBe('Looks good.')
  })

  it('reads no conversation while another tab is shown and reads it when the Conversation tab is opened', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'reviews' })
    expect(getThreads).not.toHaveBeenCalled()

    await wrapper.get('[data-testid="pr-tab-conversation"]').trigger('click')
    await flushPromises()
    expect(getThreads).toHaveBeenCalledTimes(1)
  })

  it('reads the state every minute while the page is visible and reads the content again when the stamp changes', async () => {
    vi.useFakeTimers()
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    expect(getState).toHaveBeenCalledTimes(1)
    expect(getOverview).toHaveBeenCalledTimes(1)

    await vi.advanceTimersByTimeAsync(60_000)
    expect(getState).toHaveBeenCalledTimes(2)
    expect(getThreads).toHaveBeenCalledTimes(1)

    getState.mockResolvedValue({ source: 'live', liveFailure: null, stamp: 'stamp-2' })
    getThreads.mockResolvedValue(conversation('Answered.'))
    await vi.advanceTimersByTimeAsync(60_000)
    expect(getThreads).toHaveBeenCalledTimes(2)
    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.conversation-body').text()).toBe('Answered.')

    const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')
    document.dispatchEvent(new Event('visibilitychange'))
    const reads = getState.mock.calls.length
    await vi.advanceTimersByTimeAsync(180_000)
    expect(getState).toHaveBeenCalledTimes(reads)

    // A page that becomes visible again reads the state at once.
    visibility.mockReturnValue('visible')
    document.dispatchEvent(new Event('visibilitychange'))
    await flushPromises()
    expect(getState).toHaveBeenCalledTimes(reads + 1)

    wrapper.unmount()
    mounted.splice(mounted.indexOf(wrapper), 1)
    await vi.advanceTimersByTimeAsync(180_000)
    expect(getState).toHaveBeenCalledTimes(reads + 1)
    visibility.mockRestore()
  })

  it('keeps the loaded conversation after a failed thread read and reads the threads again at the next poll', async () => {
    vi.useFakeTimers()
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    getState.mockResolvedValue({ source: 'live', liveFailure: null, stamp: 'stamp-2' })
    getThreads.mockRejectedValueOnce(new Error('The provider did not answer.'))
    await vi.advanceTimersByTimeAsync(60_000)
    expect(getThreads).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.conversation-body').text()).toBe('Looks good.')
    expect(wrapper.get('.conversation-error-text').text()).toBe('The provider did not answer.')

    getThreads.mockResolvedValue(conversation('Answered.'))
    await vi.advanceTimersByTimeAsync(60_000)
    expect(getThreads).toHaveBeenCalledTimes(3)
    expect(wrapper.get('.conversation-body').text()).toBe('Answered.')
    expect(wrapper.get('.conversation-error-text').text()).toBe('')
  })

  it('reads the conversation again at the next poll after a failed first read', async () => {
    vi.useFakeTimers()
    getThreads.mockRejectedValueOnce(new Error('The provider did not answer.'))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    expect(wrapper.get('.conversation-error-text').text()).toBe('The provider did not answer.')

    await vi.advanceTimersByTimeAsync(60_000)
    expect(getThreads).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.conversation-body').text()).toBe('Looks good.')
    expect(wrapper.get('.conversation-error-text').text()).toBe('')
  })

  it('shows no refresh error of a client that is no longer selected', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    let fail: (reason: Error) => void = () => {}
    refreshView.mockReturnValue(new Promise((_, reject) => { fail = reject }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await wrapper.get('[data-testid="pr-client-select"]').setValue('client-b')
    await flushPromises()
    fail(new Error('The provider did not answer.'))
    await flushPromises()

    expect(wrapper.find('[data-testid="pr-view-refresh-message"]').exists()).toBe(false)
  })

  it('refreshes the pull request and reads the overview and the conversation again', async () => {
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2' } })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    getThreads.mockResolvedValue(conversation('Read again.'))
    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()

    expect(refreshView).toHaveBeenCalledWith('client-a', identity)
    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(getThreads).toHaveBeenCalledTimes(2)
    expect(wrapper.get('.conversation-body').text()).toBe('Read again.')
  })

  it('shows the wait after a refused refresh and enables the button again once it has passed', async () => {
    vi.useFakeTimers()
    refreshView.mockResolvedValue({ refreshed: false, retryAfterSeconds: 7, message: 'Too soon.' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="pr-view-refresh-message"]').text()).toBe('ProPR refreshed this pull request a moment ago. Refresh again in 7 seconds.')
    expect(wrapper.get('[data-testid="pr-view-refresh"]').attributes('disabled')).toBeDefined()
    expect(getThreads).toHaveBeenCalledTimes(1)

    await vi.advanceTimersByTimeAsync(7_000)
    expect(wrapper.get('[data-testid="pr-view-refresh"]').attributes('disabled')).toBeUndefined()
    expect(wrapper.find('[data-testid="pr-view-refresh-message"]').exists()).toBe(false)
  })

  it('offers to refresh the pull request list for an unknown pull request and loads the view again afterwards', async () => {
    vi.useFakeTimers()
    getOverview.mockResolvedValue(null)
    refreshList.mockResolvedValue([{ clientId: 'client-a', forced: true, retryAt: null }])
    listPullRequests
      .mockResolvedValueOnce({ clients: [{ clientId: 'client-a', refreshing: true }] })
      .mockResolvedValueOnce({ clients: [{ clientId: 'client-a', refreshing: false }] })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    expect(wrapper.get('[data-testid="pr-view-not-found"]').text()).toBe('ProPR does not know this pull request in this client.')

    getOverview.mockResolvedValue(overview())
    await wrapper.get('[data-testid="pr-view-refresh-list"]').trigger('click')
    await flushPromises()
    expect(refreshList).toHaveBeenCalledWith('client-a')
    expect(getOverview).toHaveBeenCalledTimes(1)

    await vi.advanceTimersByTimeAsync(3_000)
    expect(listPullRequests).toHaveBeenCalledTimes(1)
    expect(getOverview).toHaveBeenCalledTimes(1)

    await vi.advanceTimersByTimeAsync(3_000)
    expect(listPullRequests).toHaveBeenCalledWith({ clientId: 'client-a', limit: 1 })
    expect(listClients).toHaveBeenCalledTimes(2)
    expect(getOverview).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="pr-view-not-found"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pr-view-title"]').text()).toBe('Validate the cart total')
  })

  it('shows a notice when the refreshed pull request list does not contain the pull request either', async () => {
    vi.useFakeTimers()
    getOverview.mockResolvedValue(null)
    refreshList.mockResolvedValue([{ clientId: 'client-a', forced: true, retryAt: null }])
    listPullRequests.mockResolvedValue({ clients: [{ clientId: 'client-a', refreshing: false }] })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-view-refresh-list"]').trigger('click')
    await vi.advanceTimersByTimeAsync(3_000)

    expect(wrapper.get('[data-testid="pr-view-refresh-list-message"]').text()).toBe('The refreshed pull request list does not contain this pull request either.')
  })

  it('gives the time of the next possible refresh when ProPR refused to refresh the pull request list', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-04T10:00:00Z'))
    getOverview.mockResolvedValue(null)
    refreshList.mockResolvedValue([{ clientId: 'client-a', forced: false, retryAt: '2026-12-04T10:00:21Z' }])
    listPullRequests.mockResolvedValue({ clients: [{ clientId: 'client-a', clientName: 'Acme Corp', refreshing: false }] })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-view-refresh-list"]').trigger('click')
    await vi.advanceTimersByTimeAsync(3_000)

    expect(wrapper.get('[data-testid="pr-view-refresh-list-message"]').text())
      .toBe('ProPR refreshed the pull request list a moment ago and started no new refresh. Refresh the list again in 18 seconds.')
  })

  it('lists the refused clients when ProPR refreshed only some of them', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-04T10:00:00Z'))
    getOverview.mockResolvedValue(null)
    refreshList.mockResolvedValue([
      { clientId: 'client-a', forced: true, retryAt: null },
      { clientId: 'client-b', forced: false, retryAt: '2026-12-04T10:00:13Z' },
    ])
    listPullRequests.mockResolvedValue({ clients: [
      { clientId: 'client-a', clientName: 'Acme Corp', refreshing: false },
      { clientId: 'client-b', clientName: 'Umbrella Corp', refreshing: false },
    ] })
    listClients.mockResolvedValue({ clients: [], defaultClientId: null })
    const wrapper = await open({ ...identityQuery })
    expect(wrapper.get('[data-testid="pr-view-not-found"]').text()).toBe('None of your clients reaches this pull request.')

    await wrapper.get('[data-testid="pr-view-refresh-list"]').trigger('click')
    await vi.advanceTimersByTimeAsync(3_000)

    expect(refreshList).toHaveBeenCalledWith(null)
    expect(wrapper.get('[data-testid="pr-view-refresh-list-message"]').text()).toBe(
      'The refreshed pull request list does not contain this pull request. ProPR refreshed the list of Umbrella Corp a moment ago '
      + 'and started no new refresh for it. Refresh the list again in 10 seconds.')
  })

  it('shows that the refresh is still running when a client still refreshes after the last read', async () => {
    vi.useFakeTimers()
    getOverview.mockResolvedValue(null)
    refreshList.mockResolvedValue([{ clientId: 'client-a', forced: true, retryAt: null }])
    listPullRequests.mockResolvedValue({ clients: [{ clientId: 'client-a', clientName: 'Acme Corp', refreshing: true }] })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-view-refresh-list"]').trigger('click')
    await vi.advanceTimersByTimeAsync(120_000)

    expect(listPullRequests).toHaveBeenCalledTimes(40)
    expect(wrapper.get('[data-testid="pr-view-refresh-list-message"]').text())
      .toBe('ProPR is still refreshing the pull request list. Reload this page when the refresh has finished.')
  })

  it('clears the focus request of the Changes tab when another client is selected', async () => {
    listClients.mockResolvedValue({ clients: [client(), client({ clientId: 'client-b', clientName: 'Umbrella Corp' })], defaultClientId: 'client-a' })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    await wrapper.get('.conversation-locate').trigger('click')
    await flushPromises()
    expect(wrapper.get('.changes-focus').text()).toBe('src/cart.ts:40')

    getOverview.mockResolvedValue(overview({ clientId: 'client-b', clientName: 'Umbrella Corp' }))
    await wrapper.get('[data-testid="pr-client-select"]').setValue('client-b')
    await flushPromises()

    expect(router.currentRoute.value.query.clientId).toBe('client-b')
    expect(router.currentRoute.value.query.tab).toBe('changes')
    expect(wrapper.get('.changes-focus').text()).toBe('')
  })

  it('opens the file and line of a thread in the Changes tab', async () => {
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('.conversation-locate').trigger('click')
    await flushPromises()

    expect(router.currentRoute.value.query.tab).toBe('changes')
    expect(wrapper.get('.changes-focus').text()).toBe('src/cart.ts:40')
  })

  it('resolves images without a host against the GitLab project and the other providers against the host', async () => {
    const gitLab = { provider: 'gitLab' as const, host: 'https://gitlab.example.com/', repository: 'acme/shop', number: 42 }
    getOverview.mockResolvedValue(overview({ identity: gitLab }))
    const wrapper = await open({ provider: 'gitLab', host: 'https://gitlab.example.com', repository: 'acme/shop', number: '42', clientId: 'client-a' })
    expect(JSON.parse(wrapper.get('.conversation-image-base').text())).toEqual({ host: 'https://gitlab.example.com', project: 'https://gitlab.example.com/acme/shop' })

    getOverview.mockResolvedValue(overview())
    const forgejo = await open({ ...identityQuery, clientId: 'client-a' })
    expect(JSON.parse(forgejo.get('.conversation-image-base').text())).toEqual({ host: 'https://git.example.com' })
  })

  it('shows the vote control and the readiness line, and reads the access from the provider again on Refresh', async () => {
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2' } })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(getActionAccess).toHaveBeenCalledWith('client-a', identity, false)
    expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approve')
    expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Blocked')
    expect(wrapper.get('[data-testid="pr-readiness-blocker"]').text()).toBe('ci/build (failed)')

    await wrapper.get('[data-testid="pr-view-refresh"]').trigger('click')
    await flushPromises()
    expect(getActionAccess).toHaveBeenLastCalledWith('client-a', identity, true)
  })

  it('shows a Client viewer the readiness and the reason at the account, and no vote control', async () => {
    const message = 'Your role in Acme Corp allows reading this pull request. Voting and changing it need the role Client user.'
    getActionAccess.mockResolvedValue(actionAccess({ token: null, code: 'action_role', message }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(wrapper.find('[data-testid="pr-vote-control"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Blocked')
    await wrapper.get('[data-testid="pr-account"]').trigger('click')
    expect(wrapper.get('[data-testid="pr-account-panel"]').text()).toContain(message)
  })

  it('casts a vote with the head of the shown changes and reads the overview and the conversation again', async () => {
    castVote.mockResolvedValue({ applied: true, outcome: 'voted', access: actionAccess({ currentVote: 'approve' }) })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    const overviewReads = getOverview.mock.calls.length
    const conversationReads = getThreads.mock.calls.length

    getOverview.mockResolvedValue(overview({ votes: 'approved' }))
    await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
    await flushPromises()

    expect(castVote).toHaveBeenCalledWith('client-a', identity, 'approve', 'a1', null)
    expect(wrapper.get('[data-testid="pr-vote-main"]').text()).toBe('Approved')
    expect(getOverview).toHaveBeenCalledTimes(overviewReads + 1)
    expect(getThreads).toHaveBeenCalledTimes(conversationReads + 1)
  })

  it('opens the Changes tab with the new commits from the notice of a vote on an earlier head commit', async () => {
    castVote.mockResolvedValue({
      applied: false, code: 'revision_changed', message: 'New commits arrived.', retryAfterSeconds: null, providerStatus: null,
      revision: { key: 'c3:b1:', headSha: 'c3', baseSha: 'b1', iteration: null }, state: null,
    })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
    await flushPromises()
    expect(castVote).toHaveBeenCalledWith('client-a', identity, 'approve', 'r1', null)
    expect(wrapper.get('[data-testid="pr-vote-notice"]').text()).toContain('The pull request has new commits.')

    getFiles.mockResolvedValue(files({ revision: { key: 'c3:b1:', headSha: 'c3', baseSha: 'b1', iteration: null } }))
    await wrapper.get('[data-testid="pr-vote-load-new-commits"]').trigger('click')
    await flushPromises()

    expect(wrapper.find('[data-testid="pr-vote-notice"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="pr-tab-changes"]').attributes('aria-selected')).toBe('true')
    expect(getFiles).toHaveBeenCalledTimes(1)
    expect(wrapper.get('.changes-head').text()).toBe('c3')
    expect(getActionAccess).toHaveBeenLastCalledWith('client-a', identity, true)

    // The next vote carries the head commit of the loaded changes.
    castVote.mockResolvedValue({ applied: true, outcome: 'voted', access: actionAccess({ currentVote: 'approve' }) })
    await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
    await flushPromises()
    expect(castVote).toHaveBeenLastCalledWith('client-a', identity, 'approve', 'c3', null)
  })

  it('merges from the header with the head of the readiness and reads the overview and the conversation again', async () => {
    getActionAccess.mockResolvedValue(mergeableAccess())
    getOverview.mockResolvedValue(overview({ headSha: 'r1' }))
    getFiles.mockResolvedValue(files({ revision: { key: 'r1:b1:', headSha: 'r1', baseSha: 'b1', iteration: null } }))
    mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: mergedAccess(), note: null })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    const overviewReads = getOverview.mock.calls.length
    const conversationReads = getThreads.mock.calls.length

    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    const dialog = mergeDialog()
    expect(dialog.get('[data-testid="pr-merge-title"]').text()).toBe('Merge pull request #42')
    expect(dialog.get('[data-testid="pr-merge-head"]').text()).toBe('Merges the head commit r1')
    expect(getActionAccess).toHaveBeenLastCalledWith('client-a', identity, true)
    getOverview.mockResolvedValue(overview({ state: 'merged', headSha: 'r1' }))
    await dialog.get('form').trigger('submit')
    await flushPromises()

    expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, { headSha: 'r1', strategy: 'merge', deleteSourceBranch: false })
    expect(document.body.querySelector('[data-testid="pr-merge-dialog"]')).toBeNull()
    expect(wrapper.find('[data-testid="pr-merge-button"]').exists()).toBe(false)
    expect(getOverview).toHaveBeenCalledTimes(overviewReads + 1)
    expect(getThreads).toHaveBeenCalledTimes(conversationReads + 1)
  })

  // The actions of bob's open pull request on Forgejo: a close, a conversion to a draft with its note, and no reopening
  // and no publishing.
  const stateEntries = [
    { name: 'merge', label: 'Merge', available: false, code: 'merge_blocked', message: 'Forgejo does not merge the pull request now: ci/build.' },
    { name: 'close', label: 'Close', available: true, code: null, message: null },
    { name: 'reopen', label: 'Reopen', available: false, code: 'state_changed', message: 'This pull request is open.' },
    { name: 'ready', label: 'Mark as ready', available: false, code: 'state_changed', message: 'This pull request is not a draft.' },
    { name: 'draft', label: 'Mark as draft', available: true, code: null, message: 'Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.' },
  ]

  it('lists the state actions with their reasons and notes, and Block below them for a Client administrator', async () => {
    roles.set('client-a', 2)
    getActionAccess.mockResolvedValue(actionAccess({ actions: stateEntries }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    const entries = wrapper.findAll('[data-testid="pr-state-action"]')
    expect(entries.map((entry) => entry.text())).toEqual(['Close', 'Reopen', 'Mark as ready', 'Mark as draft'])
    expect(entries.map((entry) => entry.attributes('disabled') !== undefined)).toEqual([false, true, true, false])
    expect(wrapper.findAll('[data-testid="pr-state-action-message"]').map((message) => message.text())).toEqual([
      'This pull request is open.',
      'This pull request is not a draft.',
      'Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.',
    ])
    expect(wrapper.findAll('.pr-actions-menu .overflow-menu-item').at(-1)!.text()).toContain('Block PR')
  })

  // The actions of the same pull request after the close: a reopening, nothing else.
  const closedEntries = [
    { name: 'merge', label: 'Merge', available: false, code: 'state_changed', message: 'This pull request is closed.' },
    { name: 'close', label: 'Close', available: false, code: 'state_changed', message: 'This pull request is already closed.' },
    { name: 'reopen', label: 'Reopen', available: true, code: null, message: null },
    { name: 'ready', label: 'Mark as ready', available: false, code: 'state_changed', message: 'This pull request is closed.' },
    { name: 'draft', label: 'Mark as draft', available: false, code: 'state_changed', message: 'This pull request is closed.' },
  ]

  it('closes the pull request after the confirmation and reads the overview and the conversation again', async () => {
    getActionAccess.mockResolvedValue(actionAccess({ actions: stateEntries }))
    let answer!: (value: unknown) => void
    changeState.mockReturnValue(new Promise((resolve) => { answer = resolve }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    const overviewReads = getOverview.mock.calls.length
    const conversationReads = getThreads.mock.calls.length

    await wrapper.get('[data-testid="pr-state-action"][data-action="close"]').trigger('click')
    expect(wrapper.get('.confirm-dialog p').text()).toBe('Close pull request #42? Forgejo closes it without merging. You can reopen it later.')
    expect(changeState).not.toHaveBeenCalled()
    await wrapper.get('.confirm-dialog .btn-danger').trigger('click')
    expect(wrapper.get('[data-testid="pr-state-action-running"]').text()).toBe('Closing the pull request…')
    getOverview.mockResolvedValue(overview({ state: 'closed' }))
    answer({ applied: true, outcome: 'closed', access: actionAccess({ votes: [], actions: closedEntries }), note: null })
    await flushPromises()

    expect(changeState).toHaveBeenCalledWith('client-a', identity, 'close')
    expect(wrapper.find('.confirm-dialog').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pr-state-action-running"]').exists()).toBe(false)
    expect(getOverview).toHaveBeenCalledTimes(overviewReads + 1)
    expect(getThreads).toHaveBeenCalledTimes(conversationReads + 1)
    expect(wrapper.get('[data-testid="pr-view-state"]').text()).toBe('Closed')
    const entries = wrapper.findAll('[data-testid="pr-state-action"]')
    expect(entries.map((entry) => entry.attributes('disabled') !== undefined)).toEqual([true, false, true, true])
    expect(wrapper.findAll('[data-testid="pr-state-action-message"]').map((message) => message.text())).toEqual([
      'This pull request is already closed.',
      'This pull request is closed.',
      'This pull request is closed.',
    ])
  })

  it('disables the vote control while a state action runs and the state actions while a vote runs', async () => {
    getActionAccess.mockResolvedValue(actionAccess({ actions: stateEntries }))
    let changed!: (value: unknown) => void
    changeState.mockReturnValue(new Promise((resolve) => { changed = resolve }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    const enabled = () => wrapper.findAll('[data-testid="pr-state-action"]').map((entry) => entry.attributes('disabled') === undefined)

    await wrapper.get('[data-testid="pr-state-action"][data-action="draft"]').trigger('click')
    expect(wrapper.get('[data-testid="pr-vote-main"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="pr-vote-menu-toggle"]').attributes('disabled')).toBeDefined()
    changed({ applied: true, outcome: 'drafted', access: actionAccess({ actions: stateEntries }), note: null })
    await flushPromises()
    expect(wrapper.get('[data-testid="pr-vote-main"]').attributes('disabled')).toBeUndefined()

    let voted!: (value: unknown) => void
    castVote.mockReturnValue(new Promise((resolve) => { voted = resolve }))
    await wrapper.get('[data-testid="pr-vote-main"]').trigger('click')
    await flushPromises()
    expect(enabled()).toEqual([false, false, false, false])
    voted({ applied: true, outcome: 'voted', access: actionAccess({ currentVote: 'approve', actions: stateEntries }) })
    await flushPromises()
    expect(enabled()).toEqual([true, false, false, true])
  })

  it('disables the merge while a state action runs and the state actions while a merge runs', async () => {
    const access = mergeableAccess({ actions: [{ name: 'merge', label: 'Merge', available: true, code: null, message: null }, ...stateEntries.slice(1)] })
    getActionAccess.mockResolvedValue(access)
    getOverview.mockResolvedValue(overview({ headSha: 'r1' }))
    let changed!: (value: unknown) => void
    changeState.mockReturnValue(new Promise((resolve) => { changed = resolve }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })
    const enabled = () => wrapper.findAll('[data-testid="pr-state-action"]').map((entry) => entry.attributes('disabled') === undefined)

    await wrapper.get('[data-testid="pr-state-action"][data-action="draft"]').trigger('click')
    expect(wrapper.get('[data-testid="pr-merge-button"]').attributes('disabled')).toBeDefined()
    changed({ applied: true, outcome: 'drafted', access, note: null })
    await flushPromises()
    expect(wrapper.get('[data-testid="pr-merge-button"]').attributes('disabled')).toBeUndefined()

    let merged!: (value: unknown) => void
    mergePullRequest.mockReturnValue(new Promise((resolve) => { merged = resolve }))
    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    await mergeDialog().get('form').trigger('submit')
    expect(mergePullRequest).toHaveBeenCalledTimes(1)
    expect(enabled()).toEqual([false, false, false, false])
    expect(wrapper.get('[data-testid="pr-vote-main"]').attributes('disabled')).toBeDefined()
    merged({ applied: true, outcome: 'merged', access: mergedAccess(), note: null })
    await flushPromises()
  })

  it('shows the refusal of a state action below the header with the link to the settings', async () => {
    getActionAccess.mockResolvedValue(actionAccess({ actions: stateEntries }))
    changeState.mockResolvedValue({
      applied: false, code: 'token_permission', message: 'Forgejo refused to change the title with your token (HTTP 403).',
      retryAfterSeconds: null, providerStatus: 403, revision: null, state: null, blockers: null,
    })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-state-action"][data-action="draft"]').trigger('click')
    await flushPromises()

    const notice = wrapper.get('[data-testid="pr-state-action-notice"]')
    expect(notice.text()).toContain('Forgejo refused to change the title with your token (HTTP 403).')
    expect(notice.find('[data-testid="comment-settings-link"]').exists()).toBe(true)
  })

  it('shows a Client viewer no menu of state actions', async () => {
    getActionAccess.mockResolvedValue(actionAccess({
      token: null, code: 'action_role', message: 'Your role in Acme Corp allows reading this pull request.',
      actions: stateEntries.map((entry) => ({ ...entry, available: false, code: 'action_role', message: null })),
    }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(wrapper.find('.pr-actions-menu').exists()).toBe(false)
  })

  it('leaves out the votes, the merge, the state actions, the comments and the account without the license, and keeps Block for a Client administrator', async () => {
    roles.set('client-a', 2)
    const message = "This installation's license does not cover pull request actions. A license that includes them is required."
    getActionAccess.mockResolvedValue(actionAccess({
      code: 'unlicensed',
      message,
      votes: actionAccess().votes.map((entry) => ({ ...entry, available: false, code: 'unlicensed', message })),
      actions: stateEntries.map((entry) => ({ ...entry, available: false, code: 'unlicensed', message })),
    }))
    getCommentAccess.mockResolvedValue({
      canComment: false, code: 'unlicensed', message, provider: 'forgejo', statuses: [], statusNote: null,
      editableThreadKinds: ['general', 'file'], deletableThreadKinds: ['general', 'file'],
      token: { credentialId: 'c1', displayName: 'Forgejo work', accountLogin: 'alice' },
    })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' }, undefined, { PullRequestConversationTab: false })

    expect(wrapper.find('[data-testid="pr-readiness-summary"]').exists()).toBe(true)
    for (const testId of ['pr-vote-main', 'pr-vote-menu-toggle', 'pr-merge-button', 'pr-state-action', 'pr-account', 'conversation-add-comment']) {
      expect(wrapper.find(`[data-testid="${testId}"]`).exists()).toBe(false)
    }
    expect(wrapper.text()).not.toContain(message)
    const block = wrapper.findAll('.pr-actions-menu .overflow-menu-item').at(-1)!
    expect(block.text()).toContain('Block PR')
    expect(block.attributes('disabled')).toBeUndefined()
  })

  it('offers a Client viewer no merge button and shows the reason at the account', async () => {
    roles.set('client-a', -1)
    listClients.mockResolvedValue({ clients: [client({ role: 'clientViewer' })], defaultClientId: 'client-a' })
    getOverview.mockResolvedValue(overview({ headSha: 'r1' }))
    const reason = 'Your role in Acme Corp allows reading this pull request. Voting and changing it need the role Client user.'
    getActionAccess.mockResolvedValue(mergeableAccess({
      token: null,
      code: 'action_role',
      message: reason,
      votes: [],
      actions: [{ name: 'merge', label: 'Merge', available: false, code: 'action_role', message: null }],
    }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    expect(wrapper.get('[data-testid="pr-readiness-summary"]').text()).toBe('Ready to merge')
    await wrapper.get('[data-testid="pr-account"]').trigger('click')
    expect(wrapper.get('[data-testid="pr-account-panel"]').text()).toContain(reason)
    expect(wrapper.find('[data-testid="pr-merge-control"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="pr-vote-control"]').exists()).toBe(false)
  })

  it('offers to load new commits when the overview shows another head commit than the dialog, and merges the loaded head', async () => {
    getActionAccess.mockResolvedValue(mergeableAccess())
    getOverview.mockResolvedValue(overview({ headSha: 'a1' }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    const notice = mergeDialog().get('[data-testid="pr-merge-notice"]')
    expect(notice.text()).toContain('The pull request has new commits. Load them and check the changes before you merge.')
    expect((mergeDialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(true)

    // Loading the new commits makes ProPR read the overview from the provider, so the header shows the new head commit.
    let refreshed!: (value: unknown) => void
    refreshView.mockReturnValue(new Promise((resolve) => { refreshed = resolve }))
    getFiles.mockResolvedValue(files({ revision: { key: 'r1:b1:', headSha: 'r1', baseSha: 'b1', iteration: null } }))
    await notice.get('[data-testid="pr-merge-load-new-commits"]').trigger('click')
    await flushPromises()
    expect(document.body.querySelector('[data-testid="pr-merge-dialog"]')).toBeNull()
    expect(wrapper.get('[data-testid="pr-tab-changes"]').attributes('aria-selected')).toBe('true')
    expect(refreshView).toHaveBeenCalledWith('client-a', identity)

    // A dialog that opens during the read from the provider compares the head commits after that read.
    mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: mergedAccess(), note: null })
    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    expect(mergeDialog().find('[data-testid="pr-merge-checking"]').exists()).toBe(true)
    expect(mergeDialog().find('[data-testid="pr-merge-notice"]').exists()).toBe(false)

    getOverview.mockResolvedValue(overview({ headSha: 'r1' }))
    refreshed({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2', headSha: 'r1' } })
    await flushPromises()
    expect(mergeDialog().find('[data-testid="pr-merge-checking"]').exists()).toBe(false)
    expect(mergeDialog().find('[data-testid="pr-merge-notice"]').exists()).toBe(false)
    expect((mergeDialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(false)
    await mergeDialog().get('form').trigger('submit')
    await flushPromises()
    expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, expect.objectContaining({ headSha: 'r1' }))
  })

  it('offers to load new commits when the Changes tab shows another head commit than the dialog, and merges the loaded changes', async () => {
    getActionAccess.mockResolvedValue(mergeableAccess())
    getOverview.mockResolvedValue(overview({ headSha: 'r1' }))
    const wrapper = await open({ ...identityQuery, clientId: 'client-a', tab: 'changes' })
    expect(wrapper.get('.changes-head').text()).toBe('a1')

    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    const notice = mergeDialog().get('[data-testid="pr-merge-notice"]')
    expect(notice.text()).toContain('The pull request has new commits. Load them and check the changes before you merge.')
    expect((mergeDialog().get('[data-testid="pr-merge-submit"]').element as HTMLButtonElement).disabled).toBe(true)

    // A dialog that opens while the Changes tab loads the new commits compares the head commits after the load.
    let loaded!: (value: unknown) => void
    getFiles.mockReturnValue(new Promise((resolve) => { loaded = resolve }))
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2', headSha: 'r1' } })
    await notice.get('[data-testid="pr-merge-load-new-commits"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    expect(mergeDialog().find('[data-testid="pr-merge-checking"]').exists()).toBe(true)

    loaded(files({ revision: { key: 'r1:b1:', headSha: 'r1', baseSha: 'b1', iteration: null } }))
    await flushPromises()
    expect(wrapper.get('.changes-head').text()).toBe('r1')
    expect(mergeDialog().find('[data-testid="pr-merge-checking"]').exists()).toBe(false)
    expect(mergeDialog().find('[data-testid="pr-merge-notice"]').exists()).toBe(false)
    mergePullRequest.mockResolvedValue({ applied: true, outcome: 'merged', access: mergedAccess(), note: null })
    await mergeDialog().get('form').trigger('submit')
    await flushPromises()
    expect(mergePullRequest).toHaveBeenCalledWith('client-a', identity, expect.objectContaining({ headSha: 'r1' }))
  })

  it('reads the overview from the provider when a queued completion has completed', async () => {
    vi.useFakeTimers()
    const queued = mergeableAccess()
    queued.readiness = { ...queued.readiness!, completionQueued: true }
    getActionAccess.mockResolvedValue(mergeableAccess())
    getOverview.mockResolvedValue(overview({ headSha: 'r1' }))
    mergePullRequest.mockResolvedValue({ applied: true, outcome: 'queued', access: queued, note: null })
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' })

    await wrapper.get('[data-testid="pr-merge-button"]').trigger('click')
    await flushPromises()
    await mergeDialog().get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[data-testid="pr-readiness-completion"]').text()).toBe('Completion requested')
    expect(refreshView).not.toHaveBeenCalled()

    getActionAccess.mockResolvedValue(mergedAccess())
    refreshView.mockResolvedValue({ refreshed: true, state: { source: 'live', liveFailure: null, stamp: 'stamp-2', headSha: 'r1' } })
    getOverview.mockResolvedValue(overview({ state: 'merged', headSha: 'r1' }))
    await vi.advanceTimersByTimeAsync(5_000)
    await flushPromises()

    expect(refreshView).toHaveBeenCalledWith('client-a', identity)
    expect(wrapper.get('[data-testid="pr-view-state"]').text()).toBe('Merged')
  })

  it('tells the chat the tab, the shown file and the lines of the line composer, and withdraws the pull request when it closes', async () => {
    const place = () => chatPullRequestContext.value?.view
    const line = { path: 'src/cart.ts', side: 'new', line: 12, startLine: 10 }
    const changesTab = {
      props: ['comments'],
      emits: ['show-file'],
      methods: {
        compose(this: { comments: { open: (target: object) => void } }, changes: object) {
          this.comments.open({ threadId: null, line: { ...line, ...changes } })
        },
      },
      template: '<div><button class="show-file" @click="$emit(\'show-file\', \'src/app.ts\')"></button><button class="show-all" @click="$emit(\'show-file\', null)"></button>'
        + '<button class="compose-new" @click="compose({})"></button><button class="compose-old" @click="compose({ side: \'old\' })"></button></div>',
    }
    const wrapper = await open({ ...identityQuery, clientId: 'client-a' }, undefined, { PullRequestChangesTab: changesTab })
    expect(chatPullRequestContext.value).toMatchObject({
      clientId: 'client-a', pullRequest: { provider: 'forgejo', hostBaseUrl: 'https://git.example.com', number: 42 },
    })
    expect(place()).toEqual({ tab: 'conversation', path: null, startLine: null, endLine: null })

    await wrapper.get('[data-testid="pr-tab-changes"]').trigger('click')
    await flushPromises()
    await wrapper.get('.show-file').trigger('click')
    expect(place()).toEqual({ tab: 'changes', path: 'src/app.ts', startLine: null, endLine: null })

    // The composer stays open in its file while the diff pane shows another one.
    await wrapper.get('.compose-new').trigger('click')
    expect(place()).toEqual({ tab: 'changes', path: 'src/app.ts', startLine: null, endLine: null })
    await wrapper.get('.show-all').trigger('click')
    expect(place()).toEqual({ tab: 'changes', path: 'src/cart.ts', startLine: 10, endLine: 12 })
    // The number of a line of the old side names another line in the new file, so the place holds the path only.
    await wrapper.get('.compose-old').trigger('click')
    expect(place()).toEqual({ tab: 'changes', path: 'src/cart.ts', startLine: null, endLine: null })

    wrapper.unmount()
    expect(chatPullRequestContext.value).toBeNull()
  })
})
