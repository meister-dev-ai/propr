// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

export type ChangeKindTone = 'added' | 'deleted' | 'modified' | 'moved' | 'other'

export interface ChangeKind {
  /** The letter that the file tree and the diff header show. */
  letter: string
  /** The change in words, for the tooltip and the accessible name. */
  label: string
  tone: ChangeKindTone
}

const KNOWN: Record<string, ChangeKind> = {
  added: { letter: 'A', label: 'Added', tone: 'added' },
  deleted: { letter: 'D', label: 'Deleted', tone: 'deleted' },
  modified: { letter: 'M', label: 'Modified', tone: 'modified' },
  edit: { letter: 'M', label: 'Modified', tone: 'modified' },
  renamed: { letter: 'R', label: 'Renamed', tone: 'moved' },
  copied: { letter: 'C', label: 'Copied', tone: 'moved' },
}

/**
 * The letter, the label and the colour of a change type. The providers spell the change types in different cases, and a
 * change type that ProPR does not know shows its first letter and its own name.
 */
export function changeKindOf(changeType: string | null | undefined): ChangeKind | null {
  const raw = (changeType ?? '').trim()
  if (!raw) return null
  const known = KNOWN[raw.toLowerCase()]
  if (known) return known
  return { letter: raw.charAt(0).toUpperCase(), label: raw.charAt(0).toUpperCase() + raw.slice(1), tone: 'other' }
}
