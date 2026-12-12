// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import MarkdownIt from 'markdown-it'
import type Token from 'markdown-it/lib/token.mjs'
import DOMPurify from 'dompurify'

// Azure DevOps, GitHub, GitLab and Forgejo render HTML inside comment markdown. ProPR posts its risk assessment as a
// <details> block with an HTML table between two HTML comment markers, so a renderer that escapes HTML shows that
// markup as text. Raw HTML is therefore parsed here, and DOMPurify removes scripts, event handlers and HTML comments.
const md = new MarkdownIt({
    html: true,
    linkify: true,
    breaks: true,
})

// Style elements, style attributes and class attributes from a comment author could restyle the admin console or
// cover it, a class through the global rules of the console such as the fixed full-screen dialog overlay. Form
// controls have no use in a retained comment. The console styles comment content by element, so the classes that
// markdown-it adds to code fences are not needed either. Ids and names keep their value behind the prefix
// "user-content-", as on GitHub, so that they cannot collide with the element ids of the console.
const sanitizeOptions = {
    FORBID_TAGS: ['style', 'form', 'input', 'button', 'select', 'textarea'],
    FORBID_ATTR: ['style', 'class'],
    SANITIZE_NAMED_PROPS: true,
}
const ID_PREFIX = 'user-content-'
const ID_REFERENCE_ATTRIBUTES = ['aria-labelledby', 'aria-describedby', 'aria-controls', 'aria-owns', 'aria-details', 'aria-errormessage', 'aria-flowto', 'aria-activedescendant']

/**
 * The addresses against which the images of a comment resolve. Providers store an uploaded image under an address
 * without a host: GitLab under `/uploads/…` below the project, Forgejo under `/attachments/…` below the host.
 */
export interface CommentImageBase {
    /** The base address of the provider host, such as `https://gitlab.example.com`. */
    host: string
    /** The address of the GitLab project, against which GitLab uploads resolve; null for the other providers. */
    project?: string | null
}

/** The data of the pull request that the rendering of one of its comments uses. */
export interface PostedCommentContext {
    images?: CommentImageBase | null
    /** Opens the links of the comment in a new browser tab, for a preview whose page holds a draft. */
    linksInNewTab?: boolean
    /**
     * Resolves a relative address of a link or an image, such as `images/logo.png` in a Markdown file of the repository.
     * Returns null when the address cannot be resolved; the link then shows its text and the image its alternative
     * text. Without the function, a relative image address resolves against the provider as in a comment.
     */
    relativeAddress?: ((address: string, kind: 'link' | 'image') => string | null) | null
}

function prefixed(id: string): string {
    return id.startsWith(ID_PREFIX) ? id : ID_PREFIX + id
}

function trimTrailingSlashes(address: string): string {
    return address.replace(/\/+$/, '')
}

/**
 * Whether the address of a link or an image is relative to the document that holds it: it has no scheme, and it is not
 * a network-path reference such as `//example.com/logo.png`, which keeps the scheme of the page and names a host of its
 * own. A browser reads a backslash in place of a slash at the start of such an address as well.
 */
export function isRelativeAddress(address: string): boolean {
    return !/^[/\\]{2}/.test(address) && !URL.canParse(address)
}

/**
 * Resolves the address of an image against the provider, so the browser requests the image from the provider and not
 * from the console. An absolute address stays as it is. Returns null when the address cannot be resolved.
 */
export function resolveImageAddress(source: string, base: CommentImageBase): string | null {
    if (URL.canParse(source)) return source
    const host = trimTrailingSlashes(base.host)
    if (!URL.canParse(host)) return null
    if (base.project && source.startsWith('/uploads/')) return trimTrailingSlashes(base.project) + source
    // The host can carry a path, so an address below the root is appended to it and not resolved against its origin.
    if (source.startsWith('/') && !source.startsWith('//')) return host + source
    return URL.canParse(source, host + '/') ? new URL(source, host + '/').href : null
}

// The images and links of the comment that is being sanitized. DOMPurify runs synchronously, so the values set for one
// call to renderPostedComment apply to that comment only.
let imageBase: CommentImageBase | null = null
let linksInNewTab = false
let relativeAddress: PostedCommentContext['relativeAddress'] = null

