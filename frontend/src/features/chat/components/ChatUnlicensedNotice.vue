<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <p class="premium-unavailable-state chat-unlicensed-notice" role="note" data-testid="chat-unlicensed">
        <i class="fi fi-rr-lock" aria-hidden="true"></i>
        <span>{{ message?.trim() || CHAT_UNLICENSED_FALLBACK }}</span>
    </p>
</template>

<script setup lang="ts">
import { CHAT_UNLICENSED_FALLBACK } from '@/features/chat/chatLicense'

// The notice above the chat settings of a tenant or a client while their controls are disabled, because the license of
// the installation does not cover the AI chat. The message comes from the capability and tells whether a license is
// missing, does not include the chat or an administrator turned the chat off.
defineProps<{
    /** The message of the capability; the notice states the general requirement without one. */
    message?: string | null
}>()
</script>

<style scoped>
.chat-unlicensed-notice {
    display: flex;
    align-items: baseline;
    gap: 0.5rem;
    margin: 0 0 0.75rem;
    font-size: 0.85rem;
    color: var(--color-text-muted);
}

.chat-unlicensed-notice i {
    color: var(--color-text-muted);
}
</style>
