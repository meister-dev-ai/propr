// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { flushPromises } from '@vue/test-utils'
import { useRetainedDiffCache } from '@/features/reviews/composables/useRetainedDiffCache'
import type { RetainedFile } from '@/features/reviews/composables/useRetainedPrData'

describe('useRetainedDiffCache', () => {
  it('keeps a message for a failed load whose error has none, so that the viewer offers a retry', async () => {
    const cache = useRetainedDiffCache(() => () => Promise.reject(new Error('')))
    const file = { filePath: 'src/a.ts', revisionKey: 'rev-1' } as RetainedFile

    cache.ensure(file)
    await flushPromises()

    expect(cache.get(file)).toMatchObject({ loading: false, diff: null, error: 'Failed to load the retained file diff.' })
  })
})
