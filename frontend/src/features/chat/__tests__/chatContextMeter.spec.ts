// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it } from 'vitest'
import { contextMeterOf, costText } from '@/features/chat/chatContextMeter'

const usage = (lastCallInputTokens: number, costUsd: number | null = null, calls = 1) =>
  ({ calls, lastCallInputTokens, inputTokens: lastCallInputTokens, outputTokens: 10, costUsd })
const model = { name: 'GPT', contextTokens: 100_000 }

describe('contextMeterOf', () => {
  it.each([
    [10_000, 'normal', '10 %'],
    [75_000, 'high', '75 %'],
    [90_000, 'high', '90 %'],
    [90_001, 'full', '90 %'],
    [250_000, 'full', '100 %'],
  ])('rates %i of 100,000 input tokens as %s', (tokens, level, label) => {
    const meter = contextMeterOf(usage(tokens), model)
    expect(meter?.level).toBe(level)
    expect(meter?.label).toBe(label)
    expect(meter?.share).toBeLessThanOrEqual(1)
  })

  it('names one model call and leaves out an unknown cost', () => {
    expect(contextMeterOf(usage(10_000), model)?.details.split('\n')[1]).toBe('Last answer: 10,000 input tokens and 10 output tokens in 1 model call.')
  })

  it('returns no meter before the first answer', () => {
    expect(contextMeterOf(null, model)).toBeNull()
  })

  it('keeps the input tokens and the usage of the last answer without a known context window', () => {
    const meter = contextMeterOf(usage(35_273, 0.02), { name: 'Opus', contextTokens: 0 })
    expect(meter).toEqual({
      share: null,
      level: 'normal',
      label: '35.3K',
      details: [
        'Context: the last model call read 35,273 input tokens. ProPR does not know how many input tokens Opus accepts.',
        'Last answer: 35,273 input tokens and 10 output tokens in 1 model call and cost $0.02.',
      ].join('\n'),
    })
    expect(contextMeterOf(usage(1), null)?.details.split('\n')[0]).toBe(
      'Context: the last model call read 1 input tokens. ProPR does not know how many input tokens the selected model accepts.')
  })
})

describe('costText', () => {
  it.each([[0.02, '$0.02'], [0.0042, '$0.0042'], [1.5, '$1.50']])('writes %d as %s', (cost, text) => {
    expect(costText(cost)).toBe(text)
  })
})
