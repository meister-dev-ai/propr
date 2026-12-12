<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<!-- The labels of the badge line of a ProPR comment, such as "Severity: Warning" and "Risk: Medium", as chips. ProPR
     posts them as images of shields.io; the chips show the same labels without a request to shields.io. -->
<template>
    <ul v-if="badges.length > 0" class="propr-badges" data-testid="propr-badges" aria-label="Finding labels">
        <li v-for="(badge, index) in badges" :key="index" class="propr-badge" :class="toneOf(badge)" data-testid="propr-badge">{{ badge }}</li>
    </ul>
</template>

<script setup lang="ts">
defineProps<{ badges: string[] }>()

const TONES: Record<string, Record<string, string>> = {
    Severity: { Error: 'danger', Warning: 'warning', Suggestion: 'accent', Info: 'info' },
    Risk: { Critical: 'danger', High: 'danger', Medium: 'warning', Low: 'success' },
}

function toneOf(badge: string): string {
    const separator = badge.indexOf(': ')
    const dimension = separator > 0 ? badge.slice(0, separator) : ''
    const value = separator > 0 ? badge.slice(separator + 2) : ''
    if (dimension === 'Type') return 'propr-badge--accent'
    const tone = TONES[dimension]?.[value]
    return tone ? `propr-badge--${tone}` : 'propr-badge--neutral'
}
</script>

<style scoped>
.propr-badges {
    display: flex;
    flex-wrap: wrap;
    gap: 0.3rem;
    margin: 0 0 0.4rem;
    padding: 0;
    list-style: none;
}
.propr-badge {
    border: 1px solid var(--color-border);
    border-radius: var(--radius-pill);
    padding: 0.05rem 0.5rem;
    font-size: 0.72rem;
    color: var(--color-text-muted);
}
.propr-badge--danger {
    color: var(--color-danger);
}
.propr-badge--warning {
    color: var(--color-warning);
}
.propr-badge--accent {
    color: var(--color-accent);
}
.propr-badge--info {
    color: var(--color-info);
}
.propr-badge--success {
    color: var(--color-success);
}
</style>
