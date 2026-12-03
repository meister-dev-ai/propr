// Copyright (c) Andreas Rain.
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import RetainedInlineThread from '@/features/reviews/components/RetainedInlineThread.vue'
import type { RetainedThread } from '@/features/reviews/composables/useRetainedPrData'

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
})
