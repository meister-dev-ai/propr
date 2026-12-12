// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { nextTick, reactive } from 'vue'
import RetainedFileDiffSection from '@/features/reviews/components/RetainedFileDiffSection.vue'
import type { BrowserLineComments, BrowserLineComposer, BrowserPendingLineComment } from '@/features/reviews/browserLineComments'
import type { BrowserFile, RetainedThread } from '@/features/reviews/composables/useRetainedPrData'

// Context 38, removed 39, added 39 and 40, context 40/41.
const DIFF = '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -38,3 +38,4 @@\n   const subtotal = 1\n-  return subtotal\n+  const discount = 2\n+  return subtotal - discount\n }'
// After a push, lines 39 and 40 hold another text.
const PUSHED = '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -38,3 +38,4 @@\n   const subtotal = 1\n-  return subtotal\n+  const discount = 3\n+  return Math.round(subtotal - discount)\n }'
// The same file in a comparison with an earlier commit, which shows lines 38 and 39 of the new side only.
const SHORT = '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -38,2 +38,2 @@\n   const subtotal = 1\n-  return subtotal\n+  const discount = 2'

function entry(unifiedDiff: string) {
    return { loading: false, error: null, diff: { filePath: 'src/cart.ts', unifiedDiff, availability: 'Available', changeType: 'Modified', isBinary: false } as never }
}

function fakeComments() {
    const state = reactive<{ composer: BrowserLineComposer | null; pending: BrowserPendingLineComment[] }>({ composer: null, pending: [] })
    const comments: BrowserLineComments = {
        enabled: () => true,
        composer: () => state.composer,
        holdsDraft: () => false,
        open: vi.fn((file: BrowserFile, target) => {
            state.composer = { path: file.filePath!, side: target.side, line: target.line, text: target.text, revisionKey: file.revisionKey!, placed: true }
        }),
        place: vi.fn((revisionKey: string, found: boolean) => {
            state.composer = { ...state.composer!, revisionKey, placed: found }
        }),
        outside: vi.fn(),
        pending: () => state.pending,
    }
    return { comments, state }
}

function mountSection(comments: BrowserLineComments, threads: RetainedThread[] = []) {
    return mount(RetainedFileDiffSection, {
        attachTo: document.body,
        props: {
            file: { filePath: 'src/cart.ts', revisionKey: 'rev-1', changeType: 'Modified', isBinary: false },
            entry: entry(DIFF),
            threads,
            clientId: 'client-1',
            layout: 'line-by-line',
            lineComments: comments,
        },
        slots: {
            'line-composer': '<div class="composer-stub">composer</div>',
            'pending-line-comment': '<template #pending-line-comment="{ id }"><div class="pending-stub">pending {{ id }}</div></template>',
        },
        global: { stubs: { ProgressOrb: true } },
    })
}

async function settle() {
    await flushPromises()
    await nextTick()
    await nextTick()
}

/** The text of the diff row above an inline row with the selector. */
function rowAbove(wrapper: ReturnType<typeof mount>, selector: string): string | undefined {
    const row = wrapper.get(selector).element.closest('tr')
    return row?.previousElementSibling?.querySelector('.d2h-code-line-ctn')?.textContent?.trim()
}

afterEach(() => {
    document.body.innerHTML = ''
})

