// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import TenantPersonalTokensSection from '../TenantPersonalTokensSection.vue'
import type { TenantDto } from '@/services/tenantAdminService'

const getTenant = vi.fn()
const updateTenant = vi.fn()

vi.mock('@/services/tenantAdminService', () => ({
  getTenant: (...a: unknown[]) => getTenant(...a),
  updateTenant: (...a: unknown[]) => updateTenant(...a),
}))

const tenant = (personalScmTokensEnabled: boolean | undefined): TenantDto =>
  ({
    id: 't1',
    slug: 'acme',
    displayName: 'Acme',
    isActive: true,
    localLoginEnabled: true,
    isEditable: true,
    createdAt: '2026-09-01T00:00:00Z',
    updatedAt: '2026-09-01T00:00:00Z',
    personalScmTokensEnabled,
  }) as TenantDto

const checkbox = (wrapper: ReturnType<typeof mount>) =>
  wrapper.get<HTMLInputElement>('[data-testid="tenant-personal-tokens-enabled"]')

describe('TenantPersonalTokensSection', () => {
  beforeEach(() => {
    getTenant.mockReset()
    updateTenant.mockReset()
  })

  it('shows the stored setting and treats a missing value as permitted', async () => {
    getTenant.mockResolvedValueOnce(tenant(false))
    const off = mount(TenantPersonalTokensSection, { props: { tenantId: 't1' } })
    await flushPromises()
    expect(checkbox(off).element.checked).toBe(false)

    getTenant.mockResolvedValueOnce(tenant(undefined))
    const missing = mount(TenantPersonalTokensSection, { props: { tenantId: 't1' } })
    await flushPromises()
    expect(checkbox(missing).element.checked).toBe(true)
  })

  it('saves the switch and shows the value read back from the server', async () => {
    // The read after the save returns the opposite of the value the administrator chose, so the checkbox can only
    // show it if the section displays the read-back value.
    getTenant.mockResolvedValueOnce(tenant(true)).mockResolvedValueOnce(tenant(true))
    updateTenant.mockResolvedValue(tenant(false))
    const wrapper = mount(TenantPersonalTokensSection, { props: { tenantId: 't1' } })
    await flushPromises()

    await checkbox(wrapper).setValue(false)
    await wrapper.get('[data-testid="tenant-personal-tokens-save"]').trigger('click')
    await flushPromises()

    expect(updateTenant).toHaveBeenCalledWith('t1', { personalScmTokensEnabled: false })
    expect(getTenant).toHaveBeenCalledTimes(2)
    expect(checkbox(wrapper).element.checked).toBe(true)
    expect(wrapper.get('[data-testid="tenant-personal-tokens-saved"]').text()).toBe('Setting saved.')
  })

  it('does not carry the confirmation of a save over to another tenant', async () => {
    getTenant.mockResolvedValueOnce(tenant(true)).mockResolvedValueOnce(tenant(false)).mockResolvedValueOnce(tenant(true))
    updateTenant.mockResolvedValue(tenant(false))
    const wrapper = mount(TenantPersonalTokensSection, { props: { tenantId: 't1' } })
    await flushPromises()
    await checkbox(wrapper).setValue(false)
    await wrapper.get('[data-testid="tenant-personal-tokens-save"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="tenant-personal-tokens-saved"]').exists()).toBe(true)

    await wrapper.setProps({ tenantId: 't2' })
    await flushPromises()

    expect(getTenant).toHaveBeenLastCalledWith('t2')
    expect(wrapper.find('[data-testid="tenant-personal-tokens-saved"]').exists()).toBe(false)
  })

  it('hides the switch after a failed read, so the initial value cannot be saved over the stored one', async () => {
    getTenant.mockRejectedValueOnce(new Error('Tenant unavailable')).mockResolvedValueOnce(tenant(false))
    const wrapper = mount(TenantPersonalTokensSection, { props: { tenantId: 't1' } })
    await flushPromises()

    expect(wrapper.find('[data-testid="tenant-personal-tokens-enabled"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="tenant-personal-tokens-error"]').text()).toContain('Tenant unavailable')

    await wrapper.get('[data-testid="tenant-personal-tokens-retry"]').trigger('click')
    await flushPromises()
    expect(checkbox(wrapper).element.checked).toBe(false)
  })

  it('locks the switch while a save runs, so a change cannot be lost to the value read back', async () => {
    getTenant.mockResolvedValueOnce(tenant(true)).mockResolvedValueOnce(tenant(false))
    let finishSave: (value: TenantDto) => void = () => {}
    updateTenant.mockReturnValue(new Promise((resolve) => { finishSave = resolve }))
    const wrapper = mount(TenantPersonalTokensSection, { props: { tenantId: 't1' } })
    await flushPromises()

    await checkbox(wrapper).setValue(false)
    await wrapper.get('[data-testid="tenant-personal-tokens-save"]').trigger('click')

    expect(checkbox(wrapper).element.disabled).toBe(true)
    finishSave(tenant(false))
    await flushPromises()
    expect(checkbox(wrapper).element.disabled).toBe(false)
    expect(checkbox(wrapper).element.checked).toBe(false)
  })
})
