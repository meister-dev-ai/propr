// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { diffArrays, diffWords, diffWordsWithSpace } from 'diff'
import type { BrowserFile } from '@/features/reviews/composables/useRetainedPrData'
import { isRelativeAddress, markdownFences } from '@/features/reviews/postedCommentMarkdown'
import type { DiffHunkLine, DiffHunk } from '@/features/reviews/unifiedDiff'

/** The extensions of the Markdown files whose diff the Changes tab renders. */
const MARKDOWN_EXTENSIONS = new Set(['md', 'markdown', 'mdown', 'mkd', 'mkdn', 'mdwn'])

/** Whether the file is a Markdown file, by its extension. */
export function isMarkdownPath(path: string | null | undefined): boolean {
    const name = path?.replaceAll('\\', '/').split('/').pop() ?? ''
    const dot = name.lastIndexOf('.')
    return dot > 0 && MARKDOWN_EXTENSIONS.has(name.slice(dot + 1).toLowerCase())
}

/**
 * A diff larger than this many characters shows as source. Rendering, sanitizing and comparing a document of that size
 * takes long enough to hold up the page, and so many changed lines read better in the source diff.
 */
export const MAXIMUM_RENDERED_DIFF = 200_000

/** One changed part of a Markdown file: the source of the part before and after the change, and its lines. */
export interface MarkdownPart {
    before: string
    after: string
    /** The first and the last line of the part on the new side, or null for a part that only removes lines. */
    newLines: { first: number, last: number } | null
    /** The first and the last line of the part on the old side, or null for a part that only adds lines. */
    oldLines: { first: number, last: number } | null
}

function lineRange(numbers: (number | null)[]): { first: number, last: number } | null {
    const present = numbers.filter((number): number is number => number !== null)
    return present.length > 0 ? { first: present[0]!, last: present[present.length - 1]! } : null
}

function isBlank(line: string | undefined): boolean {
    return line !== undefined && line.trim() === ''
}

/**
 * The source of one side of a part. A part that starts inside a code block, such as text appended after the last code
 * block of a README, holds the closing fence of that block, and the parser takes that fence for an opening fence: the
 * code before it shows as text and the rest of the part as code. The side then ends inside a code block. A fence with an
 * info string, such as ```sh, opens a block. Whether a fence without one opens or closes a block follows from the lines
 * around it, because a Markdown file usually has a blank line on the outer side of a fence and a line of code on the
 * inner side: a line that is not blank before the fence, or none, and a blank line after it, or none, mark the closing
 * fence. The side then starts with an opening fence of the same kind, so the code before the closing fence shows as
 * code. A side that starts at the first line of the file starts outside every code block.
 */
function sideSource(lines: readonly string[], startsFile: boolean): string {
    const source = lines.join('\n')
    if (startsFile) return source
    const fences = markdownFences(source)
    const first = fences[0]
    if (!first?.topLevel || first.info || fences.every(fence => fence.closed)) return source
    const before = lines[first.line - 1]
    const after = lines[first.line + 1]
    const closing = !isBlank(before) && (after === undefined || isBlank(after))
    return closing ? `${first.markup}\n${source}` : source
}

function partOf(lines: readonly DiffHunkLine[]): MarkdownPart {
    const oldSide = lines.filter(line => line.oldLine !== null)
    const newSide = lines.filter(line => line.newLine !== null)
    return {
        before: sideSource(oldSide.map(line => line.text), oldSide[0]?.oldLine === 1),
        after: sideSource(newSide.map(line => line.text), newSide[0]?.newLine === 1),
        newLines: lineRange(lines.map(line => line.newLine)),
        oldLines: lineRange(lines.map(line => line.oldLine)),
    }
}

/** The changed parts of a Markdown file, one per hunk of its diff. */
export function markdownParts(hunks: readonly DiffHunk[]): MarkdownPart[] {
    return hunks.map(hunk => partOf(hunk.lines))
}

/**
 * Whether the parts hold the whole file: the diff of an added or a deleted file is one hunk that adds or removes every
 * line. The parts of another diff hold the changed lines and some lines around them.
 */
