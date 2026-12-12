// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { compareRenderedMarkdown, holdsWholeFile, isMarkdownPath, markdownParts } from '@/features/reviews/markdownDiff'
import { renderMarkdownDocument } from '@/features/reviews/postedCommentMarkdown'
import { diffHunks } from '@/features/reviews/unifiedDiff'

/** Compares the rendered Markdown of two sources and returns the result as elements. */
function compare(before: string, after: string): { root: HTMLElement, changed: boolean } {
  const comparison = compareRenderedMarkdown(renderMarkdownDocument(before), renderMarkdownDocument(after))
  const root = document.createElement('div')
  root.innerHTML = comparison.html
  return { root, changed: comparison.changed }
}

function texts(root: ParentNode, selector: string): string[] {
  return [...root.querySelectorAll(selector)].map(element => element.textContent ?? '')
}

describe('isMarkdownPath', () => {
  it('recognizes the extensions of Markdown files in any case', () => {
    expect(['README.md', 'docs/Guide.MD', 'notes.markdown', 'a/b.mdown', 'c.mkd', 'd.mkdn', 'e.mdwn'].map(isMarkdownPath)).toEqual([
      true, true, true, true, true, true, true,
    ])
  })

  it('rejects other files and a name that is only an extension', () => {
    expect(['src/md.ts', 'README', '.md', 'docs/md/file.txt', null].map(isMarkdownPath)).toEqual([false, false, false, false, false])
  })
})

describe('markdownParts', () => {
  const DIFF = '--- a/README.md\n+++ b/README.md\n@@ -3,3 +3,4 @@\n Intro.\n-Old.\n+New.\n+More.\n End.\n@@ -40,2 +41,1 @@\n Last.\n-Gone.'

  it('takes the source of each hunk before and after the change with its lines', () => {
    expect(markdownParts(diffHunks(DIFF))).toEqual([
      { before: 'Intro.\nOld.\nEnd.', after: 'Intro.\nNew.\nMore.\nEnd.', newLines: { first: 3, last: 6 }, oldLines: { first: 3, last: 5 } },
      { before: 'Last.\nGone.', after: 'Last.', newLines: { first: 41, last: 41 }, oldLines: { first: 40, last: 41 } },
    ])
  })

  it('starts a side with an opening fence when the part begins inside a code block whose closing fence it holds', () => {
    const appended = '--- a/README.md\n+++ b/README.md\n@@ -8,3 +8,7 @@\n npm install\n npm test\n ```\n+\n+## Discount codes\n+\n+A cart accepts one code.'
    const [part] = markdownParts(diffHunks(appended))

    expect(part!.before).toBe('```\nnpm install\nnpm test\n```')
    expect(part!.after).toBe('```\nnpm install\nnpm test\n```\n\n## Discount codes\n\nA cart accepts one code.')
    expect(part!.newLines).toEqual({ first: 8, last: 14 })
    const { root } = compare(part!.before, part!.after)
    expect(root.querySelector('pre')!.classList.contains('md-diff-unchanged')).toBe(true)
    expect(root.querySelector('pre code')!.textContent).toBe('npm install\nnpm test\n')
    expect(root.querySelector('h2 ins.md-diff-added')?.textContent).toBe('Discount codes')
  })

  it('renders the changed code as code when the hunk holds the opening fence of a block and not its closing fence', () => {
    const nearStart = '--- a/docs/setup.md\n+++ b/docs/setup.md\n@@ -20,7 +20,7 @@\n Install the tools:\n \n ```\n-npm install --global cli\n+npm install --global @acme/cli\n cli init\n cli check\n cli build'
    const [part] = markdownParts(diffHunks(nearStart))

    expect(part!.after).toBe('Install the tools:\n\n```\nnpm install --global @acme/cli\ncli init\ncli check\ncli build')
    const { root, changed } = compare(part!.before, part!.after)
    expect(changed).toBe(true)
    expect(root.querySelector('p')!.textContent).toBe('Install the tools:')
    const code = root.querySelector('pre code')!
    expect(texts(code, 'ins.md-diff-added')).toEqual(['@acme/'])
    expect(code.textContent).toContain('cli init\ncli check\ncli build')
    expect(root.querySelector('h1, h2, ul, ol')).toBeNull()
  })

  it('keeps a fence with an info string as an opening fence, also after a line of text', () => {
    const tagged = '--- a/README.md\n+++ b/README.md\n@@ -4,5 +4,5 @@\n Run:\n ```sh\n-npm test\n+npm run test\n npm run lint\n npm run build'
    const [part] = markdownParts(diffHunks(tagged))

    expect(part!.after).toBe('Run:\n```sh\nnpm run test\nnpm run lint\nnpm run build')
  })

  it('starts a side with an opening fence when the hunk changes a code block near its end and ends with its closing fence', () => {
    const nearEnd = '--- a/docs/setup.md\n+++ b/docs/setup.md\n@@ -25,5 +25,5 @@\n cli sitemap\n cli serve\n-cli publish\n+cli publish --dry-run\n cli status\n ```'
    const [part] = markdownParts(diffHunks(nearEnd))

    expect(part!.after).toBe('```\ncli sitemap\ncli serve\ncli publish --dry-run\ncli status\n```')
    const { root } = compare(part!.before, part!.after)
    expect(texts(root, 'pre code ins.md-diff-added').join('')).toContain('--dry-run')
    expect(root.querySelector('p')).toBeNull()
  })

  it('reads a closed code block in a quote as closed and keeps the leading opening fence of the hunk', () => {
    const quoted = '--- a/README.md\n+++ b/README.md\n@@ -6,7 +6,7 @@\n ```\n-const a = 1\n+const a = 2\n ```\n \n > ```\n > quoted\n > ```'
    const [part] = markdownParts(diffHunks(quoted))

    expect(part!.after).toBe('```\nconst a = 2\n```\n\n> ```\n> quoted\n> ```')
    const { root } = compare(part!.before, part!.after)
    expect(texts(root.querySelector('pre')!, 'ins.md-diff-added')).toEqual(['2'])
    expect(root.querySelector('blockquote pre code')?.textContent).toBe('quoted\n')
  })

  it('keeps a code block that the hunk holds from its opening fence', () => {
    const changed = '--- a/README.md\n+++ b/README.md\n@@ -5,4 +5,4 @@\n ```sh\n-npm test\n+npm run test\n ```\n '
    const [part] = markdownParts(diffHunks(changed))

    expect(part!.after).toBe('```sh\nnpm run test\n```\n')
  })

  it('holds the whole file only for the diff of an added or a deleted file', () => {
    expect(holdsWholeFile(diffHunks(DIFF))).toBe(false)
    expect(holdsWholeFile(diffHunks('--- /dev/null\n+++ b/NEW.md\n@@ -0,0 +1,2 @@\n+# New\n+Text.'))).toBe(true)
    expect(holdsWholeFile(diffHunks('--- a/OLD.md\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-# Old\n-Text.'))).toBe(true)
    expect(holdsWholeFile([])).toBe(false)
  })
})

