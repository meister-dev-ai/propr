// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { highlightCode, highlightLines, languageOfName, languageOfPath, loadHighlighter } from '@/utils/codeHighlighting'

function fragment(html: string): HTMLElement {
    const element = document.createElement('div')
    element.innerHTML = html
    return element
}

describe('languageOfPath', () => {
    it('finds the language of a file by its extension', () => {
        expect(languageOfPath('src/cart.ts')).toBe('typescript')
        expect(languageOfPath('src/App.TSX')).toBe('typescript')
        expect(languageOfPath('src/Services/ReviewService.cs')).toBe('csharp')
        expect(languageOfPath('scripts/run.py')).toBe('python')
        expect(languageOfPath('config/app.yml')).toBe('yaml')
    })

    it('colours Vue components and MSBuild files as markup', () => {
        expect(languageOfPath('src/App.vue')).toBe('xml')
        expect(languageOfPath('src/Api/Api.csproj')).toBe('xml')
        expect(languageOfPath('Directory.Build.props')).toBe('xml')
    })

    it('finds no language for a file without an extension or without a grammar', () => {
        expect(languageOfPath('Makefile')).toBeNull()
        expect(languageOfPath('.gitignore')).toBeNull()
        expect(languageOfPath('assets/badge.png')).toBeNull()
        expect(languageOfPath(null)).toBeNull()
    })
})

describe('languageOfName', () => {
    it('accepts the name of a language and a file extension', () => {
        expect(languageOfName('csharp')).toBe('csharp')
        expect(languageOfName('ts')).toBe('typescript')
    })

    it('finds no language for the fence of an applicable suggestion or for a property name of an object', () => {
        expect(languageOfName('suggestion')).toBeNull()
        expect(languageOfName('suggestion:-0+2')).toBeNull()
        expect(languageOfName('constructor')).toBeNull()
        expect(languageOfName('')).toBeNull()
    })
})

describe('loadHighlighter', () => {
    it('loads a grammar once and loads the grammars of scripts and styles with the markup grammar', async () => {
        const first = loadHighlighter('xml')
        expect(loadHighlighter('xml')).toBe(first)

        const hljs = await first
        expect(hljs?.getLanguage('xml')).toBeDefined()
        expect(hljs?.getLanguage('javascript')).toBeDefined()
        expect(hljs?.getLanguage('css')).toBeDefined()
    })
})

describe('highlightLines', () => {
    it('colours each line of a block comment and of a template string over several lines', async () => {
        const hljs = (await loadHighlighter('typescript'))!
        const lines = highlightLines(hljs, ['/* The total', '   before taxes. */', 'const text = `one', '${two} three`', 'const x = 1'], 'typescript')

        expect(lines).toHaveLength(5)
        expect(fragment(lines[1]!).querySelector('.hljs-comment')?.textContent).toBe('   before taxes. */')
        expect(fragment(lines[3]!).querySelector('.hljs-string')?.textContent).toBe('${two} three`')
        expect(fragment(lines[4]!).querySelector('.hljs-keyword')?.textContent).toBe('const')
        expect(lines.map((line) => fragment(line).textContent)).toEqual(['/* The total', '   before taxes. */', 'const text = `one', '${two} three`', 'const x = 1'])
    })
})

describe('highlightCode', () => {
    it('escapes the text of the code', async () => {
        const hljs = (await loadHighlighter('csharp'))!
        const html = highlightCode(hljs, 'var text = "<script>";', 'csharp')

        expect(html).toContain('&lt;script&gt;')
        expect(fragment(html).querySelector('script')).toBeNull()
        expect(fragment(html).querySelector('.hljs-keyword')?.textContent).toBe('var')
    })
})
