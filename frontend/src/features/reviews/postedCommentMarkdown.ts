// Copyright (c) Andreas Rain.
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import MarkdownIt from 'markdown-it'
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

function prefixed(id: string): string {
    return id.startsWith(ID_PREFIX) ? id : ID_PREFIX + id
}

// A separate DOMPurify instance, so that the hook applies to posted comments and not to other content that the
// console sanitizes. The hook points fragment links and ARIA references of a comment to the prefixed ids.
const purifier = DOMPurify(window)
purifier.addHook('afterSanitizeAttributes', node => {
    const href = node.getAttribute('href')
    if (href && href.length > 1 && href.startsWith('#')) node.setAttribute('href', '#' + prefixed(href.slice(1)))
    for (const attribute of ID_REFERENCE_ATTRIBUTES) {
        const value = node.getAttribute(attribute)
        if (value) node.setAttribute(attribute, value.split(/\s+/).filter(Boolean).map(prefixed).join(' '))
    }
})

/** Renders the body of a comment posted on a pull request as sanitized HTML. */
export function renderPostedComment(body: string | null | undefined): string {
    if (!body) return ''
    return purifier.sanitize(md.render(body), sanitizeOptions)
}
