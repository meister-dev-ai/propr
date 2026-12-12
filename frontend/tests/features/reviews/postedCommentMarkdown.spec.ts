// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import {
  markdownFences,
  renderComment,
  renderMarkdownDocument,
  renderPostedComment,
  renderProprComment,
  resolveImageAddress,
  type RenderedComment,
} from '@/features/reviews/postedCommentMarkdown'

/** The HTML of the text parts of a rendered comment, in order. */
function textOf(rendered: RenderedComment): string[] {
  return rendered.parts.flatMap(part => (part.kind === 'html' ? [part.html.trim()] : []))
}

/** The kinds of the parts of a rendered comment, in order. */
function kindsOf(rendered: RenderedComment): string[] {
  return rendered.parts.map(part => part.kind)
}

function suggestionsOf(rendered: RenderedComment) {
  return rendered.parts.flatMap(part => (part.kind === 'suggestion' ? [part.suggestion] : []))
}

function elements(html: string): HTMLElement {
  const container = document.createElement('div')
  container.innerHTML = html
  return container
}

function images(html: string): HTMLImageElement[] {
  const container = document.createElement('div')
  container.innerHTML = html
  return [...container.querySelectorAll('img')]
}

const BADGE_LINE = '![Severity: Warning](https://img.shields.io/badge/Severity-Warning-64748b?style=flat-square) '
  + '![Risk: Medium](https://img.shields.io/badge/Risk-Medium-ca8a04?style=flat-square) '
  + '![Type: SQL injection](https://img.shields.io/badge/Type-SQL%20injection-64748b?style=flat-square)'

describe('resolveImageAddress', () => {
  const gitLab = { host: 'https://gitlab.example.com', project: 'https://gitlab.example.com/acme/shop' }
  const forgejo = { host: 'https://git.example.com/forgejo/' }

  it('keeps an absolute address', () => {
    expect(resolveImageAddress('https://cdn.example.com/a.png', forgejo)).toBe('https://cdn.example.com/a.png')
  })

  it('resolves a GitLab upload against the project and other root addresses against the host', () => {
    expect(resolveImageAddress('/uploads/abc/screen.png', gitLab)).toBe('https://gitlab.example.com/acme/shop/uploads/abc/screen.png')
    expect(resolveImageAddress('/attachments/7f1c', forgejo)).toBe('https://git.example.com/forgejo/attachments/7f1c')
    expect(resolveImageAddress('/uploads/abc/screen.png', forgejo)).toBe('https://git.example.com/forgejo/uploads/abc/screen.png')
  })

  it('resolves a relative address below the host and refuses a host that is no address', () => {
    expect(resolveImageAddress('images/a.png', forgejo)).toBe('https://git.example.com/forgejo/images/a.png')
    expect(resolveImageAddress('/attachments/7f1c', { host: 'not an address' })).toBeNull()
  })

  it('refuses a malformed address that has no host', () => {
    expect(resolveImageAddress('//[', forgejo)).toBeNull()
  })
})

describe('renderPostedComment', () => {
  it('loads every image lazily without a referrer and resolves an address without a host against the provider', () => {
    const html = renderPostedComment(
      '![Screen](/uploads/abc/screen.png) ![Logo](https://cdn.example.com/logo.png)',
      { images: { host: 'https://gitlab.example.com', project: 'https://gitlab.example.com/acme/shop' } },
    )

    const [upload, logo] = images(html)
    expect(upload!.getAttribute('src')).toBe('https://gitlab.example.com/acme/shop/uploads/abc/screen.png')
    expect(upload!.getAttribute('alt')).toBe('Screen')
    expect(logo!.getAttribute('src')).toBe('https://cdn.example.com/logo.png')
    for (const image of [upload!, logo!]) {
      expect(image.getAttribute('referrerpolicy')).toBe('no-referrer')
      expect(image.getAttribute('loading')).toBe('lazy')
    }
  })

  it('drops the address of a malformed image and keeps the other images of the comment', () => {
    const html = renderPostedComment('<img src="//[" alt="Broken"> ![Screen](/attachments/7f1c)', { images: { host: 'https://git.example.com' } })

    const [broken, screen] = images(html)
    expect(broken!.hasAttribute('src')).toBe(false)
    expect(broken!.getAttribute('alt')).toBe('Broken')
    expect(screen!.getAttribute('src')).toBe('https://git.example.com/attachments/7f1c')
  })

  it('removes a srcset and keeps an address without a host unchanged when no provider is known', () => {
    const [image] = images(renderPostedComment('<img src="/attachments/7f1c" srcset="/attachments/7f1c 2x" alt="Diagram">'))

    expect(image!.getAttribute('src')).toBe('/attachments/7f1c')
    expect(image!.hasAttribute('srcset')).toBe(false)
    expect(image!.getAttribute('referrerpolicy')).toBe('no-referrer')
  })
})

