// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import RetainedFileDiffSection from '@/features/reviews/components/RetainedFileDiffSection.vue'
import type { BrowserReviewMarks } from '@/features/reviews/browserReviewMarks'
import { changeKindOf } from '@/features/reviews/components/changeKind'

function mountHeader(props: Record<string, unknown> = {}) {
    return mount(RetainedFileDiffSection, {
        props: {
            file: { filePath: 'src/cart.ts', revisionKey: 'rev-1', changeType: 'Renamed', isBinary: false },
            entry: null,
            threads: [],
            clientId: 'client-1',
            layout: 'line-by-line',
            collapsed: true,
            ...props,
        },
        global: { stubs: { ProgressOrb: true } },
    })
}

describe('RetainedFileDiffSection header', () => {
    it('shows the change of the file as a letter whose tooltip names the change', () => {
        const kind = mountHeader().get('[data-testid="diff-file-change-type"]')

        expect(kind.text()).toBe('R')
        expect(kind.attributes('title')).toBe('Renamed')
        expect(kind.attributes('aria-label')).toBe('Renamed')
    })

    it('shows the findings and comments as counts whose tooltips name them', () => {
        const wrapper = mountHeader({ findingCount: 1, commentCount: 2 })

        expect(wrapper.get('[data-testid="diff-file-finding-count"]').text()).toBe('1')
        expect(wrapper.get('[data-testid="diff-file-finding-count"]').attributes('title')).toBe('1 finding')
        expect(wrapper.get('[data-testid="diff-file-comment-count"]').text()).toBe('2')
        expect(wrapper.get('[data-testid="diff-file-comment-count"]').attributes('title')).toBe('0 threads, 2 comments')
    })

    it('offers the file at the provider as an icon link with an accessible name', () => {
        const link = mountHeader({ providerUrl: 'https://git.example.com/src/cart.ts' }).get('[data-testid="diff-file-provider-link"]')

        expect(link.attributes('href')).toBe('https://git.example.com/src/cart.ts')
        expect(link.attributes('aria-label')).toBe('Open src/cart.ts at the provider')
        expect(link.text()).toBe('')
    })

    it('keeps the word Reviewed for screen readers beside the checked box', () => {
        const marks: BrowserReviewMarks = { canMark: () => true, isReviewed: () => true, isOutdated: () => false, toggle: () => {} }
        const wrapper = mountHeader({ marks })

        expect(wrapper.get('[data-testid="diff-file-reviewed"]').text()).toBe('Reviewed')
        expect((wrapper.get('[data-testid="review-mark-checkbox"]').element as HTMLInputElement).checked).toBe(true)
    })
})

describe('changeKindOf', () => {
    it('reads the change types of every provider spelling and keeps an unknown one readable', () => {
        expect(changeKindOf('Added')).toEqual({ letter: 'A', label: 'Added', tone: 'added' })
        expect(changeKindOf('deleted')).toEqual({ letter: 'D', label: 'Deleted', tone: 'deleted' })
        expect(changeKindOf('edit')).toEqual({ letter: 'M', label: 'Modified', tone: 'modified' })
        expect(changeKindOf('copied')).toEqual({ letter: 'C', label: 'Copied', tone: 'moved' })
        expect(changeKindOf('typeChanged')).toEqual({ letter: 'T', label: 'TypeChanged', tone: 'other' })
        expect(changeKindOf(null)).toBeNull()
        expect(changeKindOf('  ')).toBeNull()
    })
})
