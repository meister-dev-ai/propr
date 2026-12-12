// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it, vi } from 'vitest'
import { computed } from 'vue'
import { mount } from '@vue/test-utils'
import PostedCommentBody from '@/features/reviews/components/PostedCommentBody.vue'
import type { CommentPart, RenderedComment } from '@/features/reviews/postedCommentMarkdown'
import { DIFF_LINES } from '@/features/reviews/suggestedChange'

const TEXT: CommentPart = { kind: 'html', html: '<p>The total can be negative.</p>' }

function rendered(...parts: CommentPart[]): RenderedComment {
  return { badges: [], parts: parts.length > 0 ? parts : [TEXT] }
}

function suggestion(code: string, info = 'suggestion'): CommentPart {
  return { kind: 'suggestion', suggestion: { code, info } }
}

// The lines of the shown diff of src/cart.ts at the head commit, as the diff section of the file provides them.
const CART_LINES = new Map([
  [10, 'function total(items) {'],
  [11, '    const sum = items.reduce((a, b) => a + b, 0)'],
  [12, '    return sum'],
  [13, '}'],
])

function inDiff(lines: ReadonlyMap<number, string> = CART_LINES) {
  return { global: { provide: { [DIFF_LINES as symbol]: computed(() => lines) } } }
}

describe('PostedCommentBody', () => {
  it('renders a comment without a suggested change as its HTML alone', () => {
    const wrapper = mount(PostedCommentBody, { props: { comment: rendered(), filePath: 'src/cart.ts' } })

    expect([...wrapper.element.children].map((child) => child.outerHTML)).toEqual(['<p>The total can be negative.</p>'])
    expect(wrapper.find('[data-testid="suggested-change"]').exists()).toBe(false)
  })

  it('shows a suggested change in a box between the text, coloured in the language of the file of the thread', async () => {
    const wrapper = mount(PostedCommentBody, {
      props: {
        comment: rendered(TEXT, suggestion('const total = Math.max(0, sum)'), { kind: 'html', html: '<p>After.</p>' }),
        filePath: 'src/cart.ts',
      },
    })

    const box = wrapper.get('[data-testid="suggested-change"]')
    expect(box.attributes('aria-label')).toBe('Suggested change')
    expect(box.text()).toContain('Suggested change')
    const code = wrapper.get('[data-testid="suggested-change-code"]')
    expect(code.attributes('data-language')).toBe('typescript')
    expect(code.text()).toBe('const total = Math.max(0, sum)')
    await vi.waitFor(() => expect(code.find('.hljs-keyword').exists()).toBe(true))
    expect(code.get('.hljs-keyword').text()).toBe('const')
    expect(code.text()).toBe('const total = Math.max(0, sum)')
    expect(wrapper.text()).toMatch(/The total can be negative\.[\s\S]*Suggested change[\s\S]*After\./)
  })

  it('shows several suggested changes in boxes of their own', () => {
    const wrapper = mount(PostedCommentBody, {
      props: { comment: rendered(TEXT, suggestion('return 1'), suggestion('return 2')), filePath: 'src/cart.ts' },
    })

    expect(wrapper.findAll('[data-testid="suggested-change-code"]').map(code => code.text())).toEqual(['return 1', 'return 2'])
  })

  it('takes the language of the code fence for a file without a grammar', () => {
    const wrapper = mount(PostedCommentBody, {
      props: { comment: rendered(suggestion('var total = 0;', 'csharp')), filePath: 'Makefile' },
    })

    expect(wrapper.get('[data-testid="suggested-change-code"]').attributes('data-language')).toBe('csharp')
  })

  it('reads an empty change outside a diff as the deletion of the selected lines', () => {
    const wrapper = mount(PostedCommentBody, {
      props: { comment: rendered(suggestion('')), filePath: 'src/cart.ts' },
    })

    expect(wrapper.get('[data-testid="suggested-change-deletion"]').text()).toBe('Delete the selected lines.')
    expect(wrapper.find('[data-testid="suggested-change-code"]').exists()).toBe(false)
  })

  it('shows the change as a diff against the commented lines that the shown diff holds', async () => {
    const wrapper = mount(PostedCommentBody, {
      ...inDiff(),
      props: {
        comment: rendered(suggestion('    const sum = items.reduce((a, b) => a + b, 0)\n    return Math.max(0, total)')),
        filePath: 'src/cart.ts',
        line: 12,
        startLine: 11,
      },
    })

    const rows = wrapper.findAll('[data-testid="suggested-change-row"]')
    expect(rows.map(row => row.attributes('data-kind'))).toEqual(['context', 'removed', 'added'])
    expect(rows.map(row => row.get('code').element.textContent)).toEqual([
      '    const sum = items.reduce((a, b) => a + b, 0)',
      '    return sum',
      '    return Math.max(0, total)',
    ])
    const marked = (row: (typeof rows)[number], tag: string) => row.findAll(tag).map(mark => mark.text()).join('')
    expect(marked(rows[1]!, 'del')).toBe('sum')
    expect(marked(rows[2]!, 'ins')).toBe('Math.max(0, total)')
    expect(wrapper.find('[data-testid="suggested-change-code"]').exists()).toBe(false)
    // The tokens of highlight.js and the word marks are merged, so the text and the marked words stay the same.
    await vi.waitFor(() => expect(rows[2]!.find('.hljs-keyword').exists()).toBe(true))
    expect(rows[2]!.get('code').element.textContent).toBe('    return Math.max(0, total)')
    expect(marked(rows[2]!, 'ins')).toBe('Math.max(0, total)')
    expect(marked(rows[1]!, 'del')).toBe('sum')
  })

  it('shows a deletion inside a diff as removed lines', () => {
    const wrapper = mount(PostedCommentBody, {
      ...inDiff(),
      props: { comment: rendered(suggestion('')), filePath: 'src/cart.ts', line: 12 },
    })

    const rows = wrapper.findAll('[data-testid="suggested-change-row"]')
    expect(rows.map(row => row.attributes('data-kind'))).toEqual(['removed'])
    expect(rows[0]!.text()).toContain('return sum')
  })

  it('shows the change as code when the shown diff does not hold every commented line', () => {
    const wrapper = mount(PostedCommentBody, {
      ...inDiff(),
      props: { comment: rendered(suggestion('return 0')), filePath: 'src/cart.ts', line: 30, startLine: 28 },
    })

    expect(wrapper.find('[data-testid="suggested-change-diff"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="suggested-change-code"]').text()).toBe('return 0')
  })

  it('shows a fix of ProPR in the language of the file as code, because the provider does not apply it to the commented lines', () => {
    const wrapper = mount(PostedCommentBody, {
      ...inDiff(),
      props: { comment: rendered(suggestion('    return Math.max(0, sum)', 'typescript')), filePath: 'src/cart.ts', line: 12 },
    })

    expect(wrapper.find('[data-testid="suggested-change-diff"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="suggested-change-code"]').exists()).toBe(true)
  })

  it('notes a change that the commented lines already hold', () => {
    const wrapper = mount(PostedCommentBody, {
      ...inDiff(),
      props: { comment: rendered(suggestion('    return sum')), filePath: 'src/cart.ts', line: 12 },
    })

    expect(wrapper.get('[data-testid="suggested-change-code"]').element.textContent).toBe('    return sum')
    expect(wrapper.find('[data-testid="suggested-change-unchanged"]').exists()).toBe(true)
  })
})
