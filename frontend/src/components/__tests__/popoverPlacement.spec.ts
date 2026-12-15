// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { placePopover } from '@/components/popoverPlacement'

const trigger = (left: number, top: number, width = 100, height = 30) => ({ left, top, right: left + width, bottom: top + height })

describe('placePopover', () => {
  it('opens below the left edge of the trigger when the panel fits', () => {
    expect(placePopover(trigger(100, 40), { width: 200, height: 300 }, { width: 1000, height: 800 }))
      .toEqual({ top: 76, left: 100, maxHeight: 716 })
  })

  it('ends at the right edge of the trigger when the panel would reach past the viewport', () => {
    expect(placePopover(trigger(800, 40), { width: 300, height: 100 }, { width: 1000, height: 800 }).left).toBe(600)
  })

  it('keeps a panel wider than the space on both sides of the trigger within the left edge of the viewport', () => {
    expect(placePopover(trigger(100, 40), { width: 256, height: 100 }, { width: 320, height: 600 }).left).toBe(8)
  })

  it('keeps the panel of a trigger at the right edge within the right edge of the viewport', () => {
    expect(placePopover(trigger(300, 40), { width: 100, height: 100 }, { width: 320, height: 600 }).left).toBe(212)
  })

  it('opens above the trigger when the space below is too small and the space above is larger', () => {
    expect(placePopover(trigger(100, 500), { width: 200, height: 300 }, { width: 1000, height: 600 }))
      .toEqual({ top: 194, left: 100, maxHeight: 486 })
  })

  it('stays below the trigger and scrolls when the space below is the larger one', () => {
    expect(placePopover(trigger(100, 100), { width: 200, height: 900 }, { width: 1000, height: 600 }))
      .toEqual({ top: 136, left: 100, maxHeight: 456 })
  })
})