describe('RetainedFileDiffSection with comments on lines', () => {
    it('opens the line composer from the button at a line number and shows it below the line', async () => {
        const { comments } = fakeComments()
        const wrapper = mountSection(comments)
        await settle()
        const row = wrapper.findAll('.d2h-diff-tbody tr').find(candidate => candidate.text().includes('return subtotal - discount'))!

        await row.find('.d2h-code-line-ctn').trigger('mouseover')
        await row.get('[data-testid="diff-line-comment"]').trigger('click')
        await settle()

        expect(comments.open).toHaveBeenCalledWith(expect.objectContaining({ filePath: 'src/cart.ts' }), {
            side: 'new', line: 40, oldLine: null, text: '  return subtotal - discount',
            startLine: null, startColumn: null, endColumn: null, quote: null, quoteNote: null, selectedLines: 0,
        })
        expect(rowAbove(wrapper, '.composer-stub')).toBe('return subtotal - discount')
        wrapper.unmount()
    })

    it('places threads on the old side and the comments that the conversation does not list yet', async () => {
        const { comments, state } = fakeComments()
        state.pending = [{ id: 3, side: 'new', line: 39 }]
        const old = { threadId: 'old-39', filePath: 'src/cart.ts', line: null, oldLine: 39, status: 'Active', comments: [{ commentId: 'c1', body: 'Old side' }] }
        const wrapper = mountSection(comments, [old as RetainedThread])
        await settle()

        expect(rowAbove(wrapper, '[data-testid="inline-thread"]')).toBe('return subtotal')
        expect(rowAbove(wrapper, '.pending-stub')).toBe('const discount = 2')
        expect(wrapper.find('.browser-diff-section-subhead').exists()).toBe(false)
        wrapper.unmount()
    })

    it('lists a comment whose line the shown diff does not contain below the diff', async () => {
        const { comments, state } = fakeComments()
        state.pending = [{ id: 3, side: 'new', line: 39 }, { id: 4, side: 'new', line: 400 }]
        const wrapper = mountSection(comments)
        await settle()

        const outside = wrapper.findAll('[data-testid="unanchored-pending-comment"]')
        expect(outside.map(entry => entry.text())).toEqual(['L400pending 4'])
        expect(wrapper.findAll('.pending-stub')).toHaveLength(2)

        await wrapper.setProps({ entry: { loading: false, error: 'The diff could not be loaded.', diff: null } })
        await settle()
        expect(wrapper.findAll('[data-testid="unanchored-pending-comment"]')).toHaveLength(2)
        wrapper.unmount()
    })

    it('keeps the composer at its line in the diff of new commits when the line holds the same text', async () => {
        const { comments, state } = fakeComments()
        state.composer = { path: 'src/cart.ts', side: 'new', line: 38, text: '  const subtotal = 1', revisionKey: 'rev-1', placed: true }
        const wrapper = mountSection(comments)
        await settle()

        await wrapper.setProps({ file: { filePath: 'src/cart.ts', revisionKey: 'rev-2', changeType: 'Modified', isBinary: false }, entry: entry(PUSHED) })
        await settle()

        expect(comments.place).toHaveBeenCalledWith('rev-2', true)
        expect(rowAbove(wrapper, '.composer-stub')).toBe('const subtotal = 1')
        wrapper.unmount()
    })

    it('shows the composer above the diff when new commits changed its line', async () => {
        const { comments, state } = fakeComments()
        state.composer = { path: 'src/cart.ts', side: 'new', line: 40, text: '  return subtotal - discount', revisionKey: 'rev-1', placed: true }
        const wrapper = mountSection(comments)
        await settle()

        await wrapper.setProps({ file: { filePath: 'src/cart.ts', revisionKey: 'rev-2', changeType: 'Modified', isBinary: false }, entry: entry(PUSHED) })
        await settle()

        expect(comments.place).toHaveBeenCalledWith('rev-2', false)
        expect(wrapper.get('[data-testid="line-composer-unplaced"]').text()).toBe('composer')
        expect(wrapper.find('.d2h-inline-thread-row .composer-stub').exists()).toBe(false)
        expect(comments.outside).toHaveBeenLastCalledWith(true)
        wrapper.unmount()
    })

    it('shows the composer of a range above the diff when new commits changed a line of the range before its last line', async () => {
        const { comments, state } = fakeComments()
        // Lines 39 to 41: the push changes the two added lines and keeps the closing brace on the last line.
        state.composer = {
            path: 'src/cart.ts', side: 'new', line: 41, text: '}', rangeTexts: ['  const discount = 2', '  return subtotal - discount', '}'],
            revisionKey: 'rev-1', placed: true,
        }
        const wrapper = mountSection(comments)
        await settle()
        expect(rowAbove(wrapper, '.composer-stub')).toBe('}')

        await wrapper.setProps({ file: { filePath: 'src/cart.ts', revisionKey: 'rev-2', changeType: 'Modified', isBinary: false }, entry: entry(PUSHED) })
        await settle()

        expect(comments.place).toHaveBeenCalledWith('rev-2', false)
        expect(wrapper.get('[data-testid="line-composer-unplaced"]').text()).toBe('composer')
        wrapper.unmount()
    })

    it('keeps the composer of a range at its lines when every line of the range holds the same text in new commits', async () => {
        const { comments, state } = fakeComments()
        state.composer = {
            path: 'src/cart.ts', side: 'old', line: 39, text: '  return subtotal', rangeTexts: ['  const subtotal = 1', '  return subtotal'],
            revisionKey: 'rev-1', placed: true,
        }
        const wrapper = mountSection(comments)
        await settle()

        await wrapper.setProps({ file: { filePath: 'src/cart.ts', revisionKey: 'rev-2', changeType: 'Modified', isBinary: false }, entry: entry(PUSHED) })
        await settle()

        expect(comments.place).toHaveBeenCalledWith('rev-2', true)
        expect(rowAbove(wrapper, '.composer-stub')).toBe('return subtotal')
        wrapper.unmount()
    })

    it('shows the composer above the diff while the shown diff does not hold its line, and at its line once the diff holds it', async () => {
        const { comments, state } = fakeComments()
        state.composer = { path: 'src/cart.ts', side: 'new', line: 40, text: '  return subtotal - discount', revisionKey: 'rev-1', placed: true }
        const wrapper = mountSection(comments)
        await settle()
        expect(rowAbove(wrapper, '.composer-stub')).toBe('return subtotal - discount')
        expect(wrapper.find('[data-testid="line-composer-unplaced"]').exists()).toBe(false)

        await wrapper.setProps({ entry: entry(SHORT) })
        await settle()

        const above = wrapper.get('[data-testid="line-composer-unplaced"]')
        expect(above.get('[data-testid="line-composer-outside-diff"]').text()).toBe('The shown diff does not include the line of this draft.')
        expect(above.find('.composer-stub').exists()).toBe(true)
        expect(wrapper.find('.d2h-inline-thread-row .composer-stub').exists()).toBe(false)
        expect(comments.place).not.toHaveBeenCalled()
        expect(comments.outside).toHaveBeenLastCalledWith(true)

        // A render of the file browser passes a new list of the same threads; the composer above the diff stays mounted.
        const shown = above.get('.composer-stub').element
        await wrapper.setProps({ threads: [] })
        expect(wrapper.find('[data-testid="line-composer-unplaced"] .composer-stub').element).toBe(shown)
        await settle()
        expect(wrapper.find('[data-testid="line-composer-unplaced"] .composer-stub').element).toBe(shown)

        await wrapper.setProps({ entry: entry(DIFF) })
        await settle()

        expect(wrapper.find('[data-testid="line-composer-unplaced"]').exists()).toBe(false)
        expect(rowAbove(wrapper, '.composer-stub')).toBe('return subtotal - discount')
        expect(comments.outside).toHaveBeenLastCalledWith(false)
        wrapper.unmount()
    })
})

