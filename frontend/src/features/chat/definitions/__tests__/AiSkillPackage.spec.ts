// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { enableAutoUnmount, mount } from '@vue/test-utils'
import { afterEach, expect, it, vi } from 'vitest'
import AiDefinitionEditor from '@/features/chat/definitions/AiDefinitionEditor.vue'

enableAutoUnmount(afterEach)

it('locks the fields and the save until an import has read its files', async () => {
  const wrapper = mount(AiDefinitionEditor, {
    props: {
      owner: { kind: 'client', id: '1' }, kind: 'skill', definition: null, readOnly: false, skills: [],
      choices: { repositories: [], models: [], proCursorAvailable: false },
    },
    attachTo: document.body,
  })
  const locked = (): boolean => wrapper.get<HTMLFieldSetElement>('.ai-definition-fields').element.disabled
  const save = (): boolean => wrapper.get<HTMLButtonElement>('[data-testid="ai-definition-save"]').element.disabled
  for (const field of ['name', 'description', 'text']) await wrapper.get(`[data-testid="ai-definition-${field}"]`).setValue('Own')
  expect([locked(), save()]).toEqual([false, false])

  let finish = (_: ArrayBuffer): void => undefined
  const file = new File([], 'SKILL.md')
  file.arrayBuffer = () => new Promise((resolve) => { finish = resolve })
  const read = vi.spyOn(file, 'arrayBuffer')
  const input = wrapper.get<HTMLInputElement>('[data-testid="ai-skill-file-input"]')
  Object.defineProperty(input.element, 'files', { value: [file] })
  await input.trigger('change')
  await vi.waitFor(() => expect(read).toHaveBeenCalled())
  expect([locked(), save()]).toEqual([true, true])

  finish(new TextEncoder().encode('---\nname: imported\ndescription: b\n---\nText').buffer as ArrayBuffer)
  await vi.waitFor(() => expect(locked()).toBe(false))
  expect(wrapper.get<HTMLInputElement>('[data-testid="ai-definition-name"]').element.value).toBe('imported')
})
