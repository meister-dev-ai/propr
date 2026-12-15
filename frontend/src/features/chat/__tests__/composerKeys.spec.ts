// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it } from 'vitest'
import { composerKeyRole, INPUT_METHOD_KEY_CODE, isCompositionEnter } from '@/features/chat/composerKeys'

const key = (fields: Partial<{ key: string; shiftKey: boolean; isComposing: boolean; keyCode: number }>) =>
  ({ key: 'Enter', shiftKey: false, isComposing: false, keyCode: 13, ...fields })

describe('composerKeyRole', () => {
  it.each([
    ['Enter', key({}), 'send'],
    ['Shift+Enter', key({ shiftKey: true }), 'other'],
    ['an Enter during a composition', key({ isComposing: true }), 'composition'],
    ['the Enter that ends a composition in Safari', key({ keyCode: INPUT_METHOD_KEY_CODE }), 'composition'],
    ['another key', key({ key: 'a', keyCode: 65 }), 'other'],
  ])('rates %s', (_name, event, role) => {
    expect(composerKeyRole(event)).toBe(role)
  })

  it('reads a composition only from Enter', () => {
    expect(isCompositionEnter(key({ key: 'a', isComposing: true }))).toBe(false)
  })
})
