// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import RetainedThreadPanel from '@/features/reviews/components/RetainedThreadPanel.vue'
import type { RetainedThread } from '@/features/reviews/composables/useRetainedPrData'
import type { DisplayThread } from '@/features/reviews/threadDisplay'
import type { CodeInsightFinding } from '@/services/codeInsightsAnalyticsService'

const CLIENT_ID = 'client-1'

const threads: RetainedThread[] = [
  {
    threadId: 't1',
    filePath: 'src/foo.ts',
    line: 12,
    status: 'Active',
    comments: [
      { commentId: 'c1', authorIdentity: 'alice', isAiAuthored: false, body: 'Please **rename** this', publishedAt: '2026-04-25T10:00:00Z' },
      { commentId: 'c2', authorIdentity: 'propr-bot', isAiAuthored: true, body: 'Suggested fix applied', publishedAt: '2026-04-25T10:02:00Z' },
    ],
  },
]

// The global setup stub drops `to`; this local stub preserves it as an href so the trace link
// target can be asserted.
const routerLinkStub = {
  props: ['to'],
  template: '<a :href="to"><slot /></a>',
}

describe('RetainedThreadPanel', () => {
  it('distinguishes human and AI comments using the stored isAiAuthored flag', () => {
    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID } })

    const humanComments = wrapper.findAll('[data-testid="retained-comment-human"]')
    const aiComments = wrapper.findAll('[data-testid="retained-comment-ai"]')
    expect(humanComments).toHaveLength(1)
    expect(aiComments).toHaveLength(1)
    expect(humanComments[0].text()).toContain('alice')
    expect(aiComments[0].text()).toContain('propr-bot')
    // The AI comment carries a visible AI marker that the human one does not.
    expect(aiComments[0].text()).toContain('AI')
  })

  it('renders the thread status', () => {
    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID } })

    const status = wrapper.find('[data-testid="retained-thread-status"]')
    expect(status.exists()).toBe(true)
    expect(status.text()).toContain('Active')
  })

  it('renders comment bodies as sanitized markdown', () => {
    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID } })

    const bodies = wrapper.findAll('.retained-comment-body')
    expect(bodies).toHaveLength(2)
    // Markdown bold becomes real HTML rather than literal asterisks.
    expect(bodies[0].html()).toContain('<strong>rename</strong>')
    expect(bodies[0].text()).not.toContain('**rename**')
    // Bodies are wrapped in the shared markdown-content container.
    expect(bodies[0].classes()).toContain('markdown-content')
  })

  it('renders markdown lists as HTML list elements', () => {
    const listThread: RetainedThread[] = [
      {
        threadId: 't-list',
        filePath: 'src/bar.ts',
        line: 1,
        status: 'Active',
        comments: [{ commentId: 'lc', isAiAuthored: true, body: '- first\n- second' }],
      },
    ]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: listThread, clientId: CLIENT_ID } })

    const body = wrapper.find('.retained-comment-body')
    expect(body.findAll('li')).toHaveLength(2)
  })

  it('renders dangerous HTML in comment bodies inert (sanitized, no live script/handler)', () => {
    const malicious: RetainedThread[] = [
      {
        threadId: 't-evil',
        filePath: 'src/evil.ts',
        line: 1,
        status: 'Active',
        comments: [
          {
            commentId: 'evil',
            isAiAuthored: false,
            authorIdentity: 'attacker',
            body: 'before <script>window.__pwned = true</script> <img src="x" onerror="window.__pwned = true"> after',
          },
        ],
      },
    ]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: malicious, clientId: CLIENT_ID } })

    const body = wrapper.find('.retained-comment-body')
    // No executable script element and no live element carrying an onerror handler reaches the DOM.
    expect(body.element.querySelector('script')).toBeNull()
    const elementWithHandler = Array.from(body.element.querySelectorAll('*')).find(el =>
      el.hasAttribute('onerror'),
    )
    expect(elementWithHandler).toBeUndefined()
    // The surrounding safe text survives.
    expect(body.text()).toContain('before')
    expect(body.text()).toContain('after')
  })

  it('renders the assessment details that ProPR posts as HTML, without showing the comment markers', () => {
    const body = 'Copying calls `loadClient()`.\n\n<!-- propr-risk-assessment:start -->\n\n'
      + '<details><summary>Assessment details</summary><table><tr><th>Assessment</th><th>Level</th><th>Reason</th></tr>'
      + '<tr><td>Risk</td><td>Medium</td><td>Derived from impact and likelihood.</td></tr></table></details>'
      + '\n\n<!-- propr-risk-assessment:end -->\n\n_Generated by ProPR, an AI code reviewer._'
    const posted: RetainedThread[] = [{
      threadId: 't-posted', filePath: 'src/foo.ts', line: 3, status: 'Active',
      comments: [{ commentId: 'c-posted', isAiAuthored: true, authorIdentity: 'ProPR', body }],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: posted, clientId: CLIENT_ID } })

    const rendered = wrapper.get('.retained-comment-body')
    expect(rendered.get('details summary').text()).toBe('Assessment details')
    expect(rendered.findAll('details td').map(cell => cell.text())).toEqual(['Risk', 'Medium', 'Derived from impact and likelihood.'])
    expect(rendered.html()).not.toContain('propr-risk-assessment')
    expect(rendered.text()).not.toContain('<details>')
    expect(rendered.get('code').text()).toBe('loadClient()')
    expect(rendered.get('em').text()).toBe('Generated by ProPR, an AI code reviewer.')
  })

  it('renders the assessment details as a table when ProPR posts them as a Markdown table', () => {
    const body = 'Copying calls `loadClient()`.\n\n<!-- propr-risk-assessment:start -->\n\n'
      + '<details>\n<summary>Assessment details</summary>\n\n'
      + '| Assessment | Level | Reason |\n| --- | --- | --- |\n'
      + '| Risk | Medium | Derived from impact and likelihood. |\n| Impact | Moderate | A wrong client is loaded. |'
      + '\n\n</details>\n\n<!-- propr-risk-assessment:end -->'
    const posted: RetainedThread[] = [{
      threadId: 't-markdown', filePath: 'src/foo.ts', line: 3, status: 'Active',
      comments: [{ commentId: 'c-markdown', isAiAuthored: true, authorIdentity: 'ProPR', body }],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: posted, clientId: CLIENT_ID } })

    const rendered = wrapper.get('.retained-comment-body')
    expect(rendered.get('details summary').text()).toBe('Assessment details')
    expect(rendered.findAll('details tbody tr').map(row => row.findAll('td').map(cell => cell.text()))).toEqual([
      ['Risk', 'Medium', 'Derived from impact and likelihood.'],
      ['Impact', 'Moderate', 'A wrong client is loaded.'],
    ])
    expect(rendered.text()).not.toContain('| --- |')
    expect(rendered.html()).not.toContain('propr-risk-assessment')
  })

  it('drops style elements, style and class attributes and form controls from comment HTML', () => {
    const styled: RetainedThread[] = [{
      threadId: 't-styled', filePath: 'src/foo.ts', line: 3, status: 'Active',
      comments: [{
        commentId: 'c-styled', isAiAuthored: false, authorIdentity: 'someone',
        body: '<style>body { display: none }</style><div style="position: fixed; inset: 0">cover</div>'
          + '<div class="confirm-dialog-overlay" id="app">overlay</div>'
          + '\n\n<form><input value="x"><button>Send</button></form>\n\n```ts\nconst a = 1\n```',
      }],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: styled, clientId: CLIENT_ID } })

    const rendered = wrapper.get('.retained-comment-body').element
    expect(rendered.querySelector('style')).toBeNull()
    expect(rendered.querySelector('[style], [class], #app')).toBeNull()
    expect(rendered.querySelector('form, input, button')).toBeNull()
    expect(rendered.textContent).toContain('cover')
    expect(rendered.textContent).toContain('overlay')
    expect(rendered.querySelector('pre code')?.textContent).toBe('const a = 1\n')
  })

  it('prefixes the ids of comment HTML and points fragment links and ARIA references to them', () => {
    const linked: RetainedThread[] = [{
      threadId: 't-linked', filePath: 'src/foo.ts', line: 3, status: 'Active',
      comments: [{
        commentId: 'c-linked', isAiAuthored: false, authorIdentity: 'someone',
        body: '[Jump to the details](#details)\n\n<h3 id="details">Details</h3>\n\n<p aria-labelledby="details">Text</p>',
      }],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: linked, clientId: CLIENT_ID } })

    const rendered = wrapper.get('.retained-comment-body').element
    expect(rendered.querySelector('#details')).toBeNull()
    expect(rendered.querySelector('h3')?.id).toBe('user-content-details')
    expect(rendered.querySelector('a')?.getAttribute('href')).toBe('#user-content-details')
    expect(rendered.querySelector('p[aria-labelledby]')?.getAttribute('aria-labelledby')).toBe('user-content-details')
  })

  it('shows the anchored file path in the header when showFilePath is set', () => {
    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID, showFilePath: true } })

    const fileLabel = wrapper.find('[data-testid="retained-thread-file"]')
    expect(fileLabel.exists()).toBe(true)
    expect(fileLabel.text()).toContain('src/foo.ts')
  })

  it('renders the empty message when there are no threads', () => {
    const wrapper = mount(RetainedThreadPanel, {
      props: { threads: [], clientId: CLIENT_ID, emptyMessage: 'Nothing retained here.' },
    })

    expect(wrapper.find('[data-testid="retained-thread-empty"]').text()).toContain('Nothing retained here.')
  })

  it('renders a "View trace" link to the originating run when a comment carries originatingJobId', () => {
    const withOrigin: RetainedThread[] = [
      {
        threadId: 't-origin',
        filePath: 'src/foo.ts',
        line: 10,
        status: 'Active',
        comments: [
          { commentId: 'c-ai', authorIdentity: 'propr-bot', isAiAuthored: true, body: 'Surface the error.', originatingJobId: 'job-abc-123' },
        ],
      },
    ]

    const wrapper = mount(RetainedThreadPanel, {
      props: { threads: withOrigin, clientId: CLIENT_ID },
      global: { stubs: { RouterLink: routerLinkStub } },
    })

    const link = wrapper.find('[data-testid="comment-trace-link"]')
    expect(link.exists()).toBe(true)
    expect(link.text()).toContain('View trace')
    expect(link.attributes('href')).toBe('/jobs/job-abc-123/protocol?clientId=client-1')
  })

  it('labels a thread without a line as file-level when it belongs to a file, and as the pull request otherwise', () => {
    const lineless: RetainedThread[] = [
      { threadId: 't-file', filePath: 'src/foo.ts', line: null, status: 'Active', comments: [{ commentId: 'c-file', body: 'About the file' }] },
      { threadId: 't-pr', filePath: null, line: null, status: 'Active', comments: [{ commentId: 'c-pr', body: 'About the PR' }] },
    ]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: lineless, clientId: CLIENT_ID } })

    const headers = wrapper.findAll('.retained-thread-header').map(header => header.text())
    expect(headers[0]).toContain('File-level')
    expect(headers[0]).not.toContain('Pull request')
    expect(headers[1]).toContain('Pull request')
  })

  it('offers the location of a file thread as a button that emits the file and line', async () => {
    const threads: RetainedThread[] = [
      { threadId: 't-line', filePath: 'src/cart.ts', line: 40, status: 'Active', comments: [{ commentId: 'c-1', body: 'At the line' }] },
      { threadId: 't-file', filePath: 'src/cart.ts', line: null, status: 'Active', comments: [{ commentId: 'c-2', body: 'About the file' }] },
      { threadId: 't-pr', filePath: null, line: null, status: null, comments: [{ commentId: 'c-3', body: 'About the PR' }] },
    ]

    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID, locatable: true } })

    const buttons = wrapper.findAll('[data-testid="thread-location"]')
    expect(buttons.map(button => button.text())).toEqual(['src/cart.ts:40', 'src/cart.ts · File-level'])
    expect(wrapper.findAll('.retained-thread-header')[2]!.text()).toContain('Pull request')
    await buttons[0]!.trigger('click')
    expect(wrapper.emitted('locate')?.[0]?.[0]).toMatchObject({ filePath: 'src/cart.ts', line: 40 })
  })

  it('gives the lines of a range in the location of a thread, as the header of an inline thread does', () => {
    const ranges: DisplayThread[] = [
      { threadId: 't-range', filePath: 'src/cart.ts', line: 12, startLine: 10, status: 'Active', comments: [{ commentId: 'c-1', body: 'On three lines' }] },
      { threadId: 't-old', filePath: 'src/cart.ts', line: null, oldLine: 7, startLine: 5, status: 'Active', comments: [{ commentId: 'c-2', body: 'On removed lines' }] },
    ]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: ranges, clientId: CLIENT_ID, locatable: true } })

    expect(wrapper.findAll('[data-testid="thread-location"]').map(button => button.text())).toEqual(['src/cart.ts · L10–L12', 'src/cart.ts · Old L5–L7'])
  })

  it('shows the badge line of a ProPR comment as chips and the display name and edit of a comment', () => {
    const threads = [{
      threadId: 't-ai',
      kind: 'file' as const,
      filePath: 'src/cart.ts',
      line: 40,
      status: 'Active',
      comments: [
        {
          commentId: 'c-ai',
          authorIdentity: 'propr-bot',
          authorDisplayName: 'Meister ProPR',
          isAiAuthored: true,
          body: '![Severity: Warning](https://img.shields.io/badge/Severity-Warning-ca8a04?style=flat-square) '
            + '![Risk: Medium](https://img.shields.io/badge/Risk-Medium-ca8a04?style=flat-square)\nThe total can be negative.',
        },
        { commentId: 'c-human', authorIdentity: 'bob', authorDisplayName: 'Bob Example', isAiAuthored: false, editedAt: '2026-12-04T10:00:00Z', body: 'Fixed.' },
      ],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID } })

    expect(wrapper.findAll('[data-testid="propr-badge"]').map(badge => badge.text())).toEqual(['Severity: Warning', 'Risk: Medium'])
    const ai = wrapper.get('[data-testid="retained-comment-ai"]')
    expect(ai.find('img').exists()).toBe(false)
    expect(ai.get('.retained-comment-body').text()).toBe('The total can be negative.')
    expect(ai.get('.retained-comment-author').text()).toBe('Meister ProPR')
    const human = wrapper.get('[data-testid="retained-comment-human"]')
    expect(human.get('.retained-comment-author').text()).toBe('Bob Example')
    expect(human.get('.retained-comment-edited').text()).toBe('edited')
  })

  describe('with a matched finding record', () => {
    const threads = [{
      threadId: 't-ai',
      kind: 'file' as const,
      filePath: 'src/cart.ts',
      line: 40,
      status: 'Active',
      comments: [{
        commentId: 'c-ai',
        authorIdentity: 'propr-bot',
        isAiAuthored: true,
        originatingJobId: 'job-1',
        body: '![Severity: Warning](https://img.shields.io/badge/Severity-Warning-ca8a04?style=flat-square) '
          + '![Risk: Medium](https://img.shields.io/badge/Risk-Medium-ca8a04?style=flat-square)\nThe total can be negative.',
      }],
    }]
    function finding(overrides: Partial<CodeInsightFinding> = {}): CodeInsightFinding {
      return {
        id: 'f1', clientId: CLIENT_ID, repositoryId: '7', pullRequestId: 42, jobId: 'job-1',
        filePath: 'src/cart.ts', lineNumber: 40, severity: 'Warning', message: 'The total can be negative.',
        coreTags: ['logic-error'], disposition: 'Pending', rejectionReason: null,
        providerThreadId: 't-ai', observedAt: '2026-12-04T09:10:00Z', ...overrides,
      } as CodeInsightFinding
    }

    it('shows the badges of the finding record in place of the badge line when the record has a risk assessment', () => {
      const riskAssessment = { impact: 'moderate', likelihood: 'possible', severity: 'medium', confidence: 'high' } as CodeInsightFinding['riskAssessment']
      const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID, findings: [finding({ riskAssessment })] } })

      const ai = wrapper.get('[data-testid="retained-comment-ai"]')
      expect(ai.get('[data-testid="retained-finding-badges"]').text()).toContain('Classification: Warning')
      expect(ai.find('[data-testid="propr-badges"]').exists()).toBe(false)
      expect(ai.find('img').exists()).toBe(false)
      expect(ai.get('.retained-comment-body').text()).toBe('The total can be negative.')
    })

    it('keeps the labels of the badge line besides the severity when the record has no risk assessment', () => {
      const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID, findings: [finding({ riskAssessment: null })] } })

      const ai = wrapper.get('[data-testid="retained-comment-ai"]')
      expect(ai.get('[data-testid="retained-finding-badges"]').text()).toContain('Classification: Warning')
      expect(ai.findAll('[data-testid="propr-badge"]').map(badge => badge.text())).toEqual(['Risk: Medium'])
      expect(ai.find('img').exists()).toBe(false)
    })
  })

  it('renders every comment of a thread when one comment holds a malformed image address', () => {
    const threads = [{
      threadId: 't-images',
      kind: 'general' as const,
      status: null,
      comments: [
        { commentId: 'c-broken', authorIdentity: 'bob', isAiAuthored: false, body: '<img src="//[" alt="Broken"> See above.' },
        { commentId: 'c-screen', authorIdentity: 'alice', isAiAuthored: false, body: '![Screen](/attachments/7f1c)' },
      ],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID, imageBase: { host: 'https://git.example.com' } } })

    const bodies = wrapper.findAll('.retained-comment-body')
    expect(bodies).toHaveLength(2)
    expect(bodies[0]!.text()).toBe('See above.')
    expect(bodies[0]!.get('img').attributes('src')).toBeUndefined()
    expect(bodies[1]!.get('img').attributes('src')).toBe('https://git.example.com/attachments/7f1c')
  })

  it('renders no trace link for a comment without an originatingJobId', () => {
    const withoutOrigin: RetainedThread[] = [
      {
        threadId: 't-plain',
        filePath: 'src/foo.ts',
        line: 10,
        status: 'Active',
        comments: [
          { commentId: 'c-human', authorIdentity: 'alice', isAiAuthored: false, body: 'Looks good.' },
        ],
      },
    ]

    const wrapper = mount(RetainedThreadPanel, {
      props: { threads: withoutOrigin, clientId: CLIENT_ID },
      global: { stubs: { RouterLink: routerLinkStub } },
    })

    expect(wrapper.find('[data-testid="comment-trace-link"]').exists()).toBe(false)
  })

  it('shows the labelled suggested fix of ProPR in a box in the language of the file of the thread', () => {
    const body = 'Copying calls `loadClient()`.\n\n<!-- propr-suggested-fix:start -->\n\n**Suggested change**\n\n'
      + '```csharp\nvar client = await LoadClientAsync(id);\n```\n\n<!-- propr-suggested-fix:end -->'
    const posted: RetainedThread[] = [{
      threadId: 't-fix', filePath: 'src/Clients/ClientService.cs', line: 3, status: 'Active',
      comments: [{ commentId: 'c-fix', isAiAuthored: true, authorIdentity: 'ProPR', body }],
    }]

    const wrapper = mount(RetainedThreadPanel, { props: { threads: posted, clientId: CLIENT_ID } })

    const rendered = wrapper.get('.retained-comment-body')
    expect(rendered.get('code').text()).toBe('loadClient()')
    const box = rendered.get('[data-testid="suggested-change"]')
    expect(box.findAll('p').map(paragraph => paragraph.text())).toEqual(['Suggested change'])
    expect(box.get('[data-testid="suggested-change-code"]').attributes('data-language')).toBe('csharp')
    expect(box.get('[data-testid="suggested-change-code"]').text()).toBe('var client = await LoadClientAsync(id);')
  })

  it('names an Azure DevOps status as the console does', () => {
    const wrapper = mount(RetainedThreadPanel, { props: { threads: [{ ...threads[0]!, status: 'WontFix' }], clientId: CLIENT_ID } })

    expect(wrapper.get('[data-testid="retained-thread-status"]').text()).toBe('Won\'t fix')
  })

  it('places the actions and the status control of the PR view in each thread', () => {
    const wrapper = mount(RetainedThreadPanel, {
      props: { threads, clientId: CLIENT_ID },
      slots: {
        status: '<template #status="{ thread }"><button class="status-control">{{ thread.status }}</button></template>',
        actions: '<template #actions="{ thread }"><div class="thread-slot">Actions of {{ thread.threadId }}</div></template>',
      },
    })

    const thread = wrapper.get('[data-thread-id="t1"]')
    expect(thread.get('.status-control').text()).toBe('Active')
    expect(thread.find('[data-testid="retained-thread-status"]').exists()).toBe(false)
    expect(thread.get('.thread-slot').text()).toBe('Actions of t1')
  })

  it('marks the comments of the account of the user and highlights a thread', () => {
    const wrapper = mount(RetainedThreadPanel, { props: { threads, clientId: CLIENT_ID, ownLogin: 'Alice', highlightedThreadId: 't1' } })

    expect(wrapper.findAll('[data-testid="retained-comment-own"]').map((mark) => mark.text())).toEqual(['You'])
    expect(wrapper.get('[data-testid="retained-comment-human"]').find('[data-testid="retained-comment-own"]').exists()).toBe(true)
    expect(wrapper.get('[data-thread-id="t1"]').classes()).toContain('retained-thread--highlighted')
  })
})
