// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, ref, type ComputedRef } from 'vue'
import { useSession } from '@/composables/useSession'

/** The licensed capability that covers the AI chat, its settings included. */
export const AI_CHAT_CAPABILITY = 'ai-chat'

/** The text of the notice when neither the session nor a refused write carries a message of the capability. */
export const CHAT_UNLICENSED_FALLBACK = 'The AI chat requires a commercial license.'

/**
 * Reads the answer of a write that the license refused. ProPR answers such a write with 409 and the payload of every
 * unavailable commercial capability, `premium_feature_unavailable` with the capability as `feature`. Returns the message
 * of the payload, or null for any other answer.
 */
export function chatUnlicensedMessageOf(status: number, error: unknown): string | null {
  if (status !== 409 || !error || typeof error !== 'object') return null
  const payload = error as { error?: unknown; feature?: unknown; message?: unknown }
  if (payload.error !== 'premium_feature_unavailable' || payload.feature !== AI_CHAT_CAPABILITY) return null
  return typeof payload.message === 'string' && payload.message.trim() ? payload.message.trim() : CHAT_UNLICENSED_FALLBACK
}

export interface ChatLicense {
  /** The message of the license while the chat settings cannot be changed, or null while they can. */
  unlicensedMessage: ComputedRef<string | null>
  /** Records a write that ProPR refused for the license, so the controls stay disabled after the refusal. */
  refuse: (message: string) => void
}

/**
 * Whether ProPR shows the entry points of the chat. They are left out when the session reports that the license does not
 * cover the chat. A session whose list does not contain the capability shows them.
 */
export function useChatOffered(): ComputedRef<boolean> {
  const { getCapability } = useSession()
  return computed(() => getCapability(AI_CHAT_CAPABILITY)?.isAvailable !== false)
}

/**
 * Whether the license of the installation covers the chat settings. The session lists the capabilities of the
 * installation, so the pages show the notice before the first write. A session whose list does not contain the
 * capability shows no notice; ProPR then decides at the write, and a refused write shows the notice.
 */
export function useChatLicense(): ChatLicense {
  const { getCapability } = useSession()
  const refused = ref<string | null>(null)
  const unlicensedMessage = computed(() => {
    if (refused.value) return refused.value
    const capability = getCapability(AI_CHAT_CAPABILITY)
    return capability && !capability.isAvailable ? capability.message?.trim() || CHAT_UNLICENSED_FALLBACK : null
  })

  return {
    unlicensedMessage,
    refuse: (message: string) => {
      refused.value = message.trim() || CHAT_UNLICENSED_FALLBACK
    },
  }
}