export function holdsWholeFile(hunks: readonly DiffHunk[]): boolean {
    const [hunk, ...others] = hunks
    return !!hunk && others.length === 0
        && (hunk.lines.every(line => line.kind === 'added') || hunk.lines.every(line => line.kind === 'removed'))
}

/** The classes of the marks that the comparison adds. The sanitizer removes every class of the rendered Markdown. */
export const MARK_CLASSES = { added: 'md-diff-added', removed: 'md-diff-removed', unchanged: 'md-diff-unchanged' } as const

// Elements whose children are blocks or rows. The white space between their children carries no content.
const CONTAINERS = new Set(['TABLE', 'THEAD', 'TBODY', 'TFOOT', 'TR', 'OL', 'UL', 'BLOCKQUOTE'])

// The most edits that one comparison of blocks or of words looks for. A comparison that needs more marks the whole
// block as removed and added, so a rewritten document does not hold up the page.
const MAXIMUM_BLOCK_EDITS = 500
const MAXIMUM_WORD_EDITS = 1000

type Kind = 'added' | 'removed'

interface Pair {
    before: Node | null
    after: Node | null
    /** True when both nodes hold the same HTML. */
    same: boolean
}

function isElement(node: Node | null): node is Element {
    return node?.nodeType === Node.ELEMENT_NODE
}

function isText(node: Node | null): node is Text {
    return node?.nodeType === Node.TEXT_NODE
}

function htmlOf(node: Node): string {
    return isElement(node) ? node.outerHTML : `#text:${node.textContent ?? ''}`
}

function childrenOf(parent: Node, blocks = isElement(parent) && CONTAINERS.has(parent.tagName)): Node[] {
    const children = [...parent.childNodes]
    return blocks ? children.filter(child => !isText(child) || (child.textContent ?? '').trim() !== '') : children
}

// The first cell of a table row usually names the row. It pairs a changed row with the row of the same name, also when
// a row was inserted above it, so the comparison of the cells compares the corresponding entries.
function keyOf(node: Node): string {
    if (isElement(node) && node.tagName === 'TR') {
        const name = node.firstElementChild?.textContent?.trim()
        if (name) return `row:${name}`
    }
    return htmlOf(node)
}

/**
 * Pairs the children of two elements. Children with the same key are pairs; within a run of changed children, the
 * removed and the added children are paired by position, and the children left over stand alone.
 */
function pairs(before: Node[], after: Node[]): Pair[] {
    const changes = diffArrays(before.map(keyOf), after.map(keyOf), { maxEditLength: MAXIMUM_BLOCK_EDITS })
    if (!changes) {
        return [...before.map(node => ({ before: node, after: null, same: false })), ...after.map(node => ({ before: null, after: node, same: false }))]
    }
    const result: Pair[] = []
    let oldIndex = 0
    let newIndex = 0
    let removed: Node[] = []
    let added: Node[] = []
    const flush = () => {
        for (let offset = 0; offset < Math.max(removed.length, added.length); offset += 1) {
            result.push({ before: removed[offset] ?? null, after: added[offset] ?? null, same: false })
        }
        removed = []
        added = []
    }
    for (const change of changes) {
        const count = change.count ?? change.value.length
        if (change.removed) {
            removed.push(...before.slice(oldIndex, oldIndex + count))
            oldIndex += count
        } else if (change.added) {
            added.push(...after.slice(newIndex, newIndex + count))
            newIndex += count
        } else {
            flush()
            for (let offset = 0; offset < count; offset += 1) {
                const oldNode = before[oldIndex + offset]!
                const newNode = after[newIndex + offset]!
                result.push({ before: oldNode, after: newNode, same: htmlOf(oldNode) === htmlOf(newNode) })
            }
            oldIndex += count
            newIndex += count
        }
    }
    flush()
    return result
}

function attributesOf(element: Element): string[] {
    return [...element.attributes].filter(attribute => attribute.name !== 'id').map(attribute => `${attribute.name}=${attribute.value}`).sort()
}

