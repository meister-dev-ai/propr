// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/**
 * The rule for Enter in the chat composer:
 * - Enter sends, also with Ctrl or Cmd held.
 * - Shift+Enter adds a line.
 * - An Enter that belongs to the composition of an input method never sends, because it commits the composed text.
 *
 * Browsers mark the Enter of a composition with `isComposing`. Safari reports the Enter that ends a composition with the key
 * code 229 alone, so the rule also reads the key code.
 */

/** The properties of a keydown that the composer reads. */
export interface ComposerKey {
  readonly key: string
  readonly shiftKey: boolean
  readonly isComposing: boolean
  /** The legacy key code. The value 229 marks a key that an input method processes. */
  readonly keyCode: number
}

/** What a keydown does in the composer: it sends, it belongs to the composition of an input method, or it is another key. */
export type ComposerKeyRole = 'send' | 'composition' | 'other'

/** The key code that browsers give a key that an input method processes. */
export const INPUT_METHOD_KEY_CODE = 229

/** Whether the key is an Enter of the composition of an input method. */
export function isCompositionEnter(key: ComposerKey): boolean {
  return key.key === 'Enter' && (key.isComposing || key.keyCode === INPUT_METHOD_KEY_CODE)
}

/** What the key does in the composer. */
export function composerKeyRole(key: ComposerKey): ComposerKeyRole {
  if (isCompositionEnter(key)) return 'composition'
  return key.key === 'Enter' && !key.shiftKey ? 'send' : 'other'
}