describe('renderProprComment', () => {
  it('takes the labels of the badge line and renders the rest of the comment', () => {
    const rendered = renderProprComment(`${BADGE_LINE}\nThe total can be negative.\n\nUse a guard.`)

    expect(rendered.badges).toEqual(['Severity: Warning', 'Risk: Medium', 'Type: SQL injection'])
    const [html] = textOf(rendered)
    expect(images(html!)).toHaveLength(0)
    expect(html).toContain('The total can be negative.')
    expect(html).toContain('<p>Use a guard.</p>')
  })

  it('reads a label with markdown escapes as written', () => {
    const rendered = renderProprComment('![Severity: Error](https://img.shields.io/badge/Severity-Error-dc2626) '
      + '![Type: SQL\\_injection](https://img.shields.io/badge/Type-SQL_injection-64748b)\n\nText.')

    expect(rendered.badges).toEqual(['Severity: Error', 'Type: SQL_injection'])
  })

  it('removes a badge line that forms a paragraph of its own', () => {
    const rendered = renderProprComment(`${BADGE_LINE}\n\nThe total can be negative.`)

    expect(rendered.badges).toHaveLength(3)
    expect(textOf(rendered)).toEqual(['<p>The total can be negative.</p>'])
  })

  it('keeps images that are no badge line in the text', () => {
    const other = renderProprComment('![Risk: Medium](https://img.shields.io/badge/Risk-Medium-ca8a04)\nNo severity first.')
    const foreign = renderProprComment('![Severity: Warning](https://example.com/badge.png)\nText.')

    expect(other.badges).toEqual([])
    expect(images(textOf(other)[0]!)).toHaveLength(1)
    expect(foreign.badges).toEqual([])
    expect(images(textOf(foreign)[0]!)).toHaveLength(1)
  })

  it('takes no badge line from the comment of a person', () => {
    const rendered = renderComment(`${BADGE_LINE}\nText.`)

    expect(rendered.badges).toEqual([])
    expect(images(textOf(rendered)[0]!)).toHaveLength(3)
  })
})