// Two elements are compared child by child when they are the same element with the same attributes. Table cells are
// compared whatever their attributes, such as a changed alignment.
function sameShape(before: Element, after: Element): boolean {
    if (before.tagName !== after.tagName) return false
    if (before.tagName === 'TD' || before.tagName === 'TH') return true
    return attributesOf(before).join('\n') === attributesOf(after).join('\n')
}

/**
 * Formatting a word splits the text of its element into several nodes. When one side holds a single text node and the
 * other side starts or ends with the same text, the single text node is split at the same places, so that the text
 * around a newly bold word stays unchanged.
 */
function splitAtFormatting(text: Text, formatted: Node[]): Node[] {
    const value = text.data
    const first = formatted[0]
    const last = formatted[formatted.length - 1]
    const prefix = isText(first) && value.startsWith(first.data) ? first.data.length : 0
    const suffix = isText(last) && last !== first && value.slice(prefix).endsWith(last.data) ? last.data.length : 0
    if (prefix === 0 && suffix === 0) return [text]
    const end = value.length - suffix
    return [value.slice(0, prefix), value.slice(prefix, end), value.slice(end)]
        .filter(part => part.length > 0)
        .map(part => text.ownerDocument.createTextNode(part))
}

function alignedChildren(before: Element, after: Element): [Node[], Node[]] {
    const oldChildren = childrenOf(before)
    const newChildren = childrenOf(after)
    const [oldOnly] = oldChildren
    const [newOnly] = newChildren
    if (oldChildren.length === 1 && isText(oldOnly) && newChildren.length > 1) return [splitAtFormatting(oldOnly, newChildren), newChildren]
    if (newChildren.length === 1 && isText(newOnly) && oldChildren.length > 1) return [oldChildren, splitAtFormatting(newOnly, oldChildren)]
    return [oldChildren, newChildren]
}

/**
 * A copy of the node whose text is marked as added or removed. An element without children, such as an image, carries
 * the class of the mark. White space between blocks carries no content and stays unmarked; in a code block, white space
 * such as an indentation is content and carries a mark.
 */
function marked(node: Node, kind: Kind, code = false): Node {
    const document = node.ownerDocument!
    if (isElement(node)) {
        const copy = node.cloneNode(false) as Element
        // A removed element and its added counterpart can carry the same id.
        if (kind === 'removed') copy.removeAttribute('id')
        const children = [...node.childNodes]
        if (children.length === 0) copy.classList.add(MARK_CLASSES[kind])
        for (const child of children) copy.append(marked(child, kind, code || node.tagName === 'PRE'))
        return copy
    }
    if (!isText(node) || node.data === '' || (!code && node.data.trim() === '')) return node.cloneNode(true)
    const mark = document.createElement(kind === 'added' ? 'ins' : 'del')
    mark.className = MARK_CLASSES[kind]
    mark.textContent = node.data
    return mark
}

function markedWords(before: Text, after: Text, code: boolean): Node[] {
    const document = after.ownerDocument
    const options = { maxEditLength: MAXIMUM_WORD_EDITS }
    const changes = code ? diffWordsWithSpace(before.data, after.data, options) : diffWords(before.data, after.data, options)
    if (!changes) return [marked(before, 'removed', code), marked(after, 'added', code)]
    return changes.map((change) => {
        const text = document.createTextNode(change.value)
        return change.added || change.removed ? marked(text, change.added ? 'added' : 'removed', code) : text
    })
}

/** The nodes that show a pair: a copy of an unchanged node, a merged copy of a changed element, or both nodes marked. */
function merged(pair: Pair, code: boolean): Node[] {
    const { before, after } = pair
    if (pair.same && after) return [after.cloneNode(true)]
    if (isElement(before) && isElement(after) && sameShape(before, after)) {
        const copy = after.cloneNode(false) as Element
        const [oldChildren, newChildren] = alignedChildren(before, after)
        const inCode = code || after.tagName === 'PRE'
        for (const child of pairs(oldChildren, newChildren)) copy.append(...merged(child, inCode))
        return [copy]
    }
    if (isText(before) && isText(after)) return markedWords(before, after, code)
    return [before && marked(before, 'removed', code), after && marked(after, 'added', code)].filter((node): node is Node => node !== null)
}

const MARK_SELECTOR = `.${MARK_CLASSES.added}, .${MARK_CLASSES.removed}`

