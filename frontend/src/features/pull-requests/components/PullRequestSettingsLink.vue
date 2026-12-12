<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <!-- The settings open in a new browser tab, so a draft in the composer of the PR view stays. -->
    <RouterLink
        :to="SETTINGS_LINK"
        target="_blank"
        rel="noopener"
        title="Opens the settings in a new browser tab"
        data-testid="comment-settings-link"
    >Open Source control accounts ↗</RouterLink>
</template>

<script setup lang="ts">
const SETTINGS_LINK = { path: '/settings', query: { tab: 'scm-accounts' } }
</script>