describe('renderProprComment with a suggested fix', () => {
  const START = '<!-- propr-suggested-fix:start -->'
  const END = '<!-- propr-suggested-fix:end -->'

  it('takes a fix that the provider can apply apart from the text', () => {
    const rendered = renderProprComment(`${BADGE_LINE}\nThe total can be negative.\n\n${START}\n\n\`\`\`suggestion\n  return Math.max(0, total)\n\`\`\`\n\n${END}`)

    expect(rendered.badges).toHaveLength(3)
    expect(kindsOf(rendered)).toEqual(['html', 'suggestion'])
    expect(suggestionsOf(rendered)).toEqual([{ code: '  return Math.max(0, total)', info: 'suggestion' }])
    expect(textOf(rendered)).toEqual(['<p>The total can be negative.</p>'])
  })

  it('takes a labelled fix with the language of its fence and keeps the GitLab range of a fence', () => {
    const labelled = renderProprComment(`Text.\n\n${START}\n\n**Suggested change**\n\n\`\`\`csharp\nvar total = 0;\nreturn total;\n\`\`\`\n\n${END}`)
    const gitLab = renderProprComment(`Text.\n\n${START}\n\n\`\`\`suggestion:-0+2\nreturn total\n\`\`\`\n\n${END}`)

    expect(suggestionsOf(labelled)).toEqual([{ code: 'var total = 0;\nreturn total;', info: 'csharp' }])
    expect(textOf(labelled).join('')).not.toContain('Suggested change')
    expect(suggestionsOf(gitLab)[0]?.info).toBe('suggestion:-0+2')
  })

  it('reads an empty fence as the deletion of the selected lines', () => {
    const rendered = renderProprComment(`Remove the duplicate.\n\n${START}\n\n\`\`\`suggestion\n\n\`\`\`\n\n${END}`)

    expect(suggestionsOf(rendered)).toEqual([{ code: '', info: 'suggestion' }])
  })

  it('renders the text after the fix as a part of its own', () => {
    const rendered = renderProprComment(`Before.\n\n${START}\n\n\`\`\`suggestion\nreturn 1\n\`\`\`\n\n${END}\n\n*After.*`)

    expect(kindsOf(rendered)).toEqual(['html', 'suggestion', 'html'])
    expect(textOf(rendered)).toEqual(['<p>Before.</p>', '<p><em>After.</em></p>'])
  })

  it('keeps markers inside a code block and a fix without its end marker in the language of the file as text', () => {
    const quoted = renderProprComment(`\`\`\`\n${START}\nreturn 1\n${END}\n\`\`\``)
    const unfinished = renderProprComment(`Text.\n\n${START}\n\n\`\`\`csharp\nreturn 1;\n\`\`\``)

    expect(suggestionsOf(quoted)).toEqual([])
    expect(textOf(quoted).join('')).toContain('propr-suggested-fix:start')
    expect(suggestionsOf(unfinished)).toEqual([])
    expect(textOf(unfinished).join('')).toContain('return 1;')
  })

  it('keeps an incomplete fix whose fence is named suggestion as a code block of the comment', () => {
    const unfinished = renderProprComment(`Text.\n\n${START}\n\n\`\`\`suggestion\nreturn 1\n\`\`\``)

    expect(suggestionsOf(unfinished)).toEqual([])
    expect(elements(textOf(unfinished).join('')).querySelector('pre code')?.textContent).toBe('return 1\n')
  })

  it('takes a fence named suggestion again after the end marker that follows an incomplete fix', () => {
    const rendered = renderProprComment(`${START}\n\nNot a label.\n\n\`\`\`suggestion\nreturn 1\n\`\`\`\n\n${END}\n\n\`\`\`suggestion\nreturn 2\n\`\`\``)

    expect(suggestionsOf(rendered)).toEqual([{ code: 'return 2', info: 'suggestion' }])
    expect(elements(textOf(rendered).join('')).querySelector('pre code')?.textContent).toBe('return 1\n')
  })

  it('reads the markers of ProPR only in a comment of ProPR', () => {
    const rendered = renderComment(`Text.\n\n${START}\n\n\`\`\`csharp\nreturn 1;\n\`\`\`\n\n${END}`)

    expect(suggestionsOf(rendered)).toEqual([])
    expect(textOf(rendered).join('')).toContain('return 1;')
  })
})

