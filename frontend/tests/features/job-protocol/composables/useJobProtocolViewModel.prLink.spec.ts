// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises } from '@vue/test-utils'
import { createApp, defineComponent, reactive } from 'vue'
import { useJobProtocolViewModel } from '@/features/job-protocol/composables/useJobProtocolViewModel'

const mockRoute = reactive({ params: { id: 'job-abc' }, query: { clientId: 'client-1' } as Record<string, unknown>, name: 'job-protocol' })
const mockReplace = vi.fn().mockResolvedValue(undefined)

vi.mock('vue-router', () => ({
    useRoute: () => mockRoute,
    useRouter: () => ({ replace: mockReplace, push: vi.fn() }),
}))

const mockGet = vi.fn()
vi.mock('@/services/api', () => ({
    createAdminClient: () => ({ GET: mockGet }),
    UnauthorizedError: class UnauthorizedError extends Error {},
}))

vi.mock('@/services/jobsService', () => ({
    stopJob: vi.fn(),
    restartJob: vi.fn(),
}))

vi.mock('@/composables/useSession', () => ({
    useSession: () => ({
        hasClientRole: () => true,
    }),
}))

vi.mock('markdown-it', () => ({
    default: class {
        render(s: string) {
            return `<p>${s}</p>`
        }
    },
}))

vi.mock('dompurify', () => ({
    default: { sanitize: (s: string) => s },
}))

const baseProtocol = {
    providerScopePath: 'https://dev.azure.com/acme',
    providerProjectKey: 'proj-x',
    repositoryId: 'backend-service',
    pullRequestId: 42,
    id: 'pass-1',
    jobId: 'job-abc',
    label: 'src/foo.ts',
    startedAt: '2024-01-01T00:00:00Z',
    completedAt: '2024-01-01T00:01:00Z',
    totalInputTokens: 100,
    totalOutputTokens: 50,
    finalSummary: null,
    finalComments: null,
    events: [],
}

const sampleResult = { status: 'processing', result: { summary: '', comments: [] } }

function detailWithStatus(status: string) {
    return {
        id: 'job-abc',
        clientId: 'client-1',
        status,
        aiModel: 'gpt-4.1',
        reviewTemperature: 0.3,
        tokenBreakdown: [],
        breakdownConsistent: true,
        submittedAt: '2024-01-01T00:00:00Z',
        processingStartedAt: '2024-01-01T00:00:00Z',
        completedAt: null,
    }
}

function mockEndpoints(status: string) {
    mockGet.mockImplementation((path: string) => {
        if (path === '/jobs/{id}/protocol') {
            return Promise.resolve({ data: [baseProtocol], response: { ok: true } })
        }
        if (path === '/jobs/{id}') {
            return Promise.resolve({ data: detailWithStatus(status), response: { ok: true } })
        }
        return Promise.resolve({ data: sampleResult, response: { ok: true } })
    })
}

const mountedApps: ReturnType<typeof createApp>[] = []

async function mountViewModel(): Promise<ReturnType<typeof useJobProtocolViewModel>> {
    let vm: ReturnType<typeof useJobProtocolViewModel> | null = null
    const app = createApp(defineComponent({
        setup() {
            vm = useJobProtocolViewModel()
            return () => null
        },
    }))
    app.mount(document.createElement('div'))
    mountedApps.push(app)
    await flushPromises()
    if (!vm) throw new Error('Failed to mount view model.')
    return vm
}

describe('useJobProtocolViewModel — link to the PR view', () => {
    beforeEach(() => {
        vi.clearAllMocks()
        mockRoute.params.id = 'job-abc'
        mockRoute.query = { clientId: 'client-1' }
    })

    afterEach(() => {
        mountedApps.forEach((app) => app.unmount())
        mountedApps.length = 0
        vi.restoreAllMocks()
    })

    it('links to the Reviews tab of the PR view with the coordinates of the job', async () => {
        mockEndpoints('completed')
        const vm = await mountViewModel()

        expect(vm.prReviewLink).toEqual({
            name: 'pull-request-view',
            query: {
                clientId: 'client-1',
                scope: 'https://dev.azure.com/acme',
                project: 'proj-x',
                repository: 'backend-service',
                number: '42',
                tab: 'reviews',
            },
        })
    })
})
