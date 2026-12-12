// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, onTestFinished } from 'vitest'
import { mount } from '@vue/test-utils'
import MarkdownDiffView from '@/features/reviews/components/MarkdownDiffView.vue'
import { diffHunks } from '@/features/reviews/unifiedDiff'

const MODIFIED = [
  '--- a/docs/guide.md',
  '+++ b/docs/guide.md',
  '@@ -1,3 +1,3 @@',
  ' # Guide',
  '-Install the old package.',
  '+Install the new package.',
  ' ',
  '@@ -30,2 +30,3 @@',
  ' See the logo:',
  '+![Logo](images/logo.png)',
  ' End.',
].join('\n')

const ADDED = '--- /dev/null\n+++ b/docs/new.md\n@@ -0,0 +1,2 @@\n+# New page\n+With text.'

function mountView(diff: string, props: Record<string, unknown> = {}) {
  return mount(MarkdownDiffView, { attachTo: document.body, props: { hunks: diffHunks(diff), ...props } })
}

const GUIDE = ['# Guide', '', '- [Install](#install)', '- [Usage](#usage)', '', '## Install', '', 'Run the installer.', '', '## Usage', '', 'Start it.']

afterEach(() => {
  document.body.innerHTML = ''
})

describe('MarkdownDiffView', () => {
  it('renders each changed part with its lines and a note that each part renders on its own', () => {
    const wrapper = mountView(MODIFIED)

    expect(wrapper.find('[data-testid="markdown-diff-partial"]').exists()).toBe(true)
    expect(wrapper.findAll('[data-testid="markdown-diff-lines"]').map(caption => caption.text())).toEqual(['Lines 1–3', 'Lines 30–32'])
    const [first] = wrapper.findAll('[data-testid="markdown-diff-body"]')
    expect(first!.get('h1').text()).toBe('Guide')
    expect(first!.get('del').text()).toBe('old')
    expect(first!.get('ins').text()).toBe('new')
  })

  it('renders an added file as one part without the note', () => {
    const wrapper = mountView(ADDED)

    expect(wrapper.find('[data-testid="markdown-diff-partial"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="markdown-diff-lines"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="markdown-diff-body"] h1').text()).toBe('New page')
  })

  it('shows the rendered text after the change without marks in the result view', () => {
    const wrapper = mountView(MODIFIED, { mode: 'result' })

    const [first] = wrapper.findAll('[data-testid="markdown-diff-body"]')
    expect(first!.text()).toContain('Install the new package.')
    expect(first!.find('ins, del').exists()).toBe(false)
  })

  it('resolves a relative image of the new side with the context of that side', () => {
    const wrapper = mountView(MODIFIED, {
      newContext: { relativeAddress: (address: string) => `https://git.example.com/acme/docs/raw/commit/abc/docs/${address}` },
    })

    const image = wrapper.get('[data-testid="markdown-diff-body"] img')
    expect(image.attributes('src')).toBe('https://git.example.com/acme/docs/raw/commit/abc/docs/images/logo.png')
    expect(image.classes()).toContain('md-diff-added')
  })

  it('names a part whose change does not alter the rendered Markdown', () => {
    const wrapper = mountView('--- a/a.md\n+++ b/a.md\n@@ -1,2 +1,2 @@\n-One line\n-and another.\n+One line and\n+another.')

    expect(wrapper.get('[data-testid="markdown-diff-message"]').text()).toBe('The change does not alter the rendered Markdown of this part.')
  })

  it('names an empty part with lines on the new side neutrally, and a part that only removes lines as removed', () => {
    const comment = mountView('--- a/a.md\n+++ b/a.md\n@@ -4,1 +4,2 @@\n \n+<!-- A note for the writers. -->', { mode: 'result' })
    const removal = mountView('--- a/a.md\n+++ b/a.md\n@@ -4,2 +3,0 @@\n-Gone.\n-Also gone.', { mode: 'result' })

    expect(comment.get('[data-testid="markdown-diff-message"]').text()).toBe('This part has no rendered Markdown.')
    expect(removal.get('[data-testid="markdown-diff-message"]').text()).toBe('The change removes this part.')
  })

  it('scrolls to the heading of an entry of the table of contents in the same file and keeps the address of the page', async () => {
    const scrolled: Element[] = []
    const scrollIntoView = Object.getOwnPropertyDescriptor(Element.prototype, 'scrollIntoView')
    Element.prototype.scrollIntoView = function (this: Element) {
      scrolled.push(this)
    }
    onTestFinished(() => {
      if (scrollIntoView) Object.defineProperty(Element.prototype, 'scrollIntoView', scrollIntoView)
      else delete (Element.prototype as Partial<Element>).scrollIntoView
    })
    // A heading of the same name in another file of the page.
    const other = document.createElement('h2')
    other.id = 'user-content-usage'
    document.body.append(other)
    const wrapper = mountView(`--- /dev/null\n+++ b/docs/guide.md\n@@ -0,0 +1,${GUIDE.length} @@\n${GUIDE.map(line => `+${line}`).join('\n')}`)
    const address = window.location.href

    const link = wrapper.get('a[href="#user-content-usage"]')
    const click = new MouseEvent('click', { bubbles: true, cancelable: true })
    link.element.dispatchEvent(click)

    expect(click.defaultPrevented).toBe(true)
    expect(scrolled).toEqual([wrapper.get('h2#user-content-usage').element])
    expect(scrolled[0]).not.toBe(other)
    expect(window.location.href).toBe(address)
  })

  it('names a deleted file in the result view', () => {
    const wrapper = mountView('--- a/old.md\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-# Old', { mode: 'result', deleted: true })

    expect(wrapper.get('[data-testid="markdown-diff-deleted"]').text()).toBe('The pull request deletes this file.')
    expect(wrapper.find('[data-testid="markdown-diff-body"]').exists()).toBe(false)
  })
})
