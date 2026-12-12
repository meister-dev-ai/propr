<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <section class="suggested-change" data-testid="suggested-change" aria-label="Suggested change">
        <p class="suggested-change-title">Suggested change</p>
        <div
            v-if="rows"
            class="suggested-change-diff"
            data-testid="suggested-change-diff"
            :data-language="language ?? undefined"
        >
            <div
                v-for="(row, index) in rows"
                :key="index"
                class="suggested-change-row"
                :class="`suggested-change-row--${row.kind}`"
                :data-kind="row.kind"
                data-testid="suggested-change-row"
            >
                <span class="suggested-change-sign" aria-hidden="true">{{ SIGNS[row.kind] }}</span>
                <span class="visually-hidden">{{ LABELS[row.kind] }}</span>
                <code class="suggested-change-line" :class="{ hljs: !!highlighter }" v-html="rowHtml[index]"></code>
            </div>
        </div>
        <template v-else>
            <p v-if="!suggestion.code" class="suggested-change-note" data-testid="suggested-change-deletion">
                Delete the selected lines.
            </p>
            <pre
                v-else
                class="suggested-change-code"
                data-testid="suggested-change-code"
                :data-language="language ?? undefined"
            ><code v-if="highlighted" class="hljs" v-html="highlighted"></code><code v-else>{{ suggestion.code }}</code></pre>
            <p v-if="unchanged" class="suggested-change-note" data-testid="suggested-change-unchanged">
                The commented lines already read like this.
            </p>
        </template>
    </section>
</template>

<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import type { HLJSApi } from 'highlight.js'
import type { SuggestedChange } from '@/features/reviews/postedCommentMarkdown'
import { suggestionLineHtml, suggestionRows, type SuggestionRow } from '@/features/reviews/suggestedChange'
import { highlightCode, highlightLines, languageOfName, languageOfPath, loadHighlighter } from '@/utils/codeHighlighting'

const props = withDefaults(defineProps<{
    suggestion: SuggestedChange
    /** The file of the thread, whose language colours the code. */
    filePath?: string | null
    /** The lines that the change replaces, when the shown diff holds them; the box then shows the change as a diff. */
    replaced?: readonly string[] | null
}>(), { filePath: null, replaced: null })

const SIGNS: Record<SuggestionRow['kind'], string> = { context: ' ', removed: '−', added: '+' }
const LABELS: Record<SuggestionRow['kind'], string> = { context: 'Unchanged line: ', removed: 'Removed line: ', added: 'Added line: ' }

const suggestedLines = computed(() => (props.suggestion.code ? props.suggestion.code.split('\n') : []))
const diffRows = computed(() => (props.replaced ? suggestionRows(props.replaced, suggestedLines.value) : null))
// A change whose lines the commented lines already hold shows as code with a note, because its diff has no change.
const unchanged = computed(() => !!diffRows.value && diffRows.value.every(row => row.kind === 'context'))
const rows = computed(() => (unchanged.value ? null : diffRows.value))

// The language of the file of the thread, or else the language of the code fence. A fence that the provider can apply
// is named `suggestion` and gives no language.
const language = computed(() => languageOfPath(props.filePath) ?? languageOfName(props.suggestion.info))

const highlighter = shallowRef<HLJSApi | null>(null)

watch(language, async (name) => {
    highlighter.value = null
    if (!name) return
    const loaded = await loadHighlighter(name)
    if (language.value === name) highlighter.value = loaded
}, { immediate: true })

// The code stays plain text until the grammar has loaded, and when no grammar exists for the language.
const highlighted = computed(() => {
    const name = language.value
    const code = props.suggestion.code
    return highlighter.value && name && code ? highlightCode(highlighter.value, code, name) : null
})

// The old and the new side of the diff are highlighted apart, each in one pass, so a construct over several lines keeps
// its colour. An unchanged line takes the tokens of the new side. The rows are walked in their order, with the line of
// each side counted along.
const rowHtml = computed(() => {
    const shown = rows.value ?? []
    const hljs = highlighter.value
    const name = language.value
    const tokensOf = (side: SuggestionRow[]) => (hljs && name ? highlightLines(hljs, side.map(row => row.text), name) : null)
    const oldTokens = tokensOf(shown.filter(row => row.kind !== 'added'))
    const newTokens = tokensOf(shown.filter(row => row.kind !== 'removed'))
    let oldLine = 0
    let newLine = 0
    return shown.map((row) => {
        const tokens = row.kind === 'removed' ? oldTokens?.[oldLine] : newTokens?.[newLine]
        if (row.kind !== 'added') oldLine += 1
        if (row.kind !== 'removed') newLine += 1
        return suggestionLineHtml(row.text, tokens ?? null, row.segments, row.kind === 'removed' ? 'del' : 'ins')
    })
})
</script>

<style scoped>
.suggested-change {
    margin: 0.5rem 0;
    padding: 0.5rem 0.65rem 0.6rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-md);
    background: var(--color-accent-soft);
}

.suggested-change .suggested-change-title {
    margin: 0 0 0.4rem;
    font-size: 0.72rem;
    font-weight: 700;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--color-accent);
}

.suggested-change .suggested-change-note {
    margin: 0.4rem 0 0;
    color: var(--color-text);
}

.suggested-change .suggested-change-code,
.suggested-change-diff {
    margin: 0;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: var(--color-bg);
    overflow-x: auto;
}

.suggested-change .suggested-change-code {
    padding: 0.5rem 0.65rem;
}

/* The comment bodies give inline code a background and a padding; the code of the box keeps the background of its frame. */
.suggested-change .suggested-change-code code,
.suggested-change .suggested-change-line {
    padding: 0;
    background: transparent;
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.8rem;
    line-height: 1.45;
    white-space: pre;
}

/* The rows are as wide as the box, or as the longest line when it is wider, so the tint of every row reaches the right
   edge, also while the box scrolls. */
.suggested-change-diff {
    display: grid;
    grid-template-columns: minmax(100%, max-content);
    padding: 0.35rem 0;
}

.suggested-change-row {
    display: flex;
    padding: 0 0.65rem 0 0;
}

.suggested-change-row--removed {
    background: var(--diff-removed-soft);
}

.suggested-change-row--added {
    background: var(--diff-added-soft);
}

.suggested-change-sign {
    flex: 0 0 auto;
    width: 1.6rem;
    color: var(--color-text-muted);
    font-family: 'JetBrains Mono', 'Fira Code', monospace;
    font-size: 0.8rem;
    line-height: 1.45;
    text-align: center;
    user-select: none;
}

.suggested-change-row--removed .suggested-change-sign {
    color: var(--color-danger);
}

.suggested-change-row--added .suggested-change-sign {
    color: var(--color-success);
}

/* An empty line keeps the height of a line. */
.suggested-change .suggested-change-line {
    min-height: 1.45em;
}

.suggested-change-line :deep(ins),
.suggested-change-line :deep(del) {
    border-radius: var(--radius-xs);
    text-decoration: none;
}

.suggested-change-line :deep(ins) {
    background: var(--diff-added-mark);
}

.suggested-change-line :deep(del) {
    background: var(--diff-removed-mark);
}
</style>
