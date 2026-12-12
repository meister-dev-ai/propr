// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { strToU8, unzipSync, zipSync, type UnzipFileFilter, type Unzipped } from 'fflate'
import { parse, stringify } from 'yaml'
import type { AiDefinitionDraft, AiDefinitionFileDraft } from '@/features/chat/definitions/aiDefinitionDraft'

// Reads and writes a skill in the format SKILL.md: a folder with a file SKILL.md, whose YAML frontmatter holds the name and
// the description and whose body is the text, and with further files. Other tools read the same folder. The editor loads
// this module with the first import or export.

export const SKILL_FILE = 'SKILL.md'

/** The most bytes of one file of a skill, as ProPR checks them at the save. */
const MAX_FILE_BYTES = 1_000_000

/** The most bytes of all files of a skill together, as ProPR checks them at the save. */
const MAX_FILES_BYTES = 10_000_000

/** The frontmatter fields that ProPR reads. */
const KNOWN_FIELDS = ['name', 'description', 'metadata']

/** A problem of the selected file or folder that the administrator has to correct. */
export class SkillPackageError extends Error {}

/** A file of a selected folder or archive. */
export interface SkillPackageFile {
  path: string
  size: number
  read: () => Promise<Uint8Array>
}

/** A read skill, and what ProPR did not take over. */
export interface ImportedSkill {
  content: Pick<AiDefinitionDraft, 'name' | 'description' | 'text' | 'files'>
  /** A sentence for each group of parts that ProPR left out. */
  notes: string[]
}

/**
 * Lists the files of a ZIP archive. A small archive can expand to gigabytes, so ProPR expands a file only when the import
 * reads it, and into at most the size that the archive states for it.
 */
export function unpackArchive(bytes: Uint8Array): SkillPackageFile[] {
  const sizes = new Map<string, number>()
  expand(bytes, (file) => {
    sizes.set(file.name, file.originalSize)
    return false
  })
  return [...sizes].map(([name, size]) => ({
    path: name.replaceAll('\\', '/'), size, read: () => Promise.resolve(expand(bytes, (file) => file.name === name)[name]!),
  }))
}

function expand(bytes: Uint8Array, filter: UnzipFileFilter): Unzipped {
  try {
    return unzipSync(bytes, { filter })
  } catch {
    throw new SkillPackageError('The ZIP file could not be read. Select a ZIP file without a password.')
  }
}

/** Reads a skill from the files of a folder or an archive that holds one skill. It reads no file outside the folder of the skill. */
export async function readSkill(files: SkillPackageFile[]): Promise<ImportedSkill> {
  const folder = skillFolder(files)
  const members = files
    .filter((file) => file.path.startsWith(folder) && !file.path.endsWith('/'))
    .map((file) => ({ ...file, path: file.path.slice(folder.length) }))
    .filter((file) => !isSystemFile(file.path))
  const skillFile = members.find((file) => file.path === SKILL_FILE)!
  if (skillFile.size > MAX_FILE_BYTES) throw new SkillPackageError(`${SKILL_FILE} is larger than 1 MB.`)
  const source = textOf(await skillFile.read())
  if (source === null) throw new SkillPackageError(`${SKILL_FILE} is not a text in UTF-8.`)

  const { fields, body } = splitSkillFile(source)
  const taken: AiDefinitionFileDraft[] = []
  const binary: string[] = []
  const large: string[] = []
  let total = 0
  for (const file of members.filter((entry) => entry.path !== SKILL_FILE)) {
    const text = file.size > MAX_FILE_BYTES ? null : textOf(await file.read())
    if (text !== null) {
      taken.push({ path: file.path, text })
      total += file.size
      if (total > MAX_FILES_BYTES) throw new SkillPackageError('The text files of the skill are together larger than 10 MB. Remove files and select the skill again.')
    } else if (file.size > MAX_FILE_BYTES) large.push(file.path)
    else binary.push(file.path)
  }

  const name = displayName(fields)
  const unused = Object.keys(fields).filter((field) => !KNOWN_FIELDS.includes(field)).concat(unusedMetadata(fields.metadata, name))
  return {
    content: { name, description: stringOf(fields.description).trim(), text: body, files: taken },
    notes: [
      binary.length > 0 ? `A skill can only have text files. These files were left out: ${binary.join(', ')}.` : '',
      large.length > 0 ? `A file of a skill can have at most 1 MB. These files were left out: ${large.join(', ')}.` : '',
      unused.length > 0 ? `ProPR has no use for these fields of ${SKILL_FILE} and left them out: ${unused.join(', ')}.` : '',
    ].filter(Boolean),
  }
}

