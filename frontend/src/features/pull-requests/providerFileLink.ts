// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { ScmProvider } from '@/services/pullRequestHubService'

/** The pull request whose files the links open: its provider, its number and its address on the provider. */
export interface ProviderPullRequest {
    provider: ScmProvider
    number: number
    webUrl: string | null
}

// The end of the address of a pull request on each provider. The part before it is the address of the repository.
const PULL_REQUEST_PATHS: Record<ScmProvider, (number: number) => string> = {
    github: (number) => `/pull/${number}`,
    gitLab: (number) => `/-/merge_requests/${number}`,
    forgejo: (number) => `/pulls/${number}`,
    azureDevOps: (number) => `/pullrequest/${number}`,
}

function encodedPath(path: string): string {
    return path.replaceAll('\\', '/').split('/').filter(Boolean).map(encodeURIComponent).join('/')
}

/**
 * The address of the pull request without its query and fragment, and the path of its repository on the provider.
 * Returns null when the address of the pull request is missing or has another form.
 */
function repositoryOf(pullRequest: ProviderPullRequest): { url: URL, repository: string } | null {
    if (!pullRequest.webUrl || !URL.canParse(pullRequest.webUrl)) return null
    const url = new URL(pullRequest.webUrl)
    const pathname = url.pathname.replace(/\/+$/, '')
    const suffix = PULL_REQUEST_PATHS[pullRequest.provider](pullRequest.number)
    if (!pathname.toLowerCase().endsWith(suffix.toLowerCase())) return null
    url.search = ''
    url.hash = ''
    return { url, repository: pathname.slice(0, -suffix.length) }
}

/**
 * The address of a file at a commit on the provider, derived from the address of the pull request, because that
 * address holds the repository in the form of the provider, including the project of Azure DevOps and the group of
 * GitLab. Returns null when the address of the pull request is missing or has another form.
 */
export function providerFileUrl(pullRequest: ProviderPullRequest, commit: string, filePath: string): string | null {
    const found = commit && filePath ? repositoryOf(pullRequest) : null
    if (!found) return null
    const { url, repository } = found
    const path = encodedPath(filePath)
    switch (pullRequest.provider) {
        case 'github':
            url.pathname = `${repository}/blob/${commit}/${path}`
            break
        case 'gitLab':
            url.pathname = `${repository}/-/blob/${commit}/${path}`
            break
        case 'forgejo':
            url.pathname = `${repository}/src/commit/${commit}/${path}`
            break
        case 'azureDevOps':
            url.pathname = repository
            url.searchParams.set('path', `/${filePath.replaceAll('\\', '/').replace(/^\/+/, '')}`)
            url.searchParams.set('version', `GC${commit}`)
            break
    }
    return url.toString()
}

/**
 * The address of a commit on the provider, derived from the address of the pull request as for a file. Returns null when
 * the address of the pull request is missing or has another form.
 */
export function providerCommitUrl(pullRequest: ProviderPullRequest, commit: string): string | null {
    const found = commit ? repositoryOf(pullRequest) : null
    if (!found) return null
    const { url, repository } = found
    const sha = encodeURIComponent(commit)
    url.pathname = pullRequest.provider === 'gitLab' ? `${repository}/-/commit/${sha}` : `${repository}/commit/${sha}`
    return url.toString()
}

/**
 * The address of the content of a file at a commit on the provider, which an image element can load with the access of
 * the user. Azure DevOps serves file content only through its API, so the function returns null for it.
 */
export function providerRawFileUrl(pullRequest: ProviderPullRequest, commit: string, filePath: string): string | null {
    const found = commit && filePath ? repositoryOf(pullRequest) : null
    if (!found) return null
    const { url, repository } = found
    const path = encodedPath(filePath)
    switch (pullRequest.provider) {
        case 'github':
            url.pathname = `${repository}/raw/${commit}/${path}`
            break
        case 'gitLab':
            url.pathname = `${repository}/-/raw/${commit}/${path}`
            break
        case 'forgejo':
            url.pathname = `${repository}/raw/commit/${commit}/${path}`
            break
        case 'azureDevOps':
            return null
    }
    return url.toString()
}

// The base against which a relative address resolves stands below a folder that represents the root of the repository.
// URL resolution stops at the root of the host, so an address that climbs above the root of the repository resolves
// outside that folder and is recognized.
const REPOSITORY_ROOT = new URL('https://repository.invalid/repository-root/')

/**
 * The path in the repository that a relative address in a file points to, with its fragment: `../images/a.png` in
 * `docs/guide/index.md` points to `docs/images/a.png`, and `/README.md` to the file at the root. Returns null for an
 * address with a scheme or a host, for an address that holds only a fragment or a query, and for an address that leaves
 * the repository: one that climbs above its root, or whose path holds an encoded slash or backslash, which would become
 * a separator or a `..` segment only after decoding.
 */
export function repositoryPathOf(filePath: string, address: string): { path: string, fragment: string } | null {
    if (!address || address.startsWith('#') || address.startsWith('?')) return null
    // An address from the root of the repository, such as `/README.md`, resolves against the folder of the root and not
    // against the root of the host.
    const fromRoot = /^[/\\](?![/\\])/.test(address)
    const directory = filePath.replaceAll('\\', '/').split('/').filter(Boolean).slice(0, -1).map(encodeURIComponent).join('/')
    const base = fromRoot || !directory ? REPOSITORY_ROOT : new URL(`${directory}/`, REPOSITORY_ROOT)
    const relative = fromRoot ? `.${address}` : address
    if (!URL.canParse(relative, base)) return null
    const resolved = new URL(relative, base)
    if (resolved.origin !== REPOSITORY_ROOT.origin || !resolved.pathname.startsWith(REPOSITORY_ROOT.pathname)) return null
    try {
        const segments = resolved.pathname.slice(REPOSITORY_ROOT.pathname.length).split('/').map(decodeURIComponent)
        if (segments.some(segment => /[/\\]/.test(segment) || segment === '.' || segment === '..')) return null
        const path = segments.filter(Boolean).join('/')
        return path ? { path, fragment: resolved.hash } : null
    } catch {
        return null
    }
}