describe('compareRenderedMarkdown', () => {
  it('marks added, removed and changed words in a paragraph', () => {
    const { root, changed } = compare('The quick brown fox jumps.', 'The quick red fox jumps high.')

    expect(changed).toBe(true)
    expect(root.querySelectorAll('p')).toHaveLength(1)
    expect(texts(root, 'del.md-diff-removed')).toEqual(['brown'])
    expect(texts(root, 'ins.md-diff-added').map(text => text.trim())).toEqual(['red', 'high'])
    expect(root.querySelector('p')!.textContent).toContain('The quick')
  })

  it('marks an added and a removed paragraph as a whole and marks the unchanged blocks', () => {
    const { root } = compare('# Title\n\nFirst.\n\nGone.', '# Title\n\nAdded.\n\nFirst.')

    expect(texts(root, '.md-diff-unchanged')).toEqual(['Title', 'First.'])
    expect(root.querySelector('h1')!.classList.contains('md-diff-unchanged')).toBe(true)
    expect(texts(root, 'p > ins.md-diff-added')).toEqual(['Added.'])
    expect(texts(root, 'p > del.md-diff-removed')).toEqual(['Gone.'])
    expect(texts(root, 'p')).toEqual(['Added.', 'First.', 'Gone.'])
  })

  it('marks a block that changes its kind as removed and added', () => {
    const { root } = compare('Plain text.', '## Plain text.')

    expect(root.querySelector('p del.md-diff-removed')?.textContent).toBe('Plain text.')
    expect(root.querySelector('h2 ins.md-diff-added')?.textContent).toBe('Plain text.')
  })

  it('compares a list item by item and marks an added item', () => {
    const { root } = compare('- apples\n- pears\n- plums', '- apples\n- green pears\n- plums\n- figs')

    const items = root.querySelectorAll('ul > li')
    expect(items).toHaveLength(4)
    expect(texts(items[1]!, 'ins.md-diff-added').map(text => text.trim())).toEqual(['green'])
    expect(items[3]!.querySelector('ins.md-diff-added')?.textContent).toBe('figs')
    expect(root.querySelectorAll('ul')).toHaveLength(1)
  })

  it('marks the changed words inside a code block and keeps its white space', () => {
    const { root } = compare('```ts\nconst limit = 10\nreturn limit\n```', '```ts\nconst limit = 20\nreturn limit\n```')

    const code = root.querySelector('pre code')!
    // The removed word stands before the added word.
    expect(code.textContent).toBe('const limit = 1020\nreturn limit\n')
    expect(texts(code, 'del.md-diff-removed')).toEqual(['10'])
    expect(texts(code, 'ins.md-diff-added')).toEqual(['20'])
  })

  it('compares a table cell by cell and pairs a changed row by its first cell after an inserted row', () => {
    const before = '| Plan | Price |\n| --- | --- |\n| Basic | 5 |\n| Pro | 10 |'
    const after = '| Plan | Price |\n| --- | --- |\n| Basic | 5 |\n| Team | 8 |\n| Pro | 12 |'
    const { root } = compare(before, after)

    const rows = [...root.querySelectorAll('tbody tr')]
    expect(rows.map(row => row.querySelector('td')!.textContent)).toEqual(['Basic', 'Team', 'Pro'])
    expect(rows[1]!.querySelectorAll('ins.md-diff-added')).toHaveLength(2)
    expect(texts(rows[2]!, 'del.md-diff-removed')).toEqual(['10'])
    expect(texts(rows[2]!, 'ins.md-diff-added')).toEqual(['12'])
    expect(root.querySelector('thead')!.querySelector('ins, del')).toBeNull()
  })

  it('marks a word that becomes bold and keeps the text around it unchanged', () => {
    const { root } = compare('Read the guide first.', 'Read the **guide** first.')

    expect(root.querySelector('strong ins.md-diff-added')?.textContent).toBe('guide')
    expect(texts(root, 'del.md-diff-removed')).toEqual(['guide'])
    expect(root.querySelector('p')!.textContent).toMatch(/^Read the /)
  })

  it('marks an added image with the class of the mark', () => {
    const { root } = compare('Logo:', 'Logo: ![Logo](https://example.com/logo.png)')

    expect(root.querySelector('img')!.classList.contains('md-diff-added')).toBe(true)
  })

  it('keeps an unchanged relative image unchanged and resolves each address at the commit of its side', () => {
    const keep = { relativeAddress: (address: string) => address }
    const before = renderMarkdownDocument('![Flow](flow.png)\n\n[Old guide](old.md)\n\n![Gone](gone.png)', keep)
    const after = renderMarkdownDocument('![Flow](flow.png)\n\n[New guide](new.md)', keep)
    const resolve = (side: 'old' | 'new', address: string) => (address === 'missing.md' ? null : `https://git.example.com/${side}/${address}`)

    const root = document.createElement('div')
    root.innerHTML = compareRenderedMarkdown(before, after, resolve).html

    const flow = root.querySelector('img[alt="Flow"]')!
    expect(flow.closest('.md-diff-unchanged')).not.toBeNull()
    expect(flow.getAttribute('src')).toBe('https://git.example.com/new/flow.png')
    expect(root.querySelector('img[alt="Gone"]')!.getAttribute('src')).toBe('https://git.example.com/old/gone.png')
    const links = [...root.querySelectorAll('a')]
    expect(links.map(link => [link.textContent, link.getAttribute('href')])).toEqual([
      ['Old guide', 'https://git.example.com/old/old.md'],
      ['New guide', 'https://git.example.com/new/new.md'],
    ])
  })

  it('marks a change of the indentation inside a code block and counts it as a change', () => {
    const { root, changed } = compare('```\nif (ready) {\n  start()\n}\n```', '```\nif (ready) {\n    start()\n}\n```')

    expect(changed).toBe(true)
    const code = root.querySelector('pre code')!
    expect(code.textContent).toBe('if (ready) {\n      start()\n}\n')
    expect(texts(code, 'del.md-diff-removed')).toEqual(['  '])
    expect(texts(code, 'ins.md-diff-added')).toEqual(['    '])
  })

  it('marks a blank line added to a code block', () => {
    const { changed, root } = compare('```\nfirst()\nsecond()\n```', '```\nfirst()\n\nsecond()\n```')

    expect(changed).toBe(true)
    expect(texts(root, 'pre code ins.md-diff-added')).toEqual(['\n'])
  })

  it('keeps the ids of the headings of the new side, so a table of contents of a part finds its headings', () => {
    const before = renderMarkdownDocument('- [Usage](#usage)\n\n## Usage\n\nRun it.\n\n## Old notes\n\nGone.')
    const after = renderMarkdownDocument('- [Usage](#usage)\n- [Limits](#limits)\n\n## Usage\n\nRun it twice.\n\n## Limits\n\nTen runs.')
    const root = document.createElement('div')
    root.innerHTML = compareRenderedMarkdown(before, after).html

    expect([...root.querySelectorAll('[id]')].map(element => element.id)).toEqual(['user-content-usage', 'user-content-limits'])
    expect(root.querySelector('a[href="#user-content-limits"]')).not.toBeNull()
  })

  it('reports no change when both sides render the same, such as after a change of line breaks', () => {
    const { changed } = compare('One line\nand another.', 'One line and\nanother.')

    expect(changed).toBe(false)
  })
})
