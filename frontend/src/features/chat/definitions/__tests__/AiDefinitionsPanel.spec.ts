// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { enableAutoUnmount, flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { getResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/composables/useSession'
import AiDefinitionsPanel from '@/features/chat/definitions/AiDefinitionsPanel.vue'
import type { AiDefinitionChoices } from '@/features/chat/definitions/aiDefinitionDraft'
import { resetAiDefinitionMockState } from '@/mocks/aiDefinitionMocks'
import { handlers } from '@/mocks/handlers'
import type { AiDefinitionOwner } from '@/services/aiDefinitionsService'
import { API_BASE_URL } from '@/services/apiBase'

enableAutoUnmount(afterEach)

const CLIENT: AiDefinitionOwner = { kind: 'client', id: '1' }
const TENANT: AiDefinitionOwner = { kind: 'tenant', id: 'tenant-1' }
const SHOP = { providerScopePath: 'acme', providerProjectKey: 'acme', repositoryId: '7', displayPath: 'acme/shop' }
const CHOICES: AiDefinitionChoices = {
  repositories: [SHOP, { ...SHOP, repositoryId: '8', displayPath: 'acme/billing' }],
  models: [
    { id: 'large', name: 'Large', connectionName: 'Azure', reasoningLevels: ['low', 'high'], defaultReasoningLevel: 'low', contextTokens: 400_000 },
    { id: 'small', name: 'Small', connectionName: 'Azure', reasoningLevels: null, defaultReasoningLevel: null, contextTokens: 1_000 },
  ],
  proCursorAvailable: false,
}

const requests: { method: string; path: string; body: any }[] = []
// The answers of a test for some requests, in place of the mock.
let answer: ((request: { method: string; path: string }) => Promise<Response> | null) | null = null
const refusal = (status: number, error: string, feature?: string) => Promise.resolve(Response.json({ error, message: 'Not now.', feature }, { status }))

function http(path: string, method = 'POST'): Promise<Response> {
  return fetch(new Request(`${API_BASE_URL}${path}`, { method }))
}

async function open(owner: AiDefinitionOwner, choices = CHOICES): Promise<VueWrapper> {
  const wrapper = mount(AiDefinitionsPanel, { props: { owner, choices }, attachTo: document.body })
  await settle()
  return wrapper
}

// A save reads, writes and lists again, and each of these waits for a handler of the mock.
async function settle(): Promise<void> {
  for (let turn = 0; turn < 12; turn++) {
    await flushPromises()
    await new Promise((resolve) => setTimeout(resolve))
  }
}

function names(wrapper: VueWrapper, kind: string): string[] {
  return wrapper.get(`[data-testid="ai-definitions-${kind}"]`).findAll('[data-testid="ai-definition-row"]').map((row) => row.attributes('data-name')!)
}

function row(wrapper: VueWrapper, name: string) {
  return wrapper.get(`[data-testid="ai-definition-row"][data-name="${name}"]`)
}

async function press(wrapper: VueWrapper, testId: string): Promise<void> {
  await wrapper.get(`[data-testid="${testId}"]`).trigger('click')
  await settle()
}

async function add(wrapper: VueWrapper, kind: string, fields: Record<string, string>): Promise<void> {
  await press(wrapper, `ai-definition-add-${kind}`)
  for (const [field, value] of Object.entries(fields)) {
    await wrapper.get(`[data-testid="ai-definition-${field}"]`).setValue(value)
  }
  await press(wrapper, 'ai-definition-save')
}

async function edit(wrapper: VueWrapper, name: string): Promise<void> {
  await row(wrapper, name).get('[data-testid="ai-definition-open"]').trigger('click')
  await settle()
}

const value = (wrapper: VueWrapper, testId: string) => wrapper.get<HTMLInputElement>(`[data-testid="${testId}"]`).element.value
const isDisabled = (wrapper: VueWrapper, testId: string) => wrapper.get(`[data-testid="${testId}"]`).attributes('disabled') !== undefined