/** Writes a skill as a ZIP archive with one folder. The editor also exports an unsaved draft, so the paths are checked here. */
export function packSkill(draft: Pick<AiDefinitionDraft, 'name' | 'description' | 'text' | 'files'>): { fileName: string; bytes: Uint8Array } {
  const pathError = filePathError(draft.files.map((file) => file.path))
  if (pathError) throw new SkillPackageError(pathError)

  const name = packageName(draft.name)
  // Other tools allow only lowercase letters, digits and hyphens in `name`, so the name with its spelling is in the metadata.
  const fields = { name, description: draft.description, metadata: { title: draft.name } }
  const skillFile = `---\n${stringify(fields, { lineWidth: 0 })}---\n\n${draft.text}`
  return {
    fileName: `${name}.zip`,
    bytes: zipSync(Object.fromEntries([
      [`${name}/${SKILL_FILE}`, strToU8(skillFile)],
      ...draft.files.map((file) => [`${name}/${file.path}`, strToU8(file.text)]),
    ]) as Record<string, Uint8Array>),
  }
}

/** The rules that ProPR also checks at the save. A path with ".." would leave the folder of the skill. */
function filePathError(paths: string[]): string | null {
  const isRelative = (path: string): boolean =>
    !/[\p{Cc}\\:]/u.test(path) && path.split('/').every((part) => part.trim() && part !== '.' && part !== '..')
  const invalid = paths.find((path) => !isRelative(path))
  if (invalid !== undefined) return `The file path "${invalid}" is not valid. Use a relative path with forward slashes.`
  const taken = new Set([SKILL_FILE.toLowerCase()])
  for (const path of paths) {
    if (taken.has(path.toLowerCase())) {
      return path.toLowerCase() === SKILL_FILE.toLowerCase()
        ? `The text of the skill is the file ${SKILL_FILE}. Remove the other file with this path.`
        : `The file path "${path}" is listed twice.`
    }

    taken.add(path.toLowerCase())
  }

  return null
}

/** The name of the folder: at most 64 lowercase letters, digits and hyphens, as the format requires. */
function packageName(name: string): string {
  const words = name.normalize('NFKD').replace(/\p{Mark}/gu, '').toLowerCase().match(/[a-z0-9]+/g)
  return words?.join('-').slice(0, 64).replace(/-$/, '') ?? 'skill'
}

// The folder of the skill is the one that holds SKILL.md. A skill can hold the folder of another skill as an example, so the
// SKILL.md nearest to the top counts.
function skillFolder(files: SkillPackageFile[]): string {
  const depth = (path: string): number => path.split('/').length
  const found = files.map((file) => file.path).filter((path) => path === SKILL_FILE || path.endsWith(`/${SKILL_FILE}`))
  if (found.length === 0) throw new SkillPackageError(`The selection has no file ${SKILL_FILE}. Select the folder of a skill, its ZIP file or its ${SKILL_FILE}.`)
  const top = Math.min(...found.map(depth))
  const nearest = found.filter((path) => depth(path) === top)
  if (nearest.length > 1) throw new SkillPackageError(`The selection holds ${nearest.length} skills. Import one skill at a time.`)
  return nearest[0]!.slice(0, -SKILL_FILE.length)
}

// Files that an operating system adds to a folder or an archive, and the data of a version control system.
function isSystemFile(path: string): boolean {
  return path.split('/').some((part) => ['__MACOSX', '.DS_Store', 'Thumbs.db', 'desktop.ini', '.git'].includes(part))
}

function splitSkillFile(source: string): { fields: Record<string, unknown>; body: string } {
  const match = /^---[ \t]*\r?\n([\s\S]*?)\r?\n---[ \t]*(?:\r?\n|$)/.exec(source)
  if (!match) return { fields: {}, body: source }
  let fields: unknown
  try {
    fields = parse(match[1]!)
  } catch (error) {
    const reason = error instanceof Error ? error.message.split('\n')[0] : ''
    throw new SkillPackageError(`The fields at the start of ${SKILL_FILE} are not valid YAML. ${reason}`.trim())
  }

  // The empty line after the fields separates them from the text. All other white space belongs to the text.
  return { fields: isRecord(fields) ? fields : {}, body: source.slice(match[0].length).replace(/^\r?\n/, '') }
}

// An export of ProPR keeps the spelling of the name in the metadata. It counts while it still belongs to the name of the skill.
function displayName(fields: Record<string, unknown>): string {
  const name = stringOf(fields.name).trim()
  const title = isRecord(fields.metadata) ? stringOf(fields.metadata.title).trim() : ''
  return title && packageName(title) === name ? title : name
}

// The import reads only the title of the metadata, and an export writes no other entry.
function unusedMetadata(metadata: unknown, name: string): string[] {
  if (!isRecord(metadata)) return metadata === undefined || metadata === null ? [] : ['metadata']
  return Object.keys(metadata).filter((key) => key !== 'title' || stringOf(metadata.title).trim() !== name).map((key) => `metadata.${key}`)
}

function textOf(bytes: Uint8Array): string | null {
  try {
    const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes)
    return text.includes('\0') ? null : text
  } catch {
    return null
  }
}

function stringOf(value: unknown): string {
  return typeof value === 'string' || typeof value === 'number' ? String(value) : ''
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}
