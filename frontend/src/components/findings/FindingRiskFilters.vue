<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
  <div class="risk-filters" :class="{ 'risk-filters--inline': inline }" role="group" aria-label="Finding risk filters">
    <label v-for="dimension in RISK_DIMENSIONS" :key="dimension.key">
      {{ dimension.label }}
      <select
        :value="modelValue[dimension.key] ?? ''"
        :aria-label="`Filter finding ${dimension.label.toLowerCase()}`"
        :disabled="disabled"
        @change="patch(dimension.key, ($event.target as HTMLSelectElement).value)"
      >
        <option value="">All</option>
        <option v-for="option in RISK_OPTIONS[dimension.key]" :key="option" :value="option">{{ riskLabel(option) }}</option>
      </select>
    </label>
  </div>
</template>

<script setup lang="ts">
import { RISK_DIMENSIONS, RISK_OPTIONS, riskLabel, type FindingRiskFilters, type RiskDimension } from '@/features/reviews/findingRisk'
// The inline variant places each label beside its select, for a toolbar row.
const props = withDefaults(defineProps<{ modelValue?: FindingRiskFilters; disabled?: boolean; inline?: boolean }>(), { modelValue: () => ({}), inline: false })
const emit = defineEmits<{ 'update:modelValue': [filters: FindingRiskFilters] }>()
function patch(key: RiskDimension, value: string) { emit('update:modelValue', { ...props.modelValue, [key]: value }) }
</script>

<style scoped>
.risk-filters { display: flex; flex-wrap: wrap; gap: 0.65rem; margin-block: 0.6rem; }
.risk-filters label { display: flex; flex: 1 1 8rem; min-width: 0; flex-direction: column; gap: 0.3rem; font-size: 0.78rem; color: var(--color-text-muted); }
.risk-filters select { width: 100%; min-height: 2rem; border: 1px solid var(--color-border); border-radius: var(--radius-xs); padding: 0.3rem 0.5rem; color: var(--color-text); font: inherit; }
.risk-filters:not(.risk-filters--inline) select { background: var(--color-surface); }
.risk-filters select:focus-visible { outline: 2px solid var(--color-accent); outline-offset: 2px; }
.risk-filters select:disabled { opacity: 0.6; }
.risk-filters--inline { gap: 0.4rem 0.6rem; margin-block: 0; }
.risk-filters--inline label { flex: 0 0 auto; flex-direction: row; align-items: center; gap: 0.35rem; margin: 0; font-size: 0.72rem; white-space: nowrap; }
.risk-filters--inline select { width: auto; min-height: 1.85rem; padding: 0.2rem 1.5rem 0.2rem 0.45rem; background-position: right 0.4rem center; font-size: 0.78rem; }
</style>