describe('RetainedFileDiffSection with a Markdown file', () => {
    const README = '--- a/README.md\n+++ b/README.md\n@@ -1,3 +1,3 @@\n # Shop\n-Run the old setup.\n+Run the new setup.\n Done.'
    const file = { filePath: 'README.md', revisionKey: 'rev-1', changeType: 'Modified', isBinary: false }

    // After a push, line 2 holds another text.
    const PUSHED_README = '--- a/README.md\n+++ b/README.md\n@@ -1,3 +1,3 @@\n # Shop\n-Run the old setup.\n+Run the setup script.\n Done.'

    function markdownEntry(unifiedDiff: string) {
        return { loading: false, error: null, diff: { filePath: 'README.md', unifiedDiff, availability: 'Available', changeType: 'Modified', isBinary: false } as never }
    }

    function mountMarkdown(props: Record<string, unknown> = {}) {
        return mount(RetainedFileDiffSection, {
            attachTo: document.body,
            props: {
                file,
                entry: markdownEntry(README),
                threads: [],
                clientId: 'client-1',
                layout: 'line-by-line',
                ...props,
            },
            slots: {
                'line-composer': '<div class="composer-stub">composer</div>',
                'pending-line-comment': '<template #pending-line-comment="{ id }"><div class="pending-stub">pending {{ id }}</div></template>',
            },
            global: { stubs: { ProgressOrb: true } },
        })
    }

    it('shows the rendered changes by default and offers the result and the source diff', async () => {
        const wrapper = mountMarkdown()
        await settle()

        expect(wrapper.get('[data-testid="markdown-diff"]').attributes('data-mode')).toBe('changes')
        expect(wrapper.get('[data-testid="markdown-diff-body"] del').text()).toBe('old')
        expect(wrapper.find('.d2h-wrapper').exists()).toBe(false)
        expect(wrapper.get('[data-testid="markdown-view-changes"]').attributes('aria-pressed')).toBe('true')

        await wrapper.get('[data-testid="markdown-view-source"]').trigger('click')
        expect(wrapper.emitted('update:markdown-view')).toEqual([['source']])
    })

    it('shows the rendered text after the change without marks once the user chooses the result', async () => {
        const wrapper = mountMarkdown()
        await settle()

        await wrapper.get('[data-testid="markdown-view-result"]').trigger('click')
        expect(wrapper.emitted('update:markdown-view')).toEqual([['result']])
        await wrapper.setProps({ markdownView: 'result' })

        expect(wrapper.get('[data-testid="markdown-diff"]').attributes('data-mode')).toBe('result')
        expect(wrapper.get('[data-testid="markdown-diff-body"]').text()).toContain('Run the new setup.')
        expect(wrapper.find('[data-testid="markdown-diff-body"] ins, [data-testid="markdown-diff-body"] del').exists()).toBe(false)
        expect(wrapper.get('[data-testid="markdown-view-result"]').attributes('aria-pressed')).toBe('true')
        expect(wrapper.get('[data-testid="markdown-view-changes"]').attributes('aria-pressed')).toBe('false')
    })

    it('shows the line and the side of each comment that the conversation does not list yet below the rendered text', async () => {
        const { comments, state } = fakeComments()
        state.pending = [{ id: 3, side: 'new', line: 2 }, { id: 4, side: 'old', line: 2 }]
        const wrapper = mountMarkdown({ lineComments: comments })
        await settle()

        const pending = wrapper.findAll('[data-testid="rendered-pending-comment"]')
        expect(pending.map(entry => entry.get('[data-testid="rendered-pending-line"]').text())).toEqual(['L2', 'Old L2'])
        expect(pending.map(entry => entry.get('.pending-stub').text())).toEqual(['pending 3', 'pending 4'])
    })

    it('shows the source diff when new commits arrive while a draft stands at a line, and checks the line there', async () => {
        const { comments, state } = fakeComments()
        state.composer = { path: 'README.md', side: 'new', line: 2, text: 'Run the new setup.', revisionKey: 'rev-1', placed: true }
        const wrapper = mountMarkdown({ lineComments: comments })
        await settle()
        expect(wrapper.find('[data-testid="line-composer-rendered"]').exists()).toBe(true)
        expect(wrapper.emitted('update:markdown-view')).toBeUndefined()

        await wrapper.setProps({ file: { ...file, revisionKey: 'rev-2' }, entry: markdownEntry(PUSHED_README) })
        await settle()
        expect(wrapper.emitted('update:markdown-view')).toEqual([['source']])
        expect(comments.place).not.toHaveBeenCalled()

        await wrapper.setProps({ markdownView: 'source' })
        await settle()
        expect(comments.place).toHaveBeenCalledWith('rev-2', false)
        expect(wrapper.get('[data-testid="line-composer-unplaced"]').text()).toBe('composer')
    })

    it('stays in the rendered view when new commits arrive while the draft stands above the file without a line', async () => {
        const { comments, state } = fakeComments()
        state.composer = { path: 'README.md', side: 'new', line: 2, text: 'Run the new setup.', revisionKey: 'rev-1', placed: false }
        const wrapper = mountMarkdown({ lineComments: comments })
        await settle()

        await wrapper.setProps({ file: { ...file, revisionKey: 'rev-2' }, entry: markdownEntry(PUSHED_README) })
        await settle()

        expect(wrapper.emitted('update:markdown-view')).toBeUndefined()
    })

    it('shows the source diff in the source view', async () => {
        const wrapper = mountMarkdown({ markdownView: 'source' })
        await settle()

        expect(wrapper.find('[data-testid="markdown-diff"]').exists()).toBe(false)
        expect(wrapper.find('.d2h-wrapper').exists()).toBe(true)
        expect(wrapper.get('[data-testid="markdown-view-source"]').attributes('aria-pressed')).toBe('true')
    })

    it('lists the threads of the file below the rendered changes', async () => {
        const thread = { threadId: 't-1', filePath: 'README.md', line: 2, status: 'Active', comments: [{ commentId: 'c-1', body: 'Name the setup script.' }] }
        const wrapper = mountMarkdown({ threads: [thread as RetainedThread] })
        await settle()

        expect(wrapper.text()).toContain('Comments on this file')
        expect(wrapper.text()).toContain('Name the setup script.')
    })

    it('offers no switch for a file of another kind', async () => {
        const wrapper = mountSection(fakeComments().comments)
        await settle()

        expect(wrapper.find('[data-testid="markdown-view-switch"]').exists()).toBe(false)
    })
})
