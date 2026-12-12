// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { describe, expect, it, vi } from 'vitest'
import { renderChatMarkdown } from '@/features/chat/chatMarkdown'

function rendered(text: string): HTMLElement {
  const element = document.createElement('div')
  element.innerHTML = renderChatMarkdown(text)
  return element
}

describe('renderChatMarkdown', () => {
  it('shows an image as a link, so the browser loads nothing from its address', () => {
    const element = rendered('![Diagram](https://images.example.com/a.png?data=secret)')
    expect(element.querySelector('img')).toBeNull()
    expect(element.querySelector('a')?.getAttribute('href')).toBe('https://images.example.com/a.png?data=secret')
    expect(element.textContent?.trim()).toBe('Diagram')
  })

  it('keeps the address of a link around an image', () => {
    const links = rendered('[![build](https://ci.example.com/badge.svg)](https://ci.example.com/run)').querySelectorAll('a')
    expect([...links].map(link => [link.getAttribute('href'), link.textContent])).toEqual([['https://ci.example.com/run', 'build']])
  })

  it.each([
    '<img src="https://images.example.com/a.png">',
    '<a href="https://example.com" onclick="steal()">x</a>',
    '<style>body { background: url(https://images.example.com/a.png) }</style>',
  ])('shows HTML of the answer as text: %s', (html) => {
    const element = rendered(html)
    expect(element.querySelector('img, style, [onclick]')).toBeNull()
    expect(element.textContent).toContain('<')
  })

  it.each(['javascript:alert(1)', 'data:text/html,x', '/api/admin/users', 'https:/api/admin/users', 'https:api/admin/users', 'https:///api/admin/users', 'vscode://file/x'])('gives no address to a link to %s', (address) => {
    expect(rendered(`[open](${address})`).querySelector('a[href]')).toBeNull()
  })

  it('opens a link in a new tab without a reference to this page', () => {
    const link = rendered('[ProPR](https://example.com/pr/1)').querySelector('a')!
    expect(link.getAttribute('target')).toBe('_blank')
    expect(link.getAttribute('rel')).toContain('noopener')
  })

  it('escapes the code of a block and colours it when the grammar is there', async () => {
    const block = '```ts\nconst html = "<b>"\n```'
    expect(rendered(block).querySelector('pre code')?.textContent).toBe('const html = "<b>"\n')
    await vi.waitFor(() => expect(rendered(block).querySelector('pre code.hljs span')).not.toBeNull())
    expect(rendered(block).querySelector('pre code')?.textContent).toBe('const html = "<b>"\n')
    expect(rendered(block).querySelector('b')).toBeNull()
  })
})
