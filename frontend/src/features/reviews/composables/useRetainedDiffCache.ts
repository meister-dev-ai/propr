// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { shallowReactive } from 'vue'
import type { BrowserFile, ViewerFileDiff } from '@/features/reviews/composables/useRetainedPrData'

/** The load state of one retained file diff. */
export interface RetainedDiffEntry {
    loading: boolean
    diff: ViewerFileDiff | null
    error: string | null
}

export type RetainedDiffLoader = (filePath: string, revisionKey?: string | null) => Promise<ViewerFileDiff | null>

/**
 * Identifies a diff by its normalized path, its revision and the commit it is compared with. A newer revision of a
 * file, or a comparison with another commit, is a new entry.
 */
export function retainedDiffKey(file: BrowserFile): string {
    const path = (file.filePath ?? '').replaceAll('\\', '/').replace(/^\/+/, '')
    return `${path}\u0000${file.revisionKey ?? ''}\u0000${file.compareTo ?? ''}`
}

/**
 * Loads retained file diffs on demand and keeps them, so that scrolling back or narrowing the diff pane to a folder
 * or file does not request a diff again. {@link reset} drops every entry and ignores responses still in flight.
 */
export function useRetainedDiffCache(loader: () => RetainedDiffLoader) {
    const entries = shallowReactive(new Map<string, RetainedDiffEntry>())
    let generation = 0

    async function load(file: BrowserFile, key: string): Promise<void> {
        const started = generation
        const entry = shallowReactive<RetainedDiffEntry>({ loading: true, diff: null, error: null })
        entries.set(key, entry)
        try {
            const diff = await loader()(file.filePath ?? '', file.revisionKey ?? null)
            if (started === generation) entry.diff = diff
        } catch (err) {
            // The diff viewer shows the error and its Retry button only for a non-empty message.
            if (started === generation) entry.error = (err instanceof Error && err.message) || 'Failed to load the retained file diff.'
        } finally {
            if (started === generation) entry.loading = false
        }
    }

    /** Starts loading the file's diff unless it is loaded or loading. */
    function ensure(file: BrowserFile): void {
        if (!file.filePath) return
        const key = retainedDiffKey(file)
        if (!entries.has(key)) void load(file, key)
    }

    /** Loads the file's diff again, for example after a failed request. */
    function retry(file: BrowserFile): void {
        if (!file.filePath) return
        void load(file, retainedDiffKey(file))
    }

    function get(file: BrowserFile): RetainedDiffEntry | undefined {
        return entries.get(retainedDiffKey(file))
    }

    function reset(): void {
        generation++
        entries.clear()
    }

    return { ensure, retry, get, reset }
}

export type RetainedDiffCache = ReturnType<typeof useRetainedDiffCache>
