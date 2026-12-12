// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import DOMPurify from 'dompurify'
import type { HLJSApi } from 'highlight.js'
import MarkdownIt from 'markdown-it'
import { shallowReactive } from 'vue'
import { highlightCode, languageOfName, loadHighlighter } from '@/utils/codeHighlighting'

// The grammar of a language loads with the first code block in it. The map is reactive, so a component that rendered the
// block without colours renders it again when the grammar is there.
const highlighters = shallowReactive(new Map<string, HLJSApi>())
const requested = new Set<string>()

function highlight(code: string, name: string): string {
  const language = languageOfName(name)
  if (!language) return ''
  const loaded = highlighters.get(language)
  if (loaded) return `<pre><code class="hljs">${highlightCode(loaded, code, language)}</code></pre>`
  if (!requested.has(language)) {
    requested.add(language)
    void loadHighlighter(language).then(hljs => {
      if (hljs) highlighters.set(language, hljs)
      else requested.delete(language)
    })
  }
  return ''
}

// The model writes the answer, and it reads texts of other people. Raw HTML therefore shows as text, and an image shows
// as a link, so that opening an answer sends no request to an address that the model wrote. Only whole addresses become
// links: "README.md" is also a valid host name.
const md = new MarkdownIt({ html: false, linkify: true, breaks: true, highlight })
md.linkify.set({ fuzzyLink: false, fuzzyEmail: false })

md.renderer.rules.image = (tokens, index) => {
  const token = tokens[index]!
  const address = String(token.attrGet('src') ?? '')
  const label = token.content || address
  // A link cannot hold another link, so an image inside a link leaves its label to the outer one.
  const before = tokens.slice(0, index)
  if (before.filter(other => other.type === 'link_open').length > before.filter(other => other.type === 'link_close').length) {
    return md.utils.escapeHtml(label)
  }

  return `<a href="${md.utils.escapeHtml(address)}">${md.utils.escapeHtml(label)}</a>`
}

const purifier = DOMPurify(window)
purifier.addHook('afterSanitizeAttributes', node => {
  if (node.nodeName !== 'A') return
  const address = node.getAttribute('href') ?? ''
  if (!/^(https?:\/\/[^/\\]|mailto:)/i.test(address)) {
    // An address without a host would open a page of the console.
    node.removeAttribute('href')
    return
  }

  node.setAttribute('target', '_blank')
  node.setAttribute('rel', 'noopener noreferrer')
  node.setAttribute('title', address)
})

/** Renders an answer of the model as sanitized HTML. */
export function renderChatMarkdown(text: string): string {
  return purifier.sanitize(md.render(text), { FORBID_TAGS: ['img', 'style', 'form', 'input'], FORBID_ATTR: ['style'] })
}