// A separate DOMPurify instance, so that the hook applies to posted comments and not to other content that the
// console sanitizes. The hook points fragment links and ARIA references of a comment to the prefixed ids.
//
// Images load with the access of the user to the provider, so a user who cannot see an image sees its alt text. The
// browser sends no referrer, so an image host does not receive the address of the console page, and it loads an image
// when it comes into view. A srcset of an image would bypass the resolved address, so it is removed.
const purifier = DOMPurify(window)
purifier.addHook('afterSanitizeAttributes', node => {
    const href = node.getAttribute('href')
    if (href && href.length > 1 && href.startsWith('#')) node.setAttribute('href', '#' + prefixed(href.slice(1)))
    if (relativeAddress && node.nodeName === 'A' && href && !href.startsWith('#') && isRelativeAddress(href)) {
        const resolved = relativeAddress(href, 'link')
        if (resolved) node.setAttribute('href', resolved)
        else node.removeAttribute('href')
    }
    const target = node.getAttribute('href')
    if (linksInNewTab && node.nodeName === 'A' && target && !target.startsWith('#')) {
        node.setAttribute('target', '_blank')
        node.setAttribute('rel', 'noopener noreferrer')
    }
    for (const attribute of ID_REFERENCE_ATTRIBUTES) {
        const value = node.getAttribute(attribute)
        if (value) node.setAttribute(attribute, value.split(/\s+/).filter(Boolean).map(prefixed).join(' '))
    }
    if (node.nodeName !== 'IMG') return
    node.setAttribute('referrerpolicy', 'no-referrer')
    node.setAttribute('loading', 'lazy')
    node.removeAttribute('srcset')
    const source = node.getAttribute('src')
    if (source && relativeAddress && isRelativeAddress(source)) {
        const resolved = relativeAddress(source, 'image')
        if (resolved) node.setAttribute('src', resolved)
        else node.removeAttribute('src')
    } else if (source && imageBase) {
        const resolved = resolveImageAddress(source, imageBase)
        if (resolved) node.setAttribute('src', resolved)
        else node.removeAttribute('src')
    }
})

function sanitize(html: string, context: PostedCommentContext | undefined): string {
    imageBase = context?.images ?? null
    linksInNewTab = context?.linksInNewTab === true
    relativeAddress = context?.relativeAddress ?? null
    try {
        return purifier.sanitize(html, sanitizeOptions)
    } finally {
        imageBase = null
        linksInNewTab = false
        relativeAddress = null
    }
}

/** Renders the body of a comment posted on a pull request as sanitized HTML. */
export function renderPostedComment(body: string | null | undefined, context?: PostedCommentContext): string {
    if (!body) return ''
    return sanitize(md.render(body), context)
}

const SHIELDS_BADGE = 'https://img.shields.io/badge/'

// The label of an image as written, with markdown escapes resolved. The renderer of markdown-it drops the characters
// of escapes from an alt text, so the label is joined from the content of its tokens.
function imageLabel(image: Token): string {
    return (image.children ?? []).map(child => child.content).join('')
}

/**
 * Removes ProPR's badge line from the start of the parsed comment and returns its labels. ProPR writes the severity
 * and the risk assessment of a finding as a first line of shields.io badge images, the first labelled "Severity: …".
 * The line is recognized in the token stream of markdown-it: the first paragraph starts with images of shields.io
 * separated by spaces, up to the first line break.
 */
function takeBadgeLine(tokens: Token[]): string[] {
    const [open, inline] = tokens
    const children = inline?.children
    if (open?.type !== 'paragraph_open' || inline?.type !== 'inline' || !children) return []
    const lineEnd = children.findIndex(child => child.type === 'softbreak' || child.type === 'hardbreak')
    const line = lineEnd < 0 ? children : children.slice(0, lineEnd)
    const images = line.filter(child => child.type === 'image')
    const badgesOnly = line.every(child => child.type === 'image'
        ? (child.attrGet('src') ?? '').startsWith(SHIELDS_BADGE)
        : child.type === 'text' && child.content.trim() === '')
    if (images.length === 0 || !badgesOnly || !imageLabel(images[0]!).startsWith('Severity: ')) return []

    inline.children = lineEnd < 0 ? [] : children.slice(lineEnd + 1)
    if (inline.children.length === 0) tokens.splice(0, 3)
    return images.map(imageLabel)
}