function holdsMark(node: Node): boolean {
    return isElement(node) && (node.matches(MARK_SELECTOR) || node.querySelector(MARK_SELECTOR) !== null)
}

function parsed(inert: Document, html: string): Element {
    const container = inert.createElement('div')
    container.innerHTML = html
    return container
}

/** The comparison of two renderings of Markdown, with the changes marked. */
export interface RenderedComparison {
    html: string
    /** False when the comparison marks nothing, such as after a change of white space alone. */
    changed: boolean
}

/** Resolves a relative address of a link or an image on the old or the new side of the diff; null removes it. */
export type SideAddressResolver = (side: 'old' | 'new', address: string, kind: 'link' | 'image') => string | null

function isRelative(address: string): boolean {
    return !address.startsWith('#') && isRelativeAddress(address)
}

// A removed image carries the class of the mark. A link is removed when the marks of removed text hold all of its text.
function removedSide(element: Element): boolean {
    if (element.tagName === 'IMG') return element.classList.contains(MARK_CLASSES.removed)
    if (!element.querySelector(`.${MARK_CLASSES.removed}`) || element.querySelector(`.${MARK_CLASSES.added}`)) return false
    const rest = element.cloneNode(true) as Element
    rest.querySelectorAll(`.${MARK_CLASSES.removed}`).forEach(mark => mark.remove())
    return (rest.textContent ?? '').trim() === ''
}

/**
 * Resolves the relative addresses of the compared rendering. Both renderings keep their relative addresses, so that an
 * unchanged image or link compares as unchanged. A removed image or link then points to the file at the commit of the
 * old side, and every other one to the file at the commit of the new side.
 */
function resolveAddresses(result: Element, resolve: SideAddressResolver): void {
    for (const element of result.querySelectorAll('img[src], a[href]')) {
        const attribute = element.tagName === 'IMG' ? 'src' : 'href'
        const address = element.getAttribute(attribute) ?? ''
        if (!isRelative(address)) continue
        const resolved = resolve(removedSide(element) ? 'old' : 'new', address, element.tagName === 'IMG' ? 'image' : 'link')
        if (resolved) element.setAttribute(attribute, resolved)
        else element.removeAttribute(attribute)
    }
}

/**
 * Compares two renderings of Markdown, each sanitized HTML, and returns one rendering with the changes marked. Blocks
 * that both renderings hold are paired first. A changed block of the same element is compared child by child, so a
 * changed word in a paragraph, a list item or a table cell is marked in place: an added word in an `ins` element and a
 * removed word in a `del` element. A block that only one side holds is marked as a whole, and an unchanged block
 * carries a class of its own. The comparison works in a document without a browsing context, which loads no image.
 * With a resolver, the relative addresses of links and images in the result point to the file at the commit of their
 * side.
 */
export function compareRenderedMarkdown(beforeHtml: string, afterHtml: string, resolve?: SideAddressResolver): RenderedComparison {
    const inert = document.implementation.createHTMLDocument('')
    const result = inert.createElement('div')
    let changed = false
    for (const pair of pairs(childrenOf(parsed(inert, beforeHtml), true), childrenOf(parsed(inert, afterHtml), true))) {
        const nodes = merged(pair, false)
        // A block whose comparison marks nothing, such as a paragraph with its line breaks moved, counts as unchanged.
        if (nodes.some(holdsMark)) changed = true
        else nodes.forEach(node => isElement(node) && node.classList.add(MARK_CLASSES.unchanged))
        result.append(...nodes)
    }
    if (resolve) resolveAddresses(result, resolve)
    return { html: result.innerHTML, changed }
}

/** The views of the diff of a Markdown file: its changes in the rendered text, the rendered text after the change, or the source diff. */
export type MarkdownView = 'changes' | 'result' | 'source'

/**
 * Resolves a relative address of a link or an image in a Markdown file of the pull request, on the old or the new side
 * of its diff. Returns null when the address cannot be resolved.
 */
export type MarkdownAddressResolver = (file: BrowserFile, side: 'old' | 'new', address: string, kind: 'link' | 'image') => string | null
