<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <div v-if="parts.length === 1 && parts[0]!.kind === 'html'" v-html="parts[0]!.html"></div>
    <div v-else>
        <template v-for="(part, index) in parts" :key="index">
            <div v-if="part.kind === 'html'" v-html="part.html"></div>
            <SuggestedChangeBox
                v-else
                :suggestion="part.suggestion"
                :file-path="filePath"
                :replaced="replacedBy(part.suggestion)"
            />
        </template>
    </div>
</template>

<script setup lang="ts">
import { computed, inject } from 'vue'
import type { RenderedComment, SuggestedChange } from '@/features/reviews/postedCommentMarkdown'
import { DIFF_LINES, replacedLines, replacedRange } from '@/features/reviews/suggestedChange'
import SuggestedChangeBox from './SuggestedChangeBox.vue'

const props = withDefaults(defineProps<{
    /** The rendered comment, whose suggested changes stand in boxes of their own. */
    comment?: RenderedComment | null
    /** The file of the thread, whose language colours the suggested changes. */
    filePath?: string | null
    /** The line of the thread on the new side, and for a range its last line. */
    line?: number | null
    /** The first line of a range of the thread. */
    startLine?: number | null
}>(), { comment: null, filePath: null, line: null, startLine: null })

// The diff section of the file provides the lines of the shown diff. Outside a diff, such as in the Conversation tab,
// the replaced lines are unknown and a suggested change shows as code.
const diffLines = inject(DIFF_LINES, null)

function replacedBy(suggestion: SuggestedChange): string[] | null {
    const lines = diffLines?.value
    return lines ? replacedLines(replacedRange(suggestion.info, { line: props.line, startLine: props.startLine }), lines) : null
}

const parts = computed(() => props.comment?.parts ?? [])
</script>
