// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { HLJSApi, LanguageFn } from 'highlight.js'
import { closeTags, getLanguage } from 'diff2html/lib/ui/js/highlight.js-helpers.js'

type GrammarLoader = () => Promise<{ default: LanguageFn }>

// The grammars of highlight.js that the console colours code with, by the name that highlight.js gives the language.
// Each grammar is a chunk of its own and loads with the first code in its language.
const GRAMMARS: Record<string, GrammarLoader> = {
    bash: () => import('highlight.js/lib/languages/bash'),
    c: () => import('highlight.js/lib/languages/c'),
    cpp: () => import('highlight.js/lib/languages/cpp'),
    csharp: () => import('highlight.js/lib/languages/csharp'),
    css: () => import('highlight.js/lib/languages/css'),
    go: () => import('highlight.js/lib/languages/go'),
    ini: () => import('highlight.js/lib/languages/ini'),
    java: () => import('highlight.js/lib/languages/java'),
    javascript: () => import('highlight.js/lib/languages/javascript'),
    json: () => import('highlight.js/lib/languages/json'),
    kotlin: () => import('highlight.js/lib/languages/kotlin'),
    markdown: () => import('highlight.js/lib/languages/markdown'),
    php: () => import('highlight.js/lib/languages/php'),
    powershell: () => import('highlight.js/lib/languages/powershell'),
    python: () => import('highlight.js/lib/languages/python'),
    ruby: () => import('highlight.js/lib/languages/ruby'),
    rust: () => import('highlight.js/lib/languages/rust'),
    scss: () => import('highlight.js/lib/languages/scss'),
    sql: () => import('highlight.js/lib/languages/sql'),
    swift: () => import('highlight.js/lib/languages/swift'),
    typescript: () => import('highlight.js/lib/languages/typescript'),
    xml: () => import('highlight.js/lib/languages/xml'),
    yaml: () => import('highlight.js/lib/languages/yaml'),
}

// File extensions that the extension map of diff2html leaves as plain text. Vue components and MSBuild files are
// coloured as markup.
const EXTENSION_LANGUAGES: Record<string, string> = {
    vue: 'xml',
    csproj: 'xml',
    props: 'xml',
    targets: 'xml',
    mts: 'typescript',
    cts: 'typescript',
    cjs: 'javascript',
}

// The grammars that the markup grammar uses for the content of script and style elements.
const EMBEDDED_GRAMMARS: Record<string, string[]> = {
    xml: ['javascript', 'css'],
}

/**
 * The highlight.js name of a language, given by the name of a code fence such as `csharp` or by a file extension such
 * as `cs`. Returns null when the console has no grammar for it.
 */
export function languageOfName(name: string | null | undefined): string | null {
    const key = (name ?? '').trim().toLowerCase()
    if (!key) return null
    if (Object.hasOwn(GRAMMARS, key)) return key
    const language = Object.hasOwn(EXTENSION_LANGUAGES, key) ? EXTENSION_LANGUAGES[key]! : getLanguage(key)
    return Object.hasOwn(GRAMMARS, language) ? language : null
}

/** The highlight.js name of the language of a file, by its extension. Returns null when the console has no grammar for it. */
export function languageOfPath(path: string | null | undefined): string | null {
    const name = path?.split('/').pop() ?? ''
    const dot = name.lastIndexOf('.')
    return dot > 0 ? languageOfName(name.slice(dot + 1)) : null
}

let core: Promise<HLJSApi> | null = null
const highlighters = new Map<string, Promise<HLJSApi | null>>()

// The console uses an instance of its own, so the grammars it registers apply to its own code views only.
function loadCore(): Promise<HLJSApi> {
    core ??= import('highlight.js/lib/core')
        .then(module => module.default.newInstance())
        .catch((error: unknown) => {
            core = null
            throw error
        })
    return core
}

async function registerGrammars(language: string): Promise<HLJSApi> {
    const hljs = await loadCore()
    for (const name of [language, ...(EMBEDDED_GRAMMARS[language] ?? [])]) {
        if (!hljs.getLanguage(name)) hljs.registerLanguage(name, (await GRAMMARS[name]!()).default)
    }
    return hljs
}

/**
 * Loads highlight.js with the grammar of a language. Resolves to null when a chunk cannot be loaded, for example after
 * a deployment replaced it; the code then stays plain, and the next call loads again.
 */
export function loadHighlighter(language: string): Promise<HLJSApi | null> {
    let pending = highlighters.get(language)
    if (!pending) {
        pending = registerGrammars(language).catch(() => {
            highlighters.delete(language)
            return null
        })
        highlighters.set(language, pending)
    }
    return pending
}

/** Highlights code as HTML. highlight.js escapes the text, so the only markup in the result is its own spans. */
export function highlightCode(hljs: HLJSApi, code: string, language: string): string {
    return hljs.highlight(code, { language, ignoreIllegals: true }).value
}

/**
 * Highlights consecutive lines of code in one pass, so that a construct over several lines, such as a block comment or
 * a template string, colours each of its lines. Returns the HTML of each line; a span that continues on the next line
 * is closed at the end of the line and opened again on the next.
 */
export function highlightLines(hljs: HLJSApi, lines: readonly string[], language: string): string[] {
    return closeTags(hljs.highlight(lines.join('\n'), { language, ignoreIllegals: true })).value.split('\n')
}
