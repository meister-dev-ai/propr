// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import TenantChatSection from '../TenantChatSection.vue'
import { useSession } from '@/composables/useSession'
import type { TenantDto } from '@/services/tenantAdminService'
import { TenantApiError } from '@/services/tenantApiClient'

const getTenant = vi.fn()
const updateTenant = vi.fn()

vi.mock('@/services/tenantAdminService', () => ({
  getTenant: (...a: unknown[]) => getTenant(...a),
  updateTenant: (...a: unknown[]) => updateTenant(...a),
}))

const NOT_IN_LICENSE = "This installation's license does not cover the AI chat. A license that includes it is required."

const tenant = (overrides: Partial<TenantDto> = {}): TenantDto =>
  ({
    id: 't1',
    slug: 'acme',
    displayName: 'Acme',
    isActive: true,
    localLoginEnabled: true,
    isEditable: true,
    createdAt: '2026-09-01T00:00:00Z',
    updatedAt: '2026-09-01T00:00:00Z',
    chatPolicy: 'installationDefault',
    chatRetentionDays: null,
    installationDefaultAllowsChat: false,
    installationChatRetentionDays: 30,
    ...overrides,
  }) as TenantDto

async function mountSection(...reads: TenantDto[]) {
  for (const read of reads) getTenant.mockResolvedValueOnce(read)
  const wrapper = mount(TenantChatSection, { props: { tenantId: 't1' } })
  await flushPromises()
  return wrapper
}

const input = (wrapper: VueWrapper, testId: string) => wrapper.get<HTMLInputElement>(`[data-testid="${testId}"]`)