// A suggested change takes one of two forms. ProPR writes its fix as an optional label paragraph and a code fence
// between two HTML comments; DOMPurify removes the comments, so the fix is found in the tokens before sanitizing. The
// fence carries the language of the file, or `suggestion` (on GitLab `suggestion:-0+2`) where the provider can apply
// the fix. A person writes a fence named `suggestion` on GitHub, Forgejo and Azure DevOps, and `suggestion:-1+2` on
// GitLab, which replaces the lines of the comment and the given number of lines above and below it.
const SUGGESTION_START = '<!-- propr-suggested-fix:start -->'
const SUGGESTION_END = '<!-- propr-suggested-fix:end -->'
const SUGGESTION_LABEL = '**Suggested change**'
const SUGGESTION_INFO = /^suggestion(?::-\d+\+\d+)?$/i

/** A suggested change in a comment. */
export interface SuggestedChange {
    /** The replacement code; empty when the change deletes the commented lines. */
    code: string
    /** The info string of the code fence, such as `suggestion`, `suggestion:-0+2` or `typescript`. */
    info: string
}

/** A part of a rendered comment: sanitized HTML, or a suggested change, which the console shows in a box. */
export type CommentPart =
    | { kind: 'html'; html: string }
    | { kind: 'suggestion'; suggestion: SuggestedChange }

/** A rendered comment: the labels of the badge line of a comment of ProPR, and the parts of its text in order. */
export interface RenderedComment {
    /** The labels of the badge line, such as `Severity: Warning` or `Risk: Medium`; empty when the comment has none. */
    badges: string[]
    parts: CommentPart[]
}

function lineCount(text: string): number {
    return text === '' ? 0 : text.replace(/\n$/, '').split('\n').length
}

// markdown-it ends a fence without a closing fence at the end of its container: the comment, a quote or a list item.
// The lines of a fence then run from its opening line to the end of the container, and its content holds every line
// after the opening line. The lines of a closed fence end with the closing fence, which its content does not hold. The
// closing fence of a fence in a quote or a list item starts with the marker of its container, so the count of lines
// decides, and not the text of the last line.
function isClosed(fence: Token): boolean {
    const [first, end] = fence.map ?? [0, 0]
    return end - first === lineCount(fence.content) + 2
}

function isMarker(token: Token | undefined, marker: string): boolean {
    return token?.type === 'html_block' && token.level === 0 && token.content.trim() === marker
}

/**
 * The suggested change of ProPR that starts at the token: the start marker, the optional label, the code fence and the
 * end marker as blocks of the comment itself. Returns the fence and the index of the end marker, or null.
 */
function proprSuggestionAt(tokens: readonly Token[], start: number): { fence: Token, end: number } | null {
    if (!isMarker(tokens[start], SUGGESTION_START)) return null
    let at = start + 1
    if (tokens[at]?.type === 'paragraph_open' && tokens[at + 1]?.content === SUGGESTION_LABEL && tokens[at + 2]?.type === 'paragraph_close') at += 3
    const fence = tokens[at]
    return fence?.type === 'fence' && isMarker(tokens[at + 1], SUGGESTION_END) ? { fence, end: at + 1 } : null
}

/** Whether the token is a closed fence named `suggestion` at the top level of the comment, outside lists and quotes. */
function isProviderSuggestion(token: Token): boolean {
    return token.type === 'fence' && token.level === 0 && SUGGESTION_INFO.test(token.info.trim()) && isClosed(token)
}

function suggestionOf(fence: Token): SuggestedChange {
    return { code: fence.content.replace(/\n$/, ''), info: fence.info.trim() }
}

/**
 * Splits the parsed comment into its text and its suggested changes. A marker or a fence inside a code block is part of
 * that block's token and does not match. An unclosed fence stays text of the comment. A start marker of ProPR without
 * the rest of a fix makes the comment text up to the next end marker, so the fence of an incomplete fix stays a code
 * block, also when it is named `suggestion`.
 */
function commentParts(tokens: Token[], proprMarkers: boolean, render: (part: Token[]) => string): CommentPart[] {
    const parts: CommentPart[] = []
    let text: Token[] = []
    let incompleteFix = false
    const flush = () => {
        const html = text.length > 0 ? render(text) : ''
        if (html.trim()) parts.push({ kind: 'html', html })
        text = []
    }
    for (let index = 0; index < tokens.length; index += 1) {
        const token = tokens[index]!
        const propr = proprMarkers ? proprSuggestionAt(tokens, index) : null
        if (proprMarkers && !propr && isMarker(token, SUGGESTION_START)) incompleteFix = true
        if (isMarker(token, SUGGESTION_END)) incompleteFix = false
        if (propr || (!incompleteFix && isProviderSuggestion(token))) {
            flush()
            parts.push({ kind: 'suggestion', suggestion: suggestionOf(propr?.fence ?? token) })
            if (propr) index = propr.end
            continue
        }
        text.push(token)
    }
    flush()
    return parts
}