describe('renderComment with suggestion fences of the providers', () => {
  it('takes a fence named suggestion, as GitHub and Forgejo write it, apart from the text', () => {
    const rendered = renderComment('Guard the total.\n\n```suggestion\nif (total < 0) {\n    return 0\n}\n```\n\nThanks.')

    expect(kindsOf(rendered)).toEqual(['html', 'suggestion', 'html'])
    expect(suggestionsOf(rendered)).toEqual([{ code: 'if (total < 0) {\n    return 0\n}', info: 'suggestion' }])
    expect(textOf(rendered)).toEqual(['<p>Guard the total.</p>', '<p>Thanks.</p>'])
  })

  it('takes a fence with tildes, a longer fence and the GitLab range, whatever the case of its name', () => {
    const tildes = renderComment('~~~suggestion\nreturn 1\n~~~')
    const longer = renderComment('````Suggestion\n```\ninner\n```\n````')
    const gitLab = renderComment('```suggestion:-1+2\nreturn total\n```')

    expect(suggestionsOf(tildes)).toEqual([{ code: 'return 1', info: 'suggestion' }])
    expect(suggestionsOf(longer)).toEqual([{ code: '```\ninner\n```', info: 'Suggestion' }])
    expect(suggestionsOf(gitLab)).toEqual([{ code: 'return total', info: 'suggestion:-1+2' }])
  })

  it('takes several suggested changes in their order between the text', () => {
    const rendered = renderComment('First:\n\n```suggestion\nconst a = 1\n```\n\nSecond:\n\n```suggestion\nconst b = 2\n```')

    expect(kindsOf(rendered)).toEqual(['html', 'suggestion', 'html', 'suggestion'])
    expect(suggestionsOf(rendered).map(suggestion => suggestion.code)).toEqual(['const a = 1', 'const b = 2'])
  })

  it('keeps an unclosed fence as a code block of the comment, with the text after it', () => {
    const rendered = renderComment('Try this:\n\n```suggestion\nreturn 1\n\nAnd tell me.')

    expect(suggestionsOf(rendered)).toEqual([])
    const code = elements(textOf(rendered).join('')).querySelector('pre code')
    expect(code?.textContent).toBe('return 1\n\nAnd tell me.')
  })

  it('keeps a fence whose closing line holds more text, or fewer backticks than its opening line, open', () => {
    const trailing = renderComment('```suggestion\nreturn 1\n``` not a fence\n')
    const shorter = renderComment('````suggestion\nreturn 1\n```\n')

    expect(suggestionsOf(trailing)).toEqual([])
    expect(suggestionsOf(shorter)).toEqual([])
  })

  it('keeps a fence named suggestion inside a quote, a list or another code block as text', () => {
    const quoted = renderComment('> ```suggestion\n> return 1\n> ```')
    const listed = renderComment('- item\n\n  ```suggestion\n  return 1\n  ```')
    const nested = renderComment('````\n```suggestion\nreturn 1\n```\n````')

    expect(suggestionsOf(quoted)).toEqual([])
    expect(suggestionsOf(listed)).toEqual([])
    expect(suggestionsOf(nested)).toEqual([])
    expect(elements(textOf(quoted).join('')).querySelector('blockquote pre code')?.textContent).toBe('return 1\n')
    expect(elements(textOf(listed).join('')).querySelector('li pre code')?.textContent).toBe('return 1\n')
    expect(elements(textOf(nested).join('')).querySelector('pre code')?.textContent).toBe('```suggestion\nreturn 1\n```\n')
  })

  it('takes a fence named suggestion at the top level after a closed code block in a quote', () => {
    const rendered = renderComment('> ```ts\n> const a = 1\n> ```\n\n```suggestion\nreturn 1\n```')

    expect(suggestionsOf(rendered)).toEqual([{ code: 'return 1', info: 'suggestion' }])
  })

  it('keeps a fence with another name, such as a language, as a code block', () => {
    const rendered = renderComment('```suggestions\nreturn 1\n```\n\n```ts\nreturn 2\n```')

    expect(suggestionsOf(rendered)).toEqual([])
    expect(elements(textOf(rendered).join('')).querySelectorAll('pre')).toHaveLength(2)
  })

  it('sanitizes the text around a suggested change', () => {
    const rendered = renderComment('<img src="x" onerror="alert(1)">\n\n```suggestion\nreturn 1\n```\n\n<script>alert(2)</script>After.')

    const html = textOf(rendered).join('')
    expect(html).not.toContain('onerror')
    expect(html).not.toContain('<script')
    expect(suggestionsOf(rendered)).toHaveLength(1)
  })
})