describe('TenantChatSection', () => {
  beforeEach(() => {
    getTenant.mockReset()
    updateTenant.mockReset()
    useSession().setLicensingState('commercial', [])
  })

  it('names the installation default and its effect, and the installation value of the retention', async () => {
    const wrapper = await mountSection(tenant())

    expect(input(wrapper, 'tenant-chat-policy-installationDefault').element.checked).toBe(true)
    expect(wrapper.get('[data-testid="tenant-chat-installation"]').text()).toBe('The installation default is currently off: if this tenant follows it, its clients cannot chat.')
    expect(wrapper.get('[data-testid="tenant-chat-effect"]').text()).toContain('cannot chat')
    expect(input(wrapper, 'tenant-chat-retention-installation').element.checked).toBe(true)
    expect(wrapper.text()).toContain('Use the installation value (30 days)')
    expect(wrapper.find('[data-testid="tenant-chat-retention-days"]').exists()).toBe(false)
  })

  it('allows chat with a retention of 14 days and shows the values read back', async () => {
    // The read after the save returns 21 days, as when another administrator saved in the meantime.
    const wrapper = await mountSection(tenant(), tenant({ chatPolicy: 'allowed', chatRetentionDays: 21 }))
    updateTenant.mockResolvedValue(tenant({ chatPolicy: 'allowed', chatRetentionDays: 14 }))

    await input(wrapper, 'tenant-chat-policy-allowed').setValue(true)
    expect(wrapper.get('[data-testid="tenant-chat-effect"]').text()).toContain('can chat')
    await input(wrapper, 'tenant-chat-retention-tenant').setValue(true)
    await input(wrapper, 'tenant-chat-retention-days').setValue('14')
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    expect(updateTenant).toHaveBeenCalledWith('t1', { chatPolicy: 'allowed', chatRetentionDays: 14 })
    expect(getTenant).toHaveBeenCalledTimes(2)
    expect(input(wrapper, 'tenant-chat-policy-allowed').element.checked).toBe(true)
    expect(input(wrapper, 'tenant-chat-retention-days').element.value).toBe('21')
    expect(wrapper.get('[data-testid="tenant-chat-saved"]').text()).toBe('Chat settings saved.')
    // The values read back are the new starting point, so the save is disabled until the next change.
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(true)
  })

  it('returns the retention to the installation value with 0 and sends no policy that it did not change', async () => {
    const wrapper = await mountSection(tenant({ chatPolicy: 'allowed', chatRetentionDays: 14 }), tenant({ chatPolicy: 'forbidden' }))
    updateTenant.mockResolvedValue(tenant({ chatPolicy: 'allowed' }))
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(true)

    await input(wrapper, 'tenant-chat-retention-installation').setValue(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    // Another administrator forbade chat after the first read; the save keeps that decision.
    expect(updateTenant).toHaveBeenCalledWith('t1', { chatRetentionDays: 0 })
    expect(input(wrapper, 'tenant-chat-policy-forbidden').element.checked).toBe(true)
    expect(input(wrapper, 'tenant-chat-retention-installation').element.checked).toBe(true)
  })

  it('sends only the policy when the retention is unchanged', async () => {
    const wrapper = await mountSection(tenant({ chatRetentionDays: 14 }), tenant({ chatPolicy: 'forbidden', chatRetentionDays: 14 }))
    updateTenant.mockResolvedValue(tenant({ chatPolicy: 'forbidden', chatRetentionDays: 14 }))

    await input(wrapper, 'tenant-chat-policy-forbidden').setValue(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    expect(updateTenant).toHaveBeenCalledWith('t1', { chatPolicy: 'forbidden' })
  })

  it.each(['0', '366', '2.5', ''])('refuses a retention of %s days before the save', async (days) => {
    const wrapper = await mountSection(tenant())

    await input(wrapper, 'tenant-chat-retention-tenant').setValue(true)
    await input(wrapper, 'tenant-chat-retention-days').setValue(days)

    expect(wrapper.get('[data-testid="tenant-chat-retention-error"]').text()).toBe('Enter a whole number of days from 1 to 365.')
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(true)
  })

  it('hides the form after a failed read, so the initial values cannot be saved over the stored ones', async () => {
    getTenant.mockRejectedValueOnce(new Error('Tenant unavailable')).mockResolvedValueOnce(tenant({ chatPolicy: 'forbidden' }))
    const wrapper = mount(TenantChatSection, { props: { tenantId: 't1' } })
    await flushPromises()

    expect(wrapper.find('[data-testid="tenant-chat-save"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="tenant-chat-error"]').text()).toContain('Tenant unavailable')

    await wrapper.get('[data-testid="tenant-chat-retry"]').trigger('click')
    await flushPromises()
    expect(input(wrapper, 'tenant-chat-policy-forbidden').element.checked).toBe(true)
  })

  it('describes the installation default for a tenant that follows it, while the tenant forbids chat', async () => {
    const wrapper = await mountSection(tenant({ chatPolicy: 'forbidden', installationDefaultAllowsChat: true }))

    expect(wrapper.get('[data-testid="tenant-chat-installation"]').text()).toBe('The installation default is currently on: if this tenant follows it, its clients can chat.')
    expect(wrapper.get('[data-testid="tenant-chat-effect"]').text()).toContain('cannot chat')
  })

  it('reads the tenant again after a failed save and shows the values that ProPR stored', async () => {
    // The server stored the policy, and the answer was lost.
    const wrapper = await mountSection(tenant(), tenant({ chatPolicy: 'allowed' }))
    updateTenant.mockRejectedValue(new Error('The connection to ProPR was interrupted.'))

    await input(wrapper, 'tenant-chat-policy-allowed').setValue(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    expect(getTenant).toHaveBeenCalledTimes(2)
    expect(input(wrapper, 'tenant-chat-policy-allowed').element.checked).toBe(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(true)
    expect(wrapper.get('[data-testid="tenant-chat-error"]').text()).toBe(
      'The connection to ProPR was interrupted. The form shows the chat settings that ProPR holds after the failed save.',
    )
  })

  it('keeps the change in the form when ProPR refuses the save with a client error', async () => {
    const wrapper = await mountSection(tenant())
    updateTenant.mockRejectedValue(new TenantApiError('The chat policy is not valid.', 400))

    await input(wrapper, 'tenant-chat-policy-allowed').setValue(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    expect(getTenant).toHaveBeenCalledTimes(1)
    expect(wrapper.get('[data-testid="tenant-chat-error"]').text()).toBe('The chat policy is not valid.')
    expect(input(wrapper, 'tenant-chat-policy-allowed').element.checked).toBe(true)
  })

  it('shows an unknown state with a button to read again when the read after a failed save fails too', async () => {
    getTenant.mockResolvedValueOnce(tenant()).mockRejectedValueOnce(new Error('Tenant unavailable')).mockResolvedValueOnce(tenant({ chatPolicy: 'allowed' }))
    updateTenant.mockRejectedValue(new Error('The connection to ProPR was interrupted.'))
    const wrapper = mount(TenantChatSection, { props: { tenantId: 't1' } })
    await flushPromises()

    await input(wrapper, 'tenant-chat-policy-allowed').setValue(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="tenant-chat-error"]').text()).toBe(
      'The connection to ProPR was interrupted. ProPR could not read the chat settings again, so it is not known whether the change was stored.',
    )
    expect(wrapper.find('[data-testid="tenant-chat-save"]').exists()).toBe(false)
    await wrapper.get('[data-testid="tenant-chat-retry"]').trigger('click')
    await flushPromises()
    expect(input(wrapper, 'tenant-chat-policy-allowed').element.checked).toBe(true)
  })

  it('shows the notice of the license and disables the form with its change when the license stops covering the chat', async () => {
    const wrapper = await mountSection(tenant({ chatPolicy: 'allowed' }))
    await input(wrapper, 'tenant-chat-policy-forbidden').setValue(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(false)

    useSession().setLicensingState('commercial', [{
      key: 'ai-chat', displayName: 'AI chat', requiresCommercial: true, overrideState: 'default', isAvailable: false, message: NOT_IN_LICENSE, reason: 'notInLicense',
    }])
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(input(wrapper, 'tenant-chat-policy-forbidden').element.checked).toBe(true)
    expect(input(wrapper, 'tenant-chat-policy-allowed').element.disabled).toBe(true)
    expect(input(wrapper, 'tenant-chat-policy-allowed').attributes('title')).toBe(NOT_IN_LICENSE)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    expect(updateTenant).not.toHaveBeenCalled()
  })

  it('shows the notice of the license when ProPR refuses the save for the license', async () => {
    updateTenant.mockRejectedValue(new TenantApiError(NOT_IN_LICENSE, 409, 'premium_feature_unavailable', 'ai-chat'))
    const wrapper = await mountSection(tenant())

    await input(wrapper, 'tenant-chat-policy-allowed').setValue(true)
    await wrapper.get('[data-testid="tenant-chat-save"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="chat-unlicensed"]').text()).toBe(NOT_IN_LICENSE)
    expect(wrapper.find('[data-testid="tenant-chat-error"]').exists()).toBe(false)
    expect(input(wrapper, 'tenant-chat-policy-forbidden').element.disabled).toBe(true)
    // The form keeps its change, so the license alone disables the save.
    expect(input(wrapper, 'tenant-chat-policy-allowed').element.checked).toBe(true)
    expect(wrapper.get<HTMLButtonElement>('[data-testid="tenant-chat-save"]').element.disabled).toBe(true)
  })
})
