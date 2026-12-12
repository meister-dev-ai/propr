// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license information.

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import { html } from 'diff2html'
import JobProtocolDiffViewer from '@/features/job-protocol/components/JobProtocolDiffViewer.vue'
import type { components } from '@/types'

type FileDiffDto = components['schemas']['FileDiffDto']

function createDiff(overrides: Partial<FileDiffDto> = {}): FileDiffDto {
    return {
        filePath: 'src/Services/ReviewService.cs',
        unifiedDiff: 'diff --git a/src/Foo.cs b/src/Foo.cs\n@@ -1,1 +1,2 @@\n+added\n-removed',
        changeType: 'Modified',
        isBinary: false,
        originalPath: null,
        availability: 'Available',
        availabilityMessage: null,
        ...overrides,
    } as FileDiffDto
}

// The markup that the double of diff2html draws into the container, or null for none.
let drawnHtml: string | null = null

function createUiDouble() {
    return {
        draw: vi.fn(() => {
            if (drawnHtml !== null && lastContainer) lastContainer.innerHTML = drawnHtml
        }),
        syntaxHighlight: vi.fn(),
    }
}

let lastUi: ReturnType<typeof createUiDouble> | null = null
let lastCallOptions: unknown = null
let lastContainer: HTMLElement | null = null
let lastDiffContent: string | null = null

vi.mock('diff2html/lib/ui/js/diff2html-ui-base.js', () => ({
    // vitest 4: `new Diff2HtmlUI()` requires the impl to be a function/class, not an arrow.
    Diff2HtmlUI: vi.fn().mockImplementation(function (container: HTMLElement, diff: string, options: unknown) {
        lastUi = createUiDouble()
        lastCallOptions = options
        lastContainer = container
        lastDiffContent = diff
        return lastUi
    }),
}))

