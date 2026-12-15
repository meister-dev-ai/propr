// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/** The tokens and the cost of the model calls of one turn. */
export interface ChatTurnUsage {
  /** The number of model calls that reported their usage. */
  calls: number
  /** The input tokens of the last model call, which read the whole conversation. */
  lastCallInputTokens: number
  inputTokens: number
  outputTokens: number
  /** The cost in US dollars, or null when one call has no price. */
  costUsd: number | null
}

/** How full the context window is: below 75 %, up to 90 %, or above. */
export type ChatContextLevel = 'normal' | 'high' | 'full'

/** The context meter of the composer. */
export interface ChatContextMeter {
  /** The share of the context window that the last model call used, from 0 to 1, or null when the window is unknown. */
  share: number | null
  level: ChatContextLevel
  /** The share in whole percent, such as "18 %", or the input tokens of the last call, such as "35K", without a window. */
  label: string
  /** The numbers behind the share and the usage of the last answer, one sentence per line. */
  details: string
}

const HIGH_SHARE = 0.75
const FULL_SHARE = 0.9

const whole = (value: number) => value.toLocaleString('en-US')
const compact = (value: number) => new Intl.NumberFormat('en-US', { notation: 'compact', maximumFractionDigits: 1 }).format(value)

/** The cost in US dollars with two decimals, or four below one cent. */
export function costText(costUsd: number): string {
  return `$${costUsd.toFixed(costUsd < 0.01 ? 4 : 2)}`
}

/**
 * Returns the meter for the usage of the last turn and the context window of the selected model, or null before the first
 * answer. The next message sends the conversation again, so the window of the selected model is the one that matters.
 * Without a known window, the meter shows the input tokens of the last call and keeps the usage of the last answer.
 */
export function contextMeterOf(usage: ChatTurnUsage | null, model: { name: string; contextTokens: number } | null): ChatContextMeter | null {
  if (!usage) return null
  const calls = usage.calls === 1 ? '1 model call' : `${whole(usage.calls)} model calls`
  const cost = usage.costUsd === null ? '' : ` and cost ${costText(usage.costUsd)}`
  const lastAnswer = `Last answer: ${whole(usage.inputTokens)} input tokens and ${whole(usage.outputTokens)} output tokens in ${calls}${cost}.`
  if (!model || model.contextTokens <= 0) {
    const name = model ? model.name : 'the selected model'
    return {
      share: null,
      level: 'normal',
      label: compact(usage.lastCallInputTokens),
      details: [
        `Context: the last model call read ${whole(usage.lastCallInputTokens)} input tokens. ProPR does not know how many input tokens ${name} accepts.`,
        lastAnswer,
      ].join('\n'),
    }
  }
  const share = Math.min(1, usage.lastCallInputTokens / model.contextTokens)
  const percent = Math.round(share * 100)
  const level: ChatContextLevel = share > FULL_SHARE ? 'full' : share >= HIGH_SHARE ? 'high' : 'normal'
  return {
    share,
    level,
    label: `${percent} %`,
    details: [
      `Context: the last model call read ${whole(usage.lastCallInputTokens)} of the ${whole(model.contextTokens)} input tokens that ${model.name} accepts (${percent} %).`,
      lastAnswer,
    ].join('\n'),
  }
}