describe('renderMarkdownDocument', () => {
  it('renders a line break inside a paragraph as a space and opens links in a new tab', () => {
    const container = elements(renderMarkdownDocument('First line\nsecond line.\n\nSee [the guide](https://example.com/guide).'))

    expect(container.querySelector('br')).toBeNull()
    expect(container.querySelector('p')?.textContent).toBe('First line\nsecond line.')
    const link = container.querySelector('a')!
    expect(link.getAttribute('target')).toBe('_blank')
    expect(link.getAttribute('rel')).toContain('noopener')
  })

  it('resolves relative links and images with the given function and keeps absolute addresses and fragments', () => {
    const resolve = (address: string, kind: 'link' | 'image') => (address.startsWith('missing')
      ? null
      : `https://git.example.com/acme/shop/${kind === 'image' ? 'raw' : 'src'}/${address}`)
    const container = elements(renderMarkdownDocument(
      '[Setup](setup.md) [Top](#top) [Site](https://example.com) [Gone](missing.md)\n\n![Logo](images/logo.png) ![None](missing.png)',
      { relativeAddress: resolve },
    ))

    const links = [...container.querySelectorAll('a')]
    expect(links.map(link => link.getAttribute('href'))).toEqual([
      'https://git.example.com/acme/shop/src/setup.md',
      '#user-content-top',
      'https://example.com',
      null,
    ])
    expect(links[3]!.textContent).toBe('Gone')
    const [logo, none] = images(container.innerHTML)
    expect(logo!.getAttribute('src')).toBe('https://git.example.com/acme/shop/raw/images/logo.png')
    expect(logo!.getAttribute('referrerpolicy')).toBe('no-referrer')
    expect(none!.hasAttribute('src')).toBe(false)
    expect(none!.getAttribute('alt')).toBe('None')
  })

  it('keeps network-path links and images, which name a host of their own, without asking the resolver', () => {
    const asked: string[] = []
    const container = elements(renderMarkdownDocument('[Site](//example.com/docs)\n\n![Logo](//cdn.example.com/logo.png)', {
      relativeAddress: (address) => {
        asked.push(address)
        return null
      },
    }))

    expect(container.querySelector('a')!.getAttribute('href')).toBe('//example.com/docs')
    expect(container.querySelector('a')!.getAttribute('target')).toBe('_blank')
    expect(container.querySelector('img')!.getAttribute('src')).toBe('//cdn.example.com/logo.png')
    expect(asked).toEqual([])
  })

  it('gives the headings the ids of GitHub, so the fragment links of a table of contents find them', () => {
    const container = elements(renderMarkdownDocument(
      '- [Setup](#setup)\n- [Again](#setup-1)\n\n# Setup\n\n## Setup\n\n## The `main` branch\n\n### Café & Bar: 2.0!',
    ))

    expect([...container.querySelectorAll('h1, h2, h3')].map(heading => heading.id)).toEqual([
      'user-content-setup',
      'user-content-setup-1',
      'user-content-the-main-branch',
      'user-content-café--bar-20',
    ])
    expect([...container.querySelectorAll('a')].map(link => link.getAttribute('href'))).toEqual(['#user-content-setup', '#user-content-setup-1'])
  })

  it('removes scripts, event handlers, styles and classes from the document', () => {
    const container = elements(renderMarkdownDocument('<div class="v-overlay" style="position:fixed" onclick="x()">Box</div>\n\n<script>alert(1)</script>'))

    const box = container.querySelector('div')!
    expect(box.hasAttribute('class')).toBe(false)
    expect(box.hasAttribute('style')).toBe(false)
    expect(box.hasAttribute('onclick')).toBe(false)
    expect(container.querySelector('script')).toBeNull()
  })
})

describe('markdownFences', () => {
  it('reads a fence in a quote or a list item as closed when its container holds the closing fence', () => {
    expect(markdownFences('> ```\n> quoted\n> ```\n\nText.').map(fence => [fence.topLevel, fence.closed])).toEqual([[false, true]])
    expect(markdownFences('- item\n\n  ```\n  code\n  ```\n').map(fence => [fence.topLevel, fence.closed])).toEqual([[false, true]])
  })

  it('reads a fence as open when its container or the source ends before a closing fence', () => {
    expect(markdownFences('> ```\n> quoted\n\nText.').map(fence => fence.closed)).toEqual([false])
    expect(markdownFences('Text.\n\n```sh\nnpm test').map(fence => [fence.line, fence.markup, fence.info, fence.closed])).toEqual([[2, '```', 'sh', false]])
    expect(markdownFences('```\ncode\n``` not a fence').map(fence => fence.closed)).toEqual([false])
  })

  it('reads a closed fence at the end of the source with and without a final line break', () => {
    expect(markdownFences('~~~~\ncode\n~~~~').map(fence => [fence.markup, fence.closed])).toEqual([['~~~~', true]])
    expect(markdownFences('```\n\n```\n').map(fence => fence.closed)).toEqual([true])
  })
})
