// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { strFromU8, strToU8, unzipSync, zipSync } from 'fflate'
import { describe, expect, it, vi } from 'vitest'
import { packSkill, readSkill, SkillPackageError, unpackArchive, type SkillPackageFile } from '@/features/chat/definitions/skillPackage'

function file(path: string, content: string | Uint8Array): SkillPackageFile {
  const bytes = typeof content === 'string' ? strToU8(content) : content
  return { path, size: bytes.length, read: vi.fn(() => Promise.resolve(bytes)) }
}

const SOURCE = '---\nname: release-notes\ndescription: >\n  Writes release notes:\n  one line each.\n---\n\n# Release notes\n\nFollow template.md.\n'

describe('readSkill', () => {
  it('reads the fields, the text and the files of the folder', async () => {
    const { content, notes } = await readSkill([
      file('release-notes/template.md', '- Title'),
      file('release-notes/SKILL.md', SOURCE),
      file('release-notes/scripts/collect.sh', '#!/bin/sh\r\n'),
    ])
    expect(content).toEqual({
      name: 'release-notes',
      description: 'Writes release notes: one line each.',
      text: '# Release notes\n\nFollow template.md.\n',
      files: [{ path: 'template.md', text: '- Title' }, { path: 'scripts/collect.sh', text: '#!/bin/sh\r\n' }],
    })
    expect(notes).toEqual([])
  })

  it('names the files and fields that it leaves out', async () => {
    const { content, notes } = await readSkill([
      file('SKILL.md', '---\nname: a\ndescription: b\nlicense: MIT\nallowed-tools: Bash\nmetadata:\n  title: Other\n  author: Alice\n---\nText'),
      file('logo.png', new Uint8Array([0x89, 0x50, 0, 1])),
      file('data.csv', 'x'.repeat(1_000_001)),
      file('.DS_Store', 'x'),
    ])
    expect(content.files).toEqual([])
    expect(notes).toEqual([
      'A skill can only have text files. These files were left out: logo.png.',
      'A file of a skill can have at most 1 MB. These files were left out: data.csv.',
      'ProPR has no use for these fields of SKILL.md and left them out: license, allowed-tools, metadata.title, metadata.author.',
    ])
  })

  it('takes the skill nearest to the top and reads nothing outside its folder', async () => {
    const outside = file('repository/README.md', 'Other')
    const { content } = await readSkill([outside, file('repository/skill/SKILL.md', SOURCE), file('repository/skill/examples/one/SKILL.md', 'Example')])
    expect(content.files).toEqual([{ path: 'examples/one/SKILL.md', text: 'Example' }])
    expect(outside.read).not.toHaveBeenCalled()
  })

  it('takes a file without fields as the text', async () => {
    const { content } = await readSkill([file('SKILL.md', '# Only a text\n')])
    expect(content).toEqual({ name: '', description: '', text: '# Only a text\n', files: [] })
  })

  it('reads Windows line ends and a byte order mark', async () => {
    const { content } = await readSkill([file('SKILL.md', `﻿${SOURCE.replaceAll('\n', '\r\n')}`)])
    expect(content).toMatchObject({ name: 'release-notes', text: '# Release notes\r\n\r\nFollow template.md.\r\n' })
  })

  it.each([
    ['no SKILL.md', [file('README.md', 'x')], /has no file SKILL\.md/],
    ['several skills', [file('a/SKILL.md', SOURCE), file('b/SKILL.md', SOURCE)], /holds 2 skills/],
    ['invalid YAML', [file('SKILL.md', '---\nname: "a\n---\nText')], /not valid YAML/],
    ['a binary SKILL.md', [file('SKILL.md', new Uint8Array([0xff, 0xfe, 0]))], /not a text in UTF-8/],
    ['a large SKILL.md', [file('SKILL.md', 'x'.repeat(1_000_001))], /larger than 1 MB/],
    ['more text than a skill can hold', [file('SKILL.md', SOURCE), ...Array.from({ length: 11 }, (_, index) => file(`${index}.txt`, 'x'.repeat(1_000_000)))], /together larger than 10 MB/],
  ])('refuses a selection with %s', async (_, files, message) => {
    await expect(readSkill(files)).rejects.toThrow(message)
  })
})

describe('packSkill', () => {
  const skill = {
    name: 'Änderungen: "Release" notes', description: 'Writes: notes\n# with a second line', text: '\n    indented code\n\nFollow docs/template.md.\n---\nEnd\n\n',
    files: [{ path: 'docs/template.md', text: '- Titel für #1' }],
  }

  it('writes a folder that the import reads back without a loss', async () => {
    const { fileName, bytes } = packSkill(skill)
    expect(fileName).toBe('anderungen-release-notes.zip')
    const entries = unzipSync(bytes)
    expect(Object.keys(entries).sort()).toEqual(['anderungen-release-notes/SKILL.md', 'anderungen-release-notes/docs/template.md'])
    expect(strFromU8(entries['anderungen-release-notes/SKILL.md']!)).toMatch(/^---\nname: anderungen-release-notes\n/)
    expect(await readSkill(unpackArchive(bytes))).toEqual({ content: skill, notes: [] })
  })

  it.each([
    ['../../outside.txt', /not valid/],
    ['/etc/hosts', /not valid/],
    ['docs\\template.md', /not valid/],
    ['C:/template.md', /not valid/],
    ['docs//template.md', /not valid/],
    ['skill.md', /text of the skill is the file SKILL\.md/],
    ['Docs/template.md', /listed twice/],
  ])('refuses a draft with the file path %s', (path, message) => {
    expect(() => packSkill({ ...skill, files: [...skill.files, { path, text: 'x' }] })).toThrow(message)
  })

  it('gives the name in the fields precedence over a title that no longer belongs to it', async () => {
    const source = '---\nname: renamed\ndescription: b\nmetadata:\n  title: Release notes\n---\nText'
    expect((await readSkill([file('SKILL.md', source)])).content.name).toBe('renamed')
  })

  it('names the folder of a name without a Latin letter "skill"', () => {
    expect(packSkill({ ...skill, name: '変更' }).fileName).toBe('skill.zip')
  })
})

describe('unpackArchive', () => {
  it('reads the paths of an archive with backslashes', () => {
    expect(unpackArchive(zipSync({ 'a\\SKILL.md': strToU8(SOURCE) })).map((entry) => entry.path)).toEqual(['a/SKILL.md'])
  })

  it('expands only the files that the import reads', async () => {
    const archive = zipSync({ 'a/SKILL.md': strToU8(SOURCE), 'a/large.txt': new Uint8Array(1_000_001), 'b/other.txt': strToU8('x') })
    const files = unpackArchive(archive)
    const reads = files.map((entry) => vi.spyOn(entry, 'read'))
    expect(files.map((entry) => entry.size)).toEqual([SOURCE.length, 1_000_001, 1])
    expect((await readSkill(files)).notes).toEqual(['A file of a skill can have at most 1 MB. These files were left out: large.txt.'])
    expect(reads.map((read) => read.mock.calls.length)).toEqual([1, 0, 0])
  })

  it('explains that a file is no ZIP archive', () => {
    expect(() => unpackArchive(strToU8('no archive'))).toThrow(SkillPackageError)
  })
})
