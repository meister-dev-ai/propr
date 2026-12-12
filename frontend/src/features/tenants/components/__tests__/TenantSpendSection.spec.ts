// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import TenantSpendSection from '@/features/tenants/components/TenantSpendSection.vue'
import type { TenantSpend } from '@/services/tenantBudgetOverviewService'

const getTenantBudgetSpendMock = vi.fn()
let capabilityAvailable = true

vi.mock('@/services/tenantBudgetOverviewService', () => ({
  getTenantBudgetSpend: (tenantId: string, months: number) => getTenantBudgetSpendMock(tenantId, months),
}))

vi.mock('@/composables/useSession', () => ({
  useSession: () => ({
    isCapabilityAvailable: () => capabilityAvailable,
    getCapability: () => ({ isAvailable: capabilityAvailable, message: 'Budgeting requires a commercial license.' }),
  }),
}))

vi.mock('vue-router', () => ({
  useRoute: () => ({ params: { tenantId: 't1' } }),
  RouterLink: { props: ['to'], template: '<a class="router-link"><slot /></a>' },
}))

vi.mock('vue-chartjs', () => ({
  Line: { name: 'LineChartStub', template: '<div class="chart-stub" />' },
}))

vi.mock('chart.js', () => ({
  Chart: { register: () => {} },
  CategoryScale: {},
  LinearScale: {},
  PointElement: {},
  LineElement: {},
  Title: {},
  Tooltip: {},
  Legend: {},
  Filler: {},
}))

function spend(): TenantSpend {
  return {
    tenantId: 't1',
    periodStart: '2026-07-01',
    periodEnd: '2026-07-31',
    asOf: '2026-07-15',
    spentToDateUsd: 90,
    monthlySoftCapUsd: 120,
    monthlyHardCapUsd: 150,
    projectedPeriodSpendUsd: 110,
    months: [
      { year: 2026, month: 6, periodStart: '2026-06-01', spentUsd: 100 },
      { year: 2026, month: 7, periodStart: '2026-07-01', spentUsd: 90 },
    ],
  }
}

function mountView() {
  return mount(TenantSpendSection, {
    global: {
      stubs: {
        BudgetMeter: { template: '<div class="budget-meter-stub" />' },
      },
    },
  })
}

describe('TenantSpendSection', () => {
  it('renders aggregate spend, summed caps, and the trend chart', async () => {
    capabilityAvailable = true
    getTenantBudgetSpendMock.mockResolvedValue({ data: spend() })

    const wrapper = mountView()
    await flushPromises()

    expect(getTenantBudgetSpendMock).toHaveBeenCalledWith('t1', 12)
    expect(wrapper.text()).toContain('Spent to date')
    expect(wrapper.text()).toContain('Summed soft cap')
    expect(wrapper.find('.budget-meter-stub').exists()).toBe(true)
    expect(wrapper.find('.chart-stub').exists()).toBe(true)
  })

  it('shows the upgrade message and does not load when budgeting is unavailable', async () => {
    capabilityAvailable = false
    getTenantBudgetSpendMock.mockClear()

    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.text()).toContain('Budgeting requires a commercial license.')
    expect(getTenantBudgetSpendMock).not.toHaveBeenCalled()
  })

  it('marks a period that was manually reset and stamps the latest reset in UTC', async () => {
    capabilityAvailable = true
    getTenantBudgetSpendMock.mockResolvedValue({
      data: { ...spend(), resetCount: 2, lastResetAt: '2026-07-15T09:14:00Z' },
    })

    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="reset-marker"]').text()).toContain('Reset ×2')
    const note = wrapper.find('[data-testid="reset-note"]').text()
    expect(note).toContain('manually reset 2 times')
    expect(note).toContain('UTC')
    expect(note).toContain('2026')
  })

  it('shows no reset marker for a period that was never reset', async () => {
    capabilityAvailable = true
    getTenantBudgetSpendMock.mockResolvedValue({ data: spend() })

    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="reset-marker"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="reset-note"]').exists()).toBe(false)
  })

  // Both warnings measure against the caps enforcement applies to this aggregate, so they name one source.
  // A tenant that stated one kind of cap has no ceiling of the other kind, and no warning names it.
  describe('projection warnings with only a tenant soft cap configured', () => {
    it('names the tenant as the source of the soft cap it was measured against', async () => {
      capabilityAvailable = true
      getTenantBudgetSpendMock.mockResolvedValue({
        data: {
          ...spend(),
          tenantMonthlySoftCapUsd: 120,
          tenantMonthlyHardCapUsd: null,
          monthlySoftCapUsd: 200,
          monthlyHardCapUsd: 300,
          projectedPeriodSpendUsd: 130,
        },
      })

      const wrapper = mountView()
      await flushPromises()

      expect(wrapper.find('[data-testid="soft-cap-projection-warning"]').text()).toContain('tenant soft cap')
    })

    it('offers no hard-cap warning, because the tenant states no hard cap', async () => {
      capabilityAvailable = true
      getTenantBudgetSpendMock.mockResolvedValue({
        data: {
          ...spend(),
          tenantMonthlySoftCapUsd: 120,
          tenantMonthlyHardCapUsd: null,
          monthlySoftCapUsd: 200,
          monthlyHardCapUsd: 300,
          projectedPeriodSpendUsd: 310,
        },
      })

      const wrapper = mountView()
      await flushPromises()

      expect(wrapper.find('[data-testid="hard-cap-projection-warning"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="soft-cap-projection-warning"]').text()).toContain('tenant soft cap')
    })
  })

  describe('projection warnings with only a tenant hard cap configured', () => {
    it('offers no soft-cap warning, because the tenant states no soft cap', async () => {
      capabilityAvailable = true
      getTenantBudgetSpendMock.mockResolvedValue({
        data: {
          ...spend(),
          tenantMonthlySoftCapUsd: null,
          tenantMonthlyHardCapUsd: 300,
          monthlySoftCapUsd: 120,
          monthlyHardCapUsd: 200,
          projectedPeriodSpendUsd: 130,
        },
      })

      const wrapper = mountView()
      await flushPromises()

      expect(wrapper.find('[data-testid="soft-cap-projection-warning"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="hard-cap-projection-warning"]').exists()).toBe(false)
    })

    it('names the tenant as the source of the hard cap it was measured against', async () => {
      capabilityAvailable = true
      getTenantBudgetSpendMock.mockResolvedValue({
        data: {
          ...spend(),
          tenantMonthlySoftCapUsd: null,
          tenantMonthlyHardCapUsd: 300,
          monthlySoftCapUsd: 120,
          monthlyHardCapUsd: 200,
          projectedPeriodSpendUsd: 310,
        },
      })

      const wrapper = mountView()
      await flushPromises()

      expect(wrapper.find('[data-testid="hard-cap-projection-warning"]').text()).toContain('tenant hard cap')
    })
  })

  it('names the summed client caps when the tenant states neither cap', async () => {
    capabilityAvailable = true
    getTenantBudgetSpendMock.mockResolvedValue({
      data: { ...spend(), monthlySoftCapUsd: 120, monthlyHardCapUsd: 200, projectedPeriodSpendUsd: 210 },
    })

    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="hard-cap-projection-warning"]').text()).toContain('summed hard cap')
  })

  it('offers no reset action, because the tenant page is an aggregate', async () => {
    capabilityAvailable = true
    getTenantBudgetSpendMock.mockResolvedValue({ data: { ...spend(), resetCount: 1 } })

    const wrapper = mountView()
    await flushPromises()

    expect(wrapper.find('[data-testid="reset-spend-button"]').exists()).toBe(false)
  })
})