describe('AiDefinitionsPanel', () => {
  beforeEach(() => {
    resetAiDefinitionMockState()
    requests.length = 0
    answer = null
    useSession().setLicensingState('commercial', [])
    // The client of the service calls the origin of the page, and the handlers of the mock answer on API_BASE_URL.
    vi.stubGlobal('fetch', async (sent: Request) => {
      const { pathname, search } = new URL(sent.url)
      const text = await sent.text()
      requests.push({ method: sent.method, path: pathname, body: text ? JSON.parse(text) : null })
      const own = answer?.({ method: sent.method, path: pathname })
      if (own) return own
      const request = new Request(new URL(`${pathname}${search}`, API_BASE_URL), { method: sent.method, headers: sent.headers, body: text || undefined })
      return getResponse(handlers, request)
    })
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the definitions of the tenant and of ProPR in a client and offers no change of their content', async () => {
    const wrapper = await open(CLIENT)
    expect(names(wrapper, 'instruction')).toEqual(['Tone'])
    expect(names(wrapper, 'skill')).toEqual(['Assess a database migration', 'Explain the findings of ProPR', 'Prepare a review'])
    expect(wrapper.find('[data-testid="ai-definitions-empty-agent"]').exists()).toBe(true)

    // The instructions of the tenant apply to every client, so the client has no switch for them.
    expect(row(wrapper, 'Tone').find('[data-testid="ai-definition-use"]').exists()).toBe(false)
    expect(row(wrapper, 'Tone').get('[data-testid="ai-definition-fixed"]').text()).toBe('Applies to every client')
    expect(row(wrapper, 'Tone').find('[data-testid="ai-definition-delete"]').exists()).toBe(false)

    await edit(wrapper, 'Assess a database migration')
    expect(value(wrapper, 'ai-definition-name')).toBe('Assess a database migration')
    expect(value(wrapper, 'ai-definition-file-path')).toBe('checklist.md')
    expect(wrapper.get('.ai-definition-fields').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="ai-definition-save"]').exists()).toBe(false)
  })

  it('adds an instruction of the client for one repository', async () => {
    const wrapper = await open(CLIENT)
    await press(wrapper, 'ai-definition-add-instruction')
    await wrapper.get('[data-testid="ai-definition-name"]').setValue('Shop rules')
    expect(wrapper.get('[data-testid="ai-definition-missing"]').text()).toBe('Enter a text.')
    expect(isDisabled(wrapper, 'ai-definition-save')).toBe(true)
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('x'.repeat(40))
    // The share refers to the chat model with the smallest context.
    expect(wrapper.get('[data-testid="ai-definition-tokens"]').text()).toContain('about 10 tokens, 1 % of the context of Small')
    await wrapper.get('[data-testid="ai-definition-repository"][data-repository="acme/shop"]').setValue(true)
    await press(wrapper, 'ai-definition-save')

    expect(requests.find((request) => request.method === 'POST')).toMatchObject({
      path: '/api/clients/1/ai-definitions',
      body: { kind: 'instruction', enabled: true, content: { name: 'Shop rules', repositories: [SHOP] } },
    })
    expect(wrapper.find('[data-testid="ai-definition-editor"]').exists()).toBe(false)
    expect(names(wrapper, 'instruction')).toEqual(['Tone', 'Shop rules'])
  })

  it('keeps the editor with the text open when ProPR refuses the name', async () => {
    const wrapper = await open(TENANT)
    await add(wrapper, 'instruction', { name: 'tone', text: 'Another text' })
    expect(wrapper.get('[data-testid="ai-definition-save-error"]').text()).toContain('already in use by another instruction of the tenant')
    expect(value(wrapper, 'ai-definition-text')).toBe('Another text')
  })

  it('switches a definition of the client without a new version, and one of the tenant only for the client', async () => {
    const wrapper = await open(CLIENT)
    await add(wrapper, 'instruction', { name: 'Own rule', text: 'A rule' })
    await row(wrapper, 'Own rule').get('[data-testid="ai-definition-use"]').setValue(false)
    await settle()
    expect(requests.find((request) => request.method === 'PUT')?.body).toMatchObject({ version: 1, enabled: false, content: { text: 'A rule' } })
    const own = requests.filter((request) => request.method === 'GET' && /\/[\w-]{36}$/.test(request.path)).at(-1)!
    expect((await (await http(own.path.replace('/api', ''), 'GET')).json()).definition.version).toBe(1)
    expect(row(wrapper, 'Own rule').get<HTMLInputElement>('[data-testid="ai-definition-use"]').element.checked).toBe(false)

    requests.length = 0
    await row(wrapper, 'Prepare a review').get('[data-testid="ai-definition-use"]').setValue(false)
    await settle()
    expect(requests.find((request) => request.method === 'PUT')).toMatchObject({
      path: '/api/clients/1/ai-definitions/def-prepare/availability',
      body: { available: false },
    })
    expect(row(wrapper, 'Prepare a review').get<HTMLInputElement>('[data-testid="ai-definition-use"]').element.checked).toBe(false)
  })

  it('shows the stored state again after ProPR refused a switch', async () => {
    const wrapper = await open(CLIENT)
    answer = ({ method }) => (method === 'PUT' ? refusal(500, 'failed') : null)
    await row(wrapper, 'Prepare a review').get('[data-testid="ai-definition-use"]').setValue(false)
    await settle()
    expect(wrapper.find('[data-testid="ai-definition-action-error"]').exists()).toBe(true)
    expect(row(wrapper, 'Prepare a review').get<HTMLInputElement>('[data-testid="ai-definition-use"]').element.checked).toBe(true)
  })

  it('shows no error of the former owner after the page changed to another one', async () => {
    const wrapper = await open(CLIENT)
    let refuseNow = (_: Response) => {}
    answer = ({ method }) => (method === 'PUT' ? new Promise<Response>((resolve) => { refuseNow = resolve }) : null)
    await row(wrapper, 'Prepare a review').get('[data-testid="ai-definition-use"]').setValue(false)
    await settle()
    await wrapper.setProps({ owner: { kind: 'client', id: '2' } })
    refuseNow(await refusal(500, 'failed'))
    await settle()
    expect(wrapper.find('[data-testid="ai-definition-action-error"]').exists()).toBe(false)
    expect(isDisabled(wrapper, 'ai-definition-add-skill')).toBe(false)
  })

  it('shows the version that was selected last when its answer arrives first', async () => {
    const wrapper = await open(TENANT)
    await http('/__mock/ai-definitions/change?name=Tone')
    await edit(wrapper, 'Tone')
    await press(wrapper, 'ai-definition-versions')
    let finishFirst = (_: Response) => {}
    answer = ({ path }) => (path.endsWith('/versions/2') ? new Promise<Response>((resolve) => { finishFirst = resolve }) : null)
    const versions = wrapper.findAll('[data-testid="ai-definition-read-version"]')
    await versions[0]!.trigger('click')
    await settle()
    await versions[1]!.trigger('click')
    await settle()
    finishFirst(Response.json({ name: 'Tone', text: 'Slow' }))
    await settle()
    expect(wrapper.get('[data-testid="ai-definition-reading"]').text()).toContain('Version 1 is shown.')
  })

  it('shows why the newest version could not be read after a conflict', async () => {
    const wrapper = await open(TENANT)
    await edit(wrapper, 'Tone')
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('My text')
    await http('/__mock/ai-definitions/change?name=Tone')
    await press(wrapper, 'ai-definition-save')
    expect(wrapper.find('[data-testid="ai-definition-recovery-error"]').exists()).toBe(false)
    answer = ({ method, path }) => (method === 'GET' && path.endsWith('/def-tone') ? refusal(500, 'failed') : null)
    await press(wrapper, 'ai-definition-keep-draft')
    expect(wrapper.find('[data-testid="ai-definition-recovery-error"]').exists()).toBe(true)
    expect(value(wrapper, 'ai-definition-text')).toBe('My text')
  })

  it('asks before it drops a text whose save the license refused', async () => {
    const wrapper = await open(TENANT)
    await edit(wrapper, 'Tone')
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('My text')
    answer = ({ method }) => (method === 'PUT' ? refusal(409, 'premium_feature_unavailable', 'ai-chat') : null)
    await press(wrapper, 'ai-definition-save')
    expect(wrapper.find('[data-testid="ai-definition-save"]').exists()).toBe(false)
    await press(wrapper, 'ai-definition-cancel')
    expect(wrapper.find('[data-testid="ai-definition-editor"]').exists()).toBe(true)
    expect(wrapper.find('[role="alertdialog"]').exists()).toBe(true)
  })

  it('orders and deletes the definitions of the owner', async () => {
    const wrapper = await open(TENANT)
    await add(wrapper, 'instruction', { name: 'Second', text: 'Two' })
    expect(row(wrapper, 'Tone').get('[data-testid="ai-definition-up"]').attributes('disabled')).toBeDefined()
    await row(wrapper, 'Second').get('[data-testid="ai-definition-up"]').trigger('click')
    await settle()
    expect(names(wrapper, 'instruction')).toEqual(['Second', 'Tone'])

    await row(wrapper, 'Second').get('[data-testid="ai-definition-delete"]').trigger('click')
    const question = wrapper.get('[role="alertdialog"]')
    expect(question.text()).toContain('Delete the instruction "Second" and all its versions?')
    await question.get('.btn-danger').trigger('click')
    await settle()
    expect(names(wrapper, 'instruction')).toEqual(['Tone'])
  })

  it('offers to keep or to drop the text when another administrator saved a newer version', async () => {
    const wrapper = await open(TENANT)
    await edit(wrapper, 'Tone')
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('My text')
    await http('/__mock/ai-definitions/change?name=Tone')
    await press(wrapper, 'ai-definition-save')
    expect(wrapper.find('[data-testid="ai-definition-conflict"]').exists()).toBe(true)
    expect(isDisabled(wrapper, 'ai-definition-save')).toBe(true)

    await press(wrapper, 'ai-definition-keep-draft')
    expect(value(wrapper, 'ai-definition-text')).toBe('My text')
    await press(wrapper, 'ai-definition-save')
    expect(wrapper.find('[data-testid="ai-definition-editor"]').exists()).toBe(false)

    await edit(wrapper, 'Tone')
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('A later text')
    await http('/__mock/ai-definitions/change?name=Tone')
    await press(wrapper, 'ai-definition-save')
    await press(wrapper, 'ai-definition-load-newest')
    expect(value(wrapper, 'ai-definition-text')).toBe('My text\nChanged by bob.')
    expect(wrapper.find('[data-testid="ai-definition-conflict"]').exists()).toBe(false)
  })

  it('shows an earlier version without losing the text and saves it as the newest one', async () => {
    const wrapper = await open(TENANT)
    await http('/__mock/ai-definitions/change?name=Tone')
    await edit(wrapper, 'Tone')
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('My text')
    await press(wrapper, 'ai-definition-versions')
    const versions = wrapper.findAll('[data-testid="ai-definition-version"]')
    expect(versions.map((entry) => entry.get('.ai-definition-version-number').text())).toEqual(['Version 2', 'Version 1'])

    await versions[1]!.get('[data-testid="ai-definition-read-version"]').trigger('click')
    await settle()
    expect(value(wrapper, 'ai-definition-text')).toContain('Answer in short sentences.')
    expect(isDisabled(wrapper, 'ai-definition-save')).toBe(true)
    await press(wrapper, 'ai-definition-leave-version')
    expect(value(wrapper, 'ai-definition-text')).toBe('My text')

    await wrapper.findAll('[data-testid="ai-definition-version"]')[1]!.get('[data-testid="ai-definition-read-version"]').trigger('click')
    await settle()
    await press(wrapper, 'ai-definition-restore')
    await press(wrapper, 'ai-definition-save')
    const stored = await (await http('/tenants/tenant-1/ai-definitions/def-tone', 'GET')).json()
    expect(stored.definition.version).toBe(3)
    expect(stored.content.text).not.toContain('Changed by bob.')
  })

  it('asks before it drops changes that are not saved', async () => {
    const wrapper = await open(TENANT)
    await edit(wrapper, 'Tone')
    await wrapper.get('[data-testid="ai-definition-text"]').setValue('My text')
    await press(wrapper, 'ai-definition-cancel')
    const question = wrapper.get('[role="alertdialog"]')
    await question.get('.btn-secondary').trigger('click')
    expect(value(wrapper, 'ai-definition-text')).toBe('My text')

    await press(wrapper, 'ai-definition-cancel')
    await wrapper.get('[role="alertdialog"] .btn-danger').trigger('click')
    expect(wrapper.find('[data-testid="ai-definition-editor"]').exists()).toBe(false)
  })

  it('saves an agent with its tools, skills, model and reasoning level', async () => {
    const wrapper = await open(CLIENT)
    await press(wrapper, 'ai-definition-add-agent')
    await wrapper.get('[data-testid="ai-definition-name"]').setValue('Reviewer')
    expect(wrapper.find('[data-testid="ai-agent-tools-proCursor"]').exists()).toBe(true)
    await wrapper.get('[data-testid="ai-agent-tools-repositories"]').setValue(false)
    await wrapper.get('[data-testid="ai-agent-tools-proCursor"]').setValue(false)
    await wrapper.get('[data-testid="ai-agent-skills-selected"]').setValue(true)
    await wrapper.get('[data-testid="ai-agent-skill"][data-name="Prepare a review"]').setValue(true)
    await wrapper.get('[data-testid="ai-agent-model"]').setValue('large')
    await wrapper.get('[data-testid="ai-agent-level"]').setValue('high')
    await press(wrapper, 'ai-definition-save')

    expect(requests.find((request) => request.method === 'POST')?.body.content.agent).toEqual({
      toolGroups: ['pullRequests', 'comments'],
      skillMode: 'selected',
      skillIds: ['def-prepare'],
      configuredModelId: 'large',
      reasoningLevel: 'high',
    })
    expect(names(wrapper, 'agent')).toEqual(['Reviewer'])
  })

  it('shows no agents when the license does not include them, except the stored ones, and locks everything without the chat', async () => {
    const capability = (key: string, isAvailable: boolean) => ({
      key, displayName: key, requiresCommercial: true, defaultWhenCommercial: true, overrideState: 'default' as const, isAvailable, message: isAvailable ? null : `No ${key}.`, reason: isAvailable ? null : ('notInLicense' as const),
    })
    useSession().setLicensingState('commercial', [capability('ai-chat', true), capability('ai-tasks', false)])
    const wrapper = await open(TENANT)
    expect(wrapper.find('[data-testid="ai-definitions-agent"]').exists()).toBe(false)
    expect(isDisabled(wrapper, 'ai-definition-add-skill')).toBe(false)

    // An agent of an earlier license stays listed, so an administrator can read and delete it.
    const stored = { id: 'agent-1', kind: 'agent', owner: 'tenant', name: 'Reviewer', enabled: true, available: true, estimatedTokens: 10, fileCount: 0 }
    answer = ({ method, path }) => (method === 'GET' && path.endsWith('/ai-definitions') ? Promise.resolve(Response.json({ definitions: [stored] })) : null)
    const withAgent = await open(TENANT)
    expect(names(withAgent, 'agent')).toEqual(['Reviewer'])
    expect(withAgent.get('[data-testid="ai-agents-unlicensed"]').text()).toBe('No ai-tasks.')
    expect(withAgent.find('[data-testid="ai-definition-add-agent"]').exists()).toBe(false)
    withAgent.unmount()
    answer = null

    useSession().setLicensingState('commercial', [capability('ai-chat', false), capability('ai-tasks', false)])
    await flushPromises()
    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe('No ai-chat.')
    expect(isDisabled(wrapper, 'ai-definition-add-skill')).toBe(true)
    expect(row(wrapper, 'Tone').get('[data-testid="ai-definition-open"]').text()).toBe('Read')
  })

  it('reads the list of the new owner when the page changes to another one', async () => {
    const wrapper = await open(CLIENT)
    await add(wrapper, 'instruction', { name: 'Own rule', text: 'A rule' })
    await wrapper.setProps({ owner: { kind: 'client', id: '2' } })
    await settle()
    expect(names(wrapper, 'instruction')).toEqual(['Tone'])
  })
})