/**
 * Renders a comment posted on a pull request with its suggested changes apart from its text, so that the console shows
 * each change in a box of its own. For a comment of ProPR, the badge line becomes a list of labels, which the console
 * shows as chips, so reading a conversation sends no request to shields.io, and the fix between the markers of ProPR
 * counts as a suggested change.
 */
export function renderComment(body: string | null | undefined, options: { propr?: boolean } & PostedCommentContext = {}): RenderedComment {
    if (!body) return { badges: [], parts: [] }
    const env = {}
    const tokens = md.parse(body, env)
    const propr = options.propr === true
    const badges = propr ? takeBadgeLine(tokens) : []
    const render = (part: Token[]) => sanitize(md.renderer.render(part, md.options, env), options)
    return { badges, parts: commentParts(tokens, propr, render) }
}

/** Renders a comment that ProPR posted, with the labels of its badge line and its suggested changes apart. */
export function renderProprComment(body: string | null | undefined, context?: PostedCommentContext): RenderedComment {
    return renderComment(body, { ...context, propr: true })
}

/** A fenced code block of a Markdown source. */
export interface MarkdownFence {
    /** The line of the opening fence, counted from 0. */
    line: number
    /** The fence characters of the opening line, such as ``` or ~~~~. */
    markup: string
    /** The info string of the opening line, such as a language; empty when the line holds the fence alone. */
    info: string
    /** True for a code block at the top level of the source, outside lists and quotes. */
    topLevel: boolean
    /** False for a code block without a closing fence, which runs to the end of its container. */
    closed: boolean
}

/** The fenced code blocks of a Markdown source in their order, as markdown-it reads them. */
export function markdownFences(source: string): MarkdownFence[] {
    return md.parse(source, {})
        .filter(token => token.type === 'fence')
        .map(token => ({ line: token.map?.[0] ?? 0, markup: token.markup, info: token.info.trim(), topLevel: token.level === 0, closed: isClosed(token) }))
}

// The characters that GitHub keeps in the id of a heading: letters, combining marks, digits, the hyphen, the underscore
// and the space, which becomes a hyphen.
const HEADING_ID_REMOVED = /[^\p{L}\p{M}\p{N}_\- ]/gu

function headingText(inline: Token | undefined): string {
    return (inline?.children ?? [])
        .filter(child => child.type === 'text' || child.type === 'text_special' || child.type === 'code_inline')
        .map(child => child.content)
        .join('')
}

/**
 * Gives each heading of the document the id that GitHub gives it, so a fragment link such as an entry of a table of
 * contents finds its heading: the text of the heading in lower case, without punctuation and symbols, with a hyphen
 * for each space, and for a repeated id a number. The sanitizer prefixes the id with `user-content-`, as it prefixes
 * the fragment of each link.
 */
function addHeadingIds(tokens: Token[]): void {
    const occurrences = new Map<string, number>()
    tokens.forEach((token, index) => {
        if (token.type !== 'heading_open') return
        const base = headingText(tokens[index + 1]).toLowerCase().replace(HEADING_ID_REMOVED, '').replaceAll(' ', '-')
        if (!base) return
        let id = base
        while (occurrences.has(id)) {
            const count = occurrences.get(base)! + 1
            occurrences.set(base, count)
            id = `${base}-${count}`
        }
        occurrences.set(id, 0)
        token.attrSet('id', id)
    })
}

/**
 * Renders a Markdown document of the repository, such as a changed README, as sanitized HTML with the sanitizer of the
 * comments. A line break inside a paragraph renders as a space, as on the providers. Links open in a new browser tab,
 * because the page can hold a draft. The headings carry the ids that GitHub gives them.
 */
export function renderMarkdownDocument(source: string, context?: PostedCommentContext): string {
    if (!source) return ''
    const env = {}
    const tokens = md.parse(source, env)
    addHeadingIds(tokens)
    return sanitize(md.renderer.render(tokens, { ...md.options, breaks: false }, env), { ...context, linksInNewTab: true })
}
