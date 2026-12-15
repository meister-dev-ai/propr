<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<!-- The filters on the finding metadata of Code Insights, for the filter panel of a tab: the kind, the classification,
     the outcome and the risk assessment. The parent places the fields, for example one per line in a filter panel. -->
<template>
    <label class="finding-filter">Kind
        <select :value="modelValue.kind" aria-label="Filter finding kinds" :disabled="disabled" @change="patch('kind', $event)">
            <option value="">All</option>
            <option v-for="kind in kinds" :key="kind" :value="kind">{{ findingLabel(kind) }}</option>
        </select>
    </label>
    <label class="finding-filter">Classification
        <select :value="modelValue.severity" aria-label="Filter finding severity" :disabled="disabled" @change="patch('severity', $event)">
            <option value="">All</option>
            <option v-for="option in FINDING_SEVERITY_OPTIONS" :key="option.value" :value="option.value">{{ option.label }}</option>
        </select>
    </label>
    <label class="finding-filter">Outcome
        <select :value="modelValue.outcome" aria-label="Filter finding outcomes" :disabled="disabled" @change="patch('outcome', $event)">
            <option value="">All</option>
            <option v-for="option in FINDING_OUTCOME_OPTIONS" :key="option.value" :value="option.value">{{ option.label }}</option>
        </select>
    </label>
    <FindingRiskFilters inline :model-value="modelValue" :disabled="disabled" @update:model-value="emit('update:modelValue', { ...modelValue, ...$event })" />
</template>

<script setup lang="ts">
import FindingRiskFilters from '@/components/findings/FindingRiskFilters.vue'
import { FINDING_OUTCOME_OPTIONS, FINDING_SEVERITY_OPTIONS, findingLabel, type FindingFilters } from './reviewBrowserFindings'

const props = withDefaults(defineProps<{
    modelValue: FindingFilters
    /** The kinds of the loaded findings, from their core tags. */
    kinds: string[]
    disabled?: boolean
}>(), { disabled: false })

const emit = defineEmits<{ 'update:modelValue': [filters: FindingFilters] }>()

function patch(key: 'kind' | 'severity' | 'outcome', event: Event): void {
    emit('update:modelValue', { ...props.modelValue, [key]: (event.target as HTMLSelectElement).value })
}
</script>

<style scoped>
.finding-filter {
    display: flex;
    align-items: center;
    gap: 0.35rem;
    margin: 0;
    color: var(--color-text-muted);
    font-size: 0.72rem;
    white-space: nowrap;
}
.finding-filter select {
    width: auto;
    min-height: 1.85rem;
    padding: 0.2rem 1.5rem 0.2rem 0.45rem;
    border-radius: var(--radius-xs);
    background-position: right 0.4rem center;
    font-size: 0.78rem;
}
</style>
