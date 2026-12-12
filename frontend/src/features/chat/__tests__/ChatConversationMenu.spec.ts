// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ChatConversationMenu from '@/features/chat/components/ChatConversationMenu.vue'

const entry = (id: string, running = false) => ({
  id, kind: 'general', pullRequest: null, title: id, lastMessageAt: '2026-12-10T08:00:00Z', lastModelId: null,
  runningTurn: running ? { id: 't', status: 'running', createdAt: '' } : null,
})

describe('ChatConversationMenu', () => {
  beforeEach(() => { vi.useFakeTimers() })
  afterEach(() => { vi.useRealTimers() })

  it('marks a running answer and refreshes the open list until no answer runs', async () => {
    const wrapper = mount(ChatConversationMenu, {
      props: { clientId: 'c1', conversations: [entry('a', true), entry('b')], currentId: null, loading: false, error: '', more: false } as never,
    })
    vi.advanceTimersByTime(30_000)
    expect(wrapper.emitted('refresh')).toBeUndefined()

    await wrapper.get('[data-testid="chat-menu-toggle"]').trigger('click')
    expect(wrapper.findAll('[data-testid="chat-menu-running"]').map(mark => mark.text())).toEqual(['Answer in progress ·'])
    vi.advanceTimersByTime(20_000)
    expect(wrapper.emitted('refresh')).toHaveLength(2)

    await wrapper.setProps({ conversations: [entry('a'), entry('b')] } as never)
    vi.advanceTimersByTime(60_000)
    expect(wrapper.emitted('refresh')).toHaveLength(2)
    wrapper.unmount()
  })
})