describe('JobProtocolDiffViewer', () => {
    beforeEach(() => {
        lastUi = null
        lastCallOptions = null
        lastContainer = null
        lastDiffContent = null
        drawnHtml = null
    })

    afterEach(() => {
        vi.clearAllMocks()
    })

    it('renders unified diff content when availability is Available', async () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()
        expect(wrapper.find('[data-testid="diff-viewer"]').exists()).toBe(true)
        expect(wrapper.find('[data-testid="diff-binary"]').exists()).toBe(false)
        expect(wrapper.find('[data-testid="diff-error"]').exists()).toBe(false)
    })

    it('shows a binary file fallback when availability is Binary', () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff({
                    isBinary: true,
                    availability: 'Binary',
                    unifiedDiff: '',
                    availabilityMessage: 'Binary files do not have a renderable diff.',
                }),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        expect(wrapper.find('[data-testid="diff-binary"]').exists()).toBe(true)
        expect(wrapper.find('[data-testid="diff-binary"]').text()).toContain('Binary file')
        expect(wrapper.find('[data-testid="diff-viewer"]').exists()).toBe(false)
    })

    it('shows a no-file fallback when no file is associated with the protocol pass', () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: null,
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        expect(wrapper.find('[data-testid="diff-no-file"]').exists()).toBe(true)
        expect(wrapper.find('[data-testid="diff-no-file"]').text()).toContain('No file associated')
    })

    it('shows a provider-unavailable fallback when diffError is set', () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diffError: 'SCM unreachable',
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        expect(wrapper.find('[data-testid="diff-error"]').exists()).toBe(true)
        expect(wrapper.find('[data-testid="diff-error"]').text()).toContain('SCM unreachable')
    })

    it('shows a not-found fallback when availability is NotFound', () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff({
                    availability: 'NotFound',
                    availabilityMessage: 'File was not found in PR.',
                    unifiedDiff: '',
                }),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        expect(wrapper.find('[data-testid="diff-error"]').exists()).toBe(true)
        expect(wrapper.find('[data-testid="diff-error"]').text()).toContain('File was not found in PR')
    })

    it('shows the file path header above the diff viewer', async () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()
        const header = wrapper.find('[data-testid="diff-file-path"]')
        expect(header.exists()).toBe(true)
        expect(header.text()).toContain('src/Services/ReviewService.cs')
    })

    it('renders with line-by-line output format by default', async () => {
        mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()
        expect(lastCallOptions).toBeTruthy()
        const options = lastCallOptions as { outputFormat?: string } | null
        expect(options?.outputFormat).toBe('line-by-line')
    })

    it('switches to side-by-side output when the split button is clicked', async () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()

        const splitButton = wrapper.find('[data-testid="diff-mode-side-by-side"]')
        expect(splitButton.exists()).toBe(true)
        await splitButton.trigger('click')
        await nextTick()
        await nextTick()

        const options = lastCallOptions as { outputFormat?: string } | null
        expect(options?.outputFormat).toBe('side-by-side')
    })

    it('applies the d2h-dark-color-scheme class for the dark theme', async () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()
        expect(wrapper.find('.d2h-dark-color-scheme').exists()).toBe(true)
    })

    it('passes a real multi-hunk unified diff to diff2html verbatim, without client-side pre-processing', async () => {
        // A true unified diff as emitted server-side: "---"/"+++" headers and two separate "@@" hunks
        // (the changes are far enough apart that the 3-line context windows do not merge).
        const unifiedDiff = [
            '--- a/src/Sample.cs',
            '+++ b/src/Sample.cs',
            '@@ -12,7 +12,7 @@',
            ' L12',
            ' L13',
            ' L14',
            '-L15',
            '+L15-CHANGED',
            ' L16',
            ' L17',
            ' L18',
            '@@ -42,7 +42,7 @@',
            ' L42',
            ' L43',
            ' L44',
            '-L45',
            '+L45-CHANGED',
            ' L46',
            ' L47',
            ' L48',
        ].join('\n')

        mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff({ unifiedDiff }),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()

        // The defensive hunk-header synthesis must not fire for a real unified diff: the payload
        // reaches diff2html unchanged, with both "@@" hunk headers preserved.
        expect(lastDiffContent).toBe(unifiedDiff)
        expect((lastDiffContent ?? '').match(/^@@ /gm)?.length).toBe(2)
    })

    it('does not inject inline-thread rows or render the thread slot when no inlineThreads are passed', async () => {
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            slots: {
                // A thread slot is provided but must never render without anchored threads.
                thread: '<div class="should-not-render" />',
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()

        // No DOM post-processing for the default (no-threads) caller: behavior is unchanged.
        expect(wrapper.find('.d2h-inline-thread-row').exists()).toBe(false)
        expect(wrapper.find('.should-not-render').exists()).toBe(false)
        // The off-diff host stays empty.
        expect(wrapper.find('.diff-inline-thread-host').element.children.length).toBe(0)
    })

    it('configures diff2html with large-diff protection options', async () => {
        mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff(),
            },
            global: {
                stubs: {
                    ProgressOrb: { template: '<div class="orb-stub" />' },
                },
            },
        })

        await nextTick()
        await nextTick()
        const options = lastCallOptions as { diffMaxChanges?: number; diffMaxLineLength?: number } | null
        expect(options?.diffMaxChanges).toBe(5000)
        expect(options?.diffMaxLineLength).toBe(1000)
    })

    it('gives each pair of Split rows the height of the taller row while lines wrap', async () => {
        // Two sides of two rows each. The rows report the heights in their data attribute, as wrapped lines would.
        const side = (first: number, second: number) =>
            `<div class="d2h-file-side-diff"><table class="d2h-diff-table"><tbody><tr data-height="${first}"></tr><tr data-height="${second}"></tr></tbody></table></div>`
        drawnHtml = side(20, 60) + side(40, 20)
        const bounds = vi.spyOn(HTMLTableRowElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLTableRowElement) {
            return { height: Number(this.dataset.height) } as DOMRect
        })
        try {
            const wrapper = mount(JobProtocolDiffViewer, {
                props: { fileResultId: 'file-result-1', diff: createDiff(), layout: 'side-by-side', wrap: true },
                global: { stubs: { ProgressOrb: { template: '<div class="orb-stub" />' } } },
            })
            await nextTick()
            await nextTick()
            const heights = () => wrapper.findAll('tr').map(row => (row.element as HTMLElement).style.height)

            expect(wrapper.classes()).toContain('diff-wrap')
            expect(heights()).toEqual(['40px', '60px', '40px', '60px'])

            await wrapper.setProps({ wrap: false })
            await nextTick()
            expect(wrapper.classes()).not.toContain('diff-wrap')
            expect(heights()).toEqual(['', '', '', ''])
            wrapper.unmount()
        } finally {
            bounds.mockRestore()
        }
    })

    it('colours the drawn diff by the language of the file and keeps its inline threads', async () => {
        const unifiedDiff = '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -1,2 +1,3 @@\n /* The total\n+   of the cart. */\n const total = 1'
        drawnHtml = html(unifiedDiff, { outputFormat: 'line-by-line', drawFileList: false, matching: 'lines' })
        const wrapper = mount(JobProtocolDiffViewer, {
            props: {
                fileResultId: 'file-result-1',
                diff: createDiff({ filePath: 'src/cart.ts', unifiedDiff }),
                inlineThreads: [{ id: 'thread-1', line: 2, payload: null }],
            },
            slots: { thread: '<div class="thread-body">const note = 1</div>' },
            global: { stubs: { ProgressOrb: { template: '<div class="orb-stub" />' } } },
        })
        await nextTick()
        await nextTick()
        const line = (text: string) => wrapper.findAll('.d2h-code-line-ctn').find(element => element.element.textContent === text)!

        await vi.waitFor(() => expect(line('const total = 1').find('.hljs-keyword').exists()).toBe(true))
        expect(line('   of the cart. */').find('.hljs-comment').exists()).toBe(true)
        expect(wrapper.emitted('update:anchoredIds')?.at(-1)).toEqual([['thread-1']])
        expect(wrapper.get('.d2h-inline-thread-row .thread-body').html()).toBe('<div class="thread-body">const note = 1</div>')
        wrapper.unmount()
    })

    describe('threads on both sides and comments on lines', () => {
        // Context 38, removed 39, added 39, context 40 on both sides.
        const unifiedDiff = '--- a/src/cart.ts\n+++ b/src/cart.ts\n@@ -38,3 +38,3 @@\n   const subtotal = 1\n-  return subtotal\n+  return subtotal - discount\n }'

        function mountDiff(layout: 'line-by-line' | 'side-by-side', props: Record<string, unknown>) {
            drawnHtml = html(unifiedDiff, { outputFormat: layout, drawFileList: false, matching: 'lines' })
            return mount(JobProtocolDiffViewer, {
                attachTo: document.body,
                props: { fileResultId: 'file-result-1', diff: createDiff({ filePath: 'src/cart.ts', unifiedDiff }), layout, ...props },
                slots: { thread: '<template #thread="{ thread }"><div class="thread-body">{{ thread.id }}</div></template>' },
                global: { stubs: { ProgressOrb: { template: '<div class="orb-stub" />' } } },
            })
        }

        async function settle() {
            await nextTick()
            await nextTick()
            await nextTick()
        }

        /** The text of the row before each inline-thread row of a table, with the id of its thread. */
        function placements(table: Element): string[] {
            return [...table.querySelectorAll('.d2h-inline-thread-row:not(.d2h-inline-thread-spacer)')]
                .map(row => `${row.previousElementSibling?.querySelector('.d2h-code-line-ctn')?.textContent?.trim()} → ${row.textContent?.trim()}`)
        }

        it('places a thread on the old side below its removed line in the Unified layout', async () => {
            const wrapper = mountDiff('line-by-line', {
                inlineThreads: [
                    { id: 'old-39', line: 39, side: 'old', payload: null },
                    { id: 'new-39', line: 39, payload: null },
                ],
            })
            await settle()

            expect(placements(wrapper.get('.d2h-diff-tbody').element).sort()).toEqual([
                'return subtotal - discount → new-39',
                'return subtotal → old-39',
            ])
            expect(wrapper.emitted('update:anchoredIds')?.at(-1)).toEqual([['old-39', 'new-39']])
            wrapper.unmount()
        })

        it('places a thread on the old side in the old table of the Split layout with a spacer in the new table', async () => {
            const wrapper = mountDiff('side-by-side', { inlineThreads: [{ id: 'old-39', line: 39, side: 'old', payload: null }] })
            await settle()
            const [oldTable, newTable] = wrapper.findAll('.d2h-diff-tbody')

            expect(placements(oldTable!.element)).toEqual(['return subtotal → old-39'])
            expect(newTable!.findAll('.d2h-inline-thread-spacer')).toHaveLength(1)
            wrapper.unmount()
        })

        it('shows the threads of both sides below the same pair of rows of the Split layout side by side', async () => {
            const wrapper = mountDiff('side-by-side', {
                inlineThreads: [
                    { id: 'new-39', line: 39, payload: null },
                    { id: 'old-39', line: 39, side: 'old', payload: null },
                    { id: 'new-40', line: 40, payload: null },
                ],
            })
            await settle()
            const [oldTable, newTable] = wrapper.findAll('.d2h-diff-tbody')
            const injected = (table: typeof oldTable) => table!.findAll('tr').flatMap((row, index) =>
                row.classes('d2h-inline-thread-row') ? [`${index} ${row.classes('d2h-inline-thread-spacer') ? 'spacer' : row.text()}`] : [])

            expect(injected(oldTable)).toEqual(['3 old-39', '5 spacer'])
            expect(injected(newTable)).toEqual(['3 new-39', '5 new-40'])
            wrapper.unmount()
        })

        it('anchors a thread with a text only at a line with that text', async () => {
            const wrapper = mountDiff('line-by-line', {
                inlineThreads: [
                    { id: 'same', line: 39, text: '  return subtotal - discount', payload: null },
                    { id: 'changed', line: 40, text: '  return subtotal', payload: null },
                ],
            })
            await settle()

            expect(wrapper.emitted('update:anchoredIds')?.at(-1)).toEqual([['same']])
            wrapper.unmount()
        })

        it('anchors a thread with the texts of a range only where every line of the range holds its text', async () => {
            const wrapper = mountDiff('line-by-line', {
                inlineThreads: [
                    { id: 'same', line: 39, text: '  return subtotal - discount', rangeTexts: ['  const subtotal = 1', '  return subtotal - discount'], payload: null },
                    { id: 'first-changed', line: 39, text: '  return subtotal - discount', rangeTexts: ['  const subtotal = 2', '  return subtotal - discount'], payload: null },
                ],
            })
            await settle()

            expect(wrapper.emitted('update:anchoredIds')?.at(-1)).toEqual([['same']])
            wrapper.unmount()
        })

        it('offers a button at the line number of the row under the pointer that reports the line', async () => {
            const wrapper = mountDiff('side-by-side', { lineComments: true })
            await settle()
            const oldRows = wrapper.findAll('.d2h-diff-tbody')[0]!.findAll('tr')
            expect(wrapper.get('[data-testid="diff-line-comment"]').isVisible()).toBe(false)

            // The context line on the old side is posted on the new side with both lines.
            await oldRows[3]!.find('.d2h-code-line-ctn').trigger('mouseover')
            const button = oldRows[3]!.find('[data-testid="diff-line-comment"]')
            expect(button.attributes('aria-label')).toBe('Comment on line 40')
            await button.trigger('click')
            expect(wrapper.emitted('comment-line')?.at(-1)).toEqual([{ side: 'new', line: 40, oldLine: 40, text: '}' }])

            await oldRows[2]!.find('.d2h-code-line-ctn').trigger('mouseover')
            expect(oldRows[2]!.find('[data-testid="diff-line-comment"]').attributes('aria-label')).toBe('Comment on old line 39')

            // A hunk header takes no comment.
            await oldRows[0]!.find('td:last-child').trigger('mouseover')
            expect(wrapper.find('[data-testid="diff-line-comment"]').isVisible()).toBe(false)
            wrapper.unmount()
        })

        it('offers no button without comments on lines', async () => {
            const wrapper = mountDiff('line-by-line', {})
            await settle()

            await wrapper.findAll('.d2h-code-line-ctn')[0]!.trigger('mouseover')
            expect(wrapper.find('[data-testid="diff-line-comment"]').exists()).toBe(false)
            wrapper.unmount()
        })
    })
})

