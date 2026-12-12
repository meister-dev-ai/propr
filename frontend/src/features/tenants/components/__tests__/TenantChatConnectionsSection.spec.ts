// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import TenantChatConnectionsSection from '../TenantChatConnectionsSection.vue'
import { useSession } from '@/composables/useSession'
import { resetChatUseWrites } from '@/features/tenants/tenantChatUseWrites'
import { ChatSettingsError, type TenantAiConnection } from '@/services/chatSettingsService'

const listTenantChatConnections = vi.fn()
const setConnectionChatUse = vi.fn()

vi.mock('@/services/chatSettingsService', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/services/chatSettingsService')>()),
  listTenantChatConnections: (...args: unknown[]) => listTenantChatConnections(...args),
  setConnectionChatUse: (...args: unknown[]) => setConnectionChatUse(...args),
}))

const NOT_IN_LICENSE = "This installation's license does not cover the AI chat. A license that includes it is required."

function connection(overrides: Partial<TenantAiConnection> = {}): TenantAiConnection {
  return {
    id: 'tc-azure',
    tenantId: 't1',
    displayName: 'Tenant Azure OpenAI',
    baseUrl: 'https://tenant.openai.azure.com/',
    chatUseAllowed: false,
    verification: { status: 'verified' },
    configuredModels: [
      { id: 'm1', displayName: 'GPT-4o', remoteModelId: 'gpt-4o', supportsChat: true },
      { id: 'm2', displayName: 'Embedding', remoteModelId: 'text-embedding-3', supportsChat: false },
    ],
    ...overrides,
  } as TenantAiConnection
}

const toggle = (wrapper: VueWrapper) => wrapper.get<HTMLInputElement>('[data-testid="tenant-chat-connection-toggle"]')

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((done) => {
    resolve = done
  })
  return { promise, resolve }
}

async function mountSection(connections: TenantAiConnection[] = [connection()]) {
  listTenantChatConnections.mockResolvedValue(connections)
  const wrapper = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
  await flushPromises()
  return wrapper
}

