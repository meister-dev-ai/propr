// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import RetainedInlineThread from '@/features/reviews/components/RetainedInlineThread.vue'
import type { RetainedThread } from '@/features/reviews/composables/useRetainedPrData'
import type { DisplayThread } from '@/features/reviews/threadDisplay'

function threadWithBody(body: string): RetainedThread {
  return {
    threadId: 't-inline', filePath: 'src/foo.ts', line: 7, status: 'Active',
    comments: [{ commentId: 'c-inline', isAiAuthored: true, authorIdentity: 'ProPR', body }],
  }
}

describe('RetainedInlineThread', () => {
  it('renders the assessment details that ProPR posts as a collapsible table, without the comment markers', () => {
    const body = 'The guard is missing.\n\n<!-- propr-risk-assessment:start -->\n\n'
      + '<details><summary>Assessment details</summary><table><tr><th>Assessment</th><th>Level</th><th>Reason</th></tr>'
      + '<tr><td>Risk</td><td>Low</td><td>Derived from impact and likelihood.</td></tr></table></details>'
      + '\n\n<!-- propr-risk-assessment:end -->'

    const wrapper = mount(RetainedInlineThread, { props: { thread: threadWithBody(body), clientId: 'client-1' } })

    const rendered = wrapper.get('.retained-inline-comment-body')
    expect(rendered.get('details summary').text()).toBe('Assessment details')
    expect(rendered.findAll('details td').map(cell => cell.text())).toEqual(['Risk', 'Low', 'Derived from impact and likelihood.'])
    expect(rendered.html()).not.toContain('propr-risk-assessment')
  })

  it('drops scripts, event handlers and style and class attributes from comment HTML, and prefixes its ids', () => {
    const body = '<div class="confirm-dialog-overlay" id="app" style="position: fixed">overlay</div>'
      + '<img src="x" onerror="alert(1)"><script>alert(2)</script>'

    const wrapper = mount(RetainedInlineThread, { props: { thread: threadWithBody(body), clientId: 'client-1' } })

    const rendered = wrapper.get('.retained-inline-comment-body').element
    expect(rendered.querySelector('script')).toBeNull()
    expect(rendered.querySelector('[onerror], [style], [class], #app')).toBeNull()
    expect(rendered.querySelector('div')?.id).toBe('user-content-app')
    expect(rendered.textContent).toContain('overlay')
  })

  it('shows the suggested fix of ProPR in a box coloured in the language of the file of the thread', () => {
    const body = 'The guard is missing.\n\n<!-- propr-suggested-fix:start -->\n\n```suggestion\nif (!cart) return 0\n```\n\n<!-- propr-suggested-fix:end -->'

    const wrapper = mount(RetainedInlineThread, { props: { thread: threadWithBody(body), clientId: 'client-1' } })

    const box = wrapper.get('.retained-inline-comment-body [data-testid="suggested-change"]')
    expect(box.get('[data-testid="suggested-change-code"]').attributes('data-language')).toBe('typescript')
    expect(box.text()).toContain('if (!cart) return 0')
    expect(wrapper.get('.retained-inline-comment-body').text()).not.toContain('propr-suggested-fix')
  })

  it('names the lines of a range and of the old side in its header', () => {
    const range = mount(RetainedInlineThread, { props: { thread: { ...threadWithBody('Text'), line: 12, startLine: 10 } as DisplayThread, clientId: 'client-1' } })
    const old = mount(RetainedInlineThread, { props: { thread: { ...threadWithBody('Text'), line: null, oldLine: 7 } as DisplayThread, clientId: 'client-1' } })

    expect(range.get('[data-testid="inline-thread-lines"]').text()).toBe('L10–L12')
    expect(old.get('[data-testid="inline-thread-lines"]').text()).toBe('Old L7')
    expect(old.get('[data-testid="inline-thread"]').attributes('data-old-line')).toBe('7')
  })

  it('takes a status control and an action row from the caller and marks the comments of the user', () => {
    const thread = { ...threadWithBody('Text'), comments: [{ commentId: 'c1', isAiAuthored: false, authorIdentity: 'Alice', body: 'Mine' }] }
    const wrapper = mount(RetainedInlineThread, {
      props: { thread, clientId: 'client-1', ownLogin: 'alice' },
      slots: {
        status: '<template #status="{ thread }"><span class="status-control">{{ thread.status }}</span></template>',
        actions: '<template #actions="{ thread }"><div class="action-row">Reply to {{ thread.threadId }}</div></template>',
      },
    })

    expect(wrapper.find('[data-testid="inline-thread-status"]').exists()).toBe(false)
    expect(wrapper.get('.status-control').text()).toBe('Active')
    expect(wrapper.get('.action-row').text()).toBe('Reply to t-inline')
    expect(wrapper.get('[data-testid="retained-comment-own"]').text()).toBe('You')
  })
})
