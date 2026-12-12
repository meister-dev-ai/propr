// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license information.

import { afterEach, describe, expect, it, vi } from 'vitest'
import { html } from 'diff2html'
import type { DiffLayout } from '@/features/job-protocol/components/JobProtocolDiffViewer.vue'
import { highlightDiff, MAXIMUM_RUN_LENGTH } from '@/features/job-protocol/components/diffHighlighting'
import { loadHighlighter } from '@/utils/codeHighlighting'

// A block comment starts on a context line and ends on a changed line, so both sides need the context of the comment.
const DIFF = [
    '--- a/src/cart.ts',
    '+++ b/src/cart.ts',
    '@@ -1,4 +1,4 @@',
    ' /* The total of the cart',
    '-   before the old discount. */',
    '+   before the new discount. */',
    ' const total = 1',
].join('\n')

// The grammar loads and the highlighting runs in idle time, which takes longer than the default wait of one second
// when the machine is busy.
const WAIT = { timeout: 10_000 }
const containers: HTMLElement[] = []

function draw(diff: string, outputFormat: DiffLayout): HTMLElement {
    const container = document.createElement('div')
    container.innerHTML = html(diff, { outputFormat, drawFileList: false, matching: 'lines' })
    document.body.append(container)
    containers.push(container)
    return container
}

function lineOf(container: HTMLElement, text: string, index = 0): HTMLElement {
    const lines = [...container.querySelectorAll<HTMLElement>('.d2h-code-line-ctn')].filter((line) => line.textContent === text)
    return lines[index]!
}

// Waits until the grammar has loaded and the queue has had time for its slices.
async function settle(): Promise<void> {
    await loadHighlighter('typescript')
    await new Promise((resolve) => setTimeout(resolve, 30))
}

afterEach(() => {
    containers.splice(0).forEach((container) => container.remove())
})

describe('highlightDiff', () => {
    it('colours a block comment over a context line and a changed line in the Unified layout and paints a context line once', async () => {
        const container = draw(DIFF, 'line-by-line')

        highlightDiff(container, 'src/cart.ts')

        await vi.waitFor(() => expect(lineOf(container, 'const total = 1').querySelector('.hljs-keyword')).not.toBeNull(), WAIT)
        const start = lineOf(container, '/* The total of the cart')
        expect(start.querySelectorAll('.hljs-comment')).toHaveLength(1)
        expect(lineOf(container, '   before the old discount. */').querySelector('.hljs-comment')).not.toBeNull()
        expect(lineOf(container, '   before the new discount. */').querySelector('.hljs-comment')).not.toBeNull()
        expect(start.classList.contains('hljs')).toBe(true)
    })

    it('colours the old and the new table of the Split layout', async () => {
        const container = draw(DIFF, 'side-by-side')

        highlightDiff(container, 'src/cart.ts')

        await vi.waitFor(() => expect(lineOf(container, 'const total = 1', 1).querySelector('.hljs-keyword')).not.toBeNull(), WAIT)
        expect(lineOf(container, 'const total = 1', 0).querySelector('.hljs-keyword')).not.toBeNull()
        expect(lineOf(container, '/* The total of the cart', 0).querySelectorAll('.hljs-comment')).toHaveLength(1)
        expect(lineOf(container, '/* The total of the cart', 1).querySelectorAll('.hljs-comment')).toHaveLength(1)
        expect(lineOf(container, '   before the old discount. */').querySelector('.hljs-comment')).not.toBeNull()
        expect(lineOf(container, '   before the new discount. */').querySelector('.hljs-comment')).not.toBeNull()
    })

    it('keeps the word marks of a changed line and its text', async () => {
        const container = draw(DIFF, 'line-by-line')
        const removed = lineOf(container, '   before the old discount. */')
        const added = lineOf(container, '   before the new discount. */')
        expect(removed.querySelector('del')?.textContent).toBe('old')
        expect(added.querySelector('ins')?.textContent).toBe('new')

        highlightDiff(container, 'src/cart.ts')

        await vi.waitFor(() => expect(added.querySelector('.hljs-comment')).not.toBeNull(), WAIT)
        expect(removed.querySelector('del')?.textContent).toBe('old')
        expect(added.querySelector('ins')?.textContent).toBe('new')
        expect(added.querySelector('ins .hljs-comment')?.textContent).toBe('new')
        expect(removed.textContent).toBe('   before the old discount. */')
        expect(added.textContent).toBe('   before the new discount. */')
    })

    it('leaves the rows of inline threads alone and continues the run below them', async () => {
        const container = draw(DIFF, 'line-by-line')
        const startRow = lineOf(container, '/* The total of the cart').closest('tr')!
        const threadRow = document.createElement('tr')
        threadRow.className = 'd2h-inline-thread-row'
        threadRow.innerHTML = '<td colspan="2"><p>const note = 1</p></td>'
        startRow.after(threadRow)

        highlightDiff(container, 'src/cart.ts')

        await vi.waitFor(() => expect(lineOf(container, '   before the new discount. */').querySelector('.hljs-comment')).not.toBeNull(), WAIT)
        expect(threadRow.innerHTML).toBe('<td colspan="2"><p>const note = 1</p></td>')
    })

    it('paints nothing after the work has been stopped', async () => {
        const container = draw(DIFF, 'line-by-line')

        const stop = highlightDiff(container, 'src/cart.ts')
        stop()
        await settle()

        expect(container.querySelector('.hljs')).toBeNull()
    })

    it('leaves a run above the length limit plain and colours the other runs of the diff', async () => {
        const line = `const value = '${'x'.repeat(90)}'`
        const count = Math.ceil(MAXIMUM_RUN_LENGTH / line.length) + 1
        const diff = ['--- a/src/big.ts', '+++ b/src/big.ts', `@@ -1,1 +1,${count + 1} @@`, ' const first = 1',
            ...Array.from({ length: count }, () => `+${line}`), `@@ -5000,1 +${count + 5000},1 @@`, ' const last = 2'].join('\n')
        const container = draw(diff, 'line-by-line')

        highlightDiff(container, 'src/big.ts')

        await vi.waitFor(() => expect(lineOf(container, 'const last = 2').querySelector('.hljs-keyword')).not.toBeNull(), WAIT)
        expect(lineOf(container, 'const first = 1').classList.contains('hljs')).toBe(false)
        expect(lineOf(container, line).classList.contains('hljs')).toBe(false)
    })

    it('does nothing for a file without a grammar', async () => {
        const container = draw(DIFF.replaceAll('src/cart.ts', 'Makefile'), 'line-by-line')

        highlightDiff(container, 'Makefile')
        await settle()

        expect(container.querySelector('.hljs')).toBeNull()
    })
})