describe('TenantChatConnectionsSection', () => {
  beforeEach(() => {
    listTenantChatConnections.mockReset()
    setConnectionChatUse.mockReset()
    resetChatUseWrites()
    useSession().setLicensingState('commercial', [])
  })

  it('lists each tenant connection with its chat models and its chat permission', async () => {
    const wrapper = await mountSection()

    const row = wrapper.get('[data-testid="tenant-chat-connection-row"]')
    expect(row.text()).toContain('Tenant Azure OpenAI')
    expect(row.text()).toContain('GPT-4o')
    expect(row.text()).not.toContain('Embedding')
    expect(toggle(wrapper).element.checked).toBe(false)
  })

  it('allows chat on a connection at once and says so', async () => {
    setConnectionChatUse.mockResolvedValue({ connectionId: 'tc-azure', allowed: true })
    const wrapper = await mountSection()

    await toggle(wrapper).setValue(true)
    await flushPromises()

    expect(setConnectionChatUse).toHaveBeenCalledWith('t1', 'tc-azure', true)
    expect(toggle(wrapper).element.checked).toBe(true)
    expect(wrapper.get('[data-testid="tenant-chat-connections-saved"]').text()).toBe('Clients may now use Tenant Azure OpenAI for chat.')
  })

  it('reads the connection again after a refused change and shows the permission that ProPR stores', async () => {
    setConnectionChatUse.mockRejectedValue(new ChatSettingsError('The chat permission of the connection could not be saved.', 502, null, null))
    // The answer was lost after ProPR stored the change, so the read after the failure returns the new permission.
    listTenantChatConnections.mockResolvedValueOnce([connection()]).mockResolvedValueOnce([connection({ chatUseAllowed: true })])
    const wrapper = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
    await flushPromises()

    await toggle(wrapper).setValue(true)
    await flushPromises()

    expect(listTenantChatConnections).toHaveBeenCalledTimes(2)
    expect(toggle(wrapper).element.checked).toBe(true)
    expect(wrapper.get('[data-testid="tenant-chat-connections-error"]').text())
      .toBe('The chat permission of the connection could not be saved. The checkbox shows the permission that ProPR stores.')
  })

  it('shows the stored permission again when the read after a refused change finds it unchanged', async () => {
    setConnectionChatUse.mockRejectedValue(new ChatSettingsError('The tenant owns no AI connection with this identifier.', 404, null, null))
    const wrapper = await mountSection()

    await toggle(wrapper).setValue(true)
    await flushPromises()

    expect(toggle(wrapper).element.checked).toBe(false)
    expect(wrapper.get('[data-testid="tenant-chat-connections-error"]').text()).toContain('The tenant owns no AI connection with this identifier.')
  })

  it('says that the result is unknown when neither the change nor the read after it succeeds', async () => {
    setConnectionChatUse.mockRejectedValue(new Error('Failed to fetch'))
    listTenantChatConnections.mockResolvedValueOnce([connection()]).mockRejectedValueOnce(new Error('Failed to fetch'))
    const wrapper = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
    await flushPromises()

    await toggle(wrapper).setValue(true)
    await flushPromises()

    expect(toggle(wrapper).element.indeterminate).toBe(true)
    expect(wrapper.get('[data-testid="tenant-chat-connections-unknown"]').text()).toContain(
      'ProPR confirmed neither the change nor the stored permission of Tenant Azure OpenAI.',
    )

    listTenantChatConnections.mockResolvedValueOnce([connection({ chatUseAllowed: true })])
    await wrapper.get('[data-testid="tenant-chat-connections-reread"]').trigger('click')
    await flushPromises()
    expect(toggle(wrapper).element.indeterminate).toBe(false)
    expect(toggle(wrapper).element.checked).toBe(true)
    expect(wrapper.find('[data-testid="tenant-chat-connections-unknown"]').exists()).toBe(false)
  })

  it('shows the result of a write that finishes after the section was opened again', async () => {
    const write = deferred<{ connectionId: string; allowed: boolean }>()
    setConnectionChatUse.mockReturnValue(write.promise)
    listTenantChatConnections.mockResolvedValue([connection()])
    const first = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
    await flushPromises()
    await toggle(first).setValue(true)

    // The administrator opens another section and comes back before the write has finished.
    first.unmount()
    const second = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
    await flushPromises()
    expect(toggle(second).element.disabled).toBe(true)

    write.resolve({ connectionId: 'tc-azure', allowed: true })
    await flushPromises()
    expect(toggle(second).element.checked).toBe(true)
    expect(toggle(second).element.disabled).toBe(false)
    expect(second.get('[data-testid="tenant-chat-connections-saved"]').text()).toBe('Clients may now use Tenant Azure OpenAI for chat.')
  })

  it('applies a write that finished while the reopened section read the connections', async () => {
    setConnectionChatUse.mockResolvedValue({ connectionId: 'tc-azure', allowed: true })
    listTenantChatConnections.mockResolvedValueOnce([connection()])
    const first = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
    await flushPromises()

    // The read of the reopened section starts before the write finishes and returns the permission before the write.
    const read = deferred<TenantAiConnection[]>()
    listTenantChatConnections.mockReturnValueOnce(read.promise)
    const second = mount(TenantChatConnectionsSection, { props: { tenantId: 't1' } })
    await toggle(first).setValue(true)
    await flushPromises()
    first.unmount()
    read.resolve([connection()])
    await flushPromises()

    expect(toggle(second).element.checked).toBe(true)
  })

  it('says that the tenant has no AI connection', async () => {
    const wrapper = await mountSection([])

    expect(wrapper.find('[data-testid="tenant-chat-connections-empty"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="tenant-chat-connections-table"]').exists()).toBe(false)
  })

  it('shows the notice of the license and disables the switches while the license does not cover the chat', async () => {
    useSession().setLicensingState('commercial', [{
      key: 'ai-chat', displayName: 'AI chat', requiresCommercial: true, overrideState: 'default', isAvailable: false, message: NOT_IN_LICENSE, reason: 'notInLicense',
    }])
    const wrapper = await mountSection([connection({ chatUseAllowed: true })])

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(toggle(wrapper).element.checked).toBe(true)
    expect(toggle(wrapper).element.disabled).toBe(true)
  })

  it('shows the notice of the license when ProPR refuses the change for the license', async () => {
    setConnectionChatUse.mockRejectedValue(new ChatSettingsError(NOT_IN_LICENSE, 409, null, NOT_IN_LICENSE))
    const wrapper = await mountSection()

    await toggle(wrapper).setValue(true)
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(toggle(wrapper).element.checked).toBe(false)
    expect(toggle(wrapper).element.disabled).toBe(true)
  })
})
