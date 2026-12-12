// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import { providerCommitUrl, providerFileUrl, providerRawFileUrl, repositoryPathOf } from '@/features/pull-requests/providerFileLink'

const COMMIT = '5e2c9a1fd96bd6c5bb1292c6a29a3e70d9c8657f'

describe('providerFileUrl', () => {
  it.each([
    ['github', 'https://github.com/acme/shop/pull/42', `https://github.com/acme/shop/blob/${COMMIT}/src/cart%20total.ts`],
    ['gitLab', 'https://gitlab.example.com/acme/team/shop/-/merge_requests/42', `https://gitlab.example.com/acme/team/shop/-/blob/${COMMIT}/src/cart%20total.ts`],
    ['forgejo', 'https://git.example.com/acme/shop/pulls/42/', `https://git.example.com/acme/shop/src/commit/${COMMIT}/src/cart%20total.ts`],
    ['azureDevOps', 'https://dev.azure.com/acme/Shop%20Project/_git/shop/pullrequest/42',
      `https://dev.azure.com/acme/Shop%20Project/_git/shop?path=%2Fsrc%2Fcart+total.ts&version=GC${COMMIT}`],
  ] as const)('opens a file of %s at the commit in the repository of the pull request', (provider, webUrl, expected) => {
    expect(providerFileUrl({ provider, number: 42, webUrl }, COMMIT, 'src/cart total.ts')).toBe(expected)
  })

  it('returns no address without the address of the pull request or for an address of another form', () => {
    expect(providerFileUrl({ provider: 'github', number: 42, webUrl: null }, COMMIT, 'src/cart.ts')).toBeNull()
    expect(providerFileUrl({ provider: 'github', number: 42, webUrl: 'https://github.com/acme/shop/pull/43' }, COMMIT, 'src/cart.ts')).toBeNull()
    expect(providerFileUrl({ provider: 'github', number: 42, webUrl: 'not an address' }, COMMIT, 'src/cart.ts')).toBeNull()
  })
})

describe('providerCommitUrl', () => {
  it.each([
    ['github', 'https://github.com/acme/shop/pull/42', `https://github.com/acme/shop/commit/${COMMIT}`],
    ['gitLab', 'https://gitlab.example.com/acme/team/shop/-/merge_requests/42?tab=commits', `https://gitlab.example.com/acme/team/shop/-/commit/${COMMIT}`],
    ['forgejo', 'https://git.example.com/acme/shop/pulls/42/', `https://git.example.com/acme/shop/commit/${COMMIT}`],
    ['azureDevOps', 'https://dev.azure.com/acme/Shop%20Project/_git/shop/pullrequest/42', `https://dev.azure.com/acme/Shop%20Project/_git/shop/commit/${COMMIT}`],
  ] as const)('opens a commit of %s in the repository of the pull request', (provider, webUrl, expected) => {
    expect(providerCommitUrl({ provider, number: 42, webUrl }, COMMIT)).toBe(expected)
  })

  it('returns no address without the address of the pull request or for an address of another form', () => {
    expect(providerCommitUrl({ provider: 'gitLab', number: 42, webUrl: null }, COMMIT)).toBeNull()
    expect(providerCommitUrl({ provider: 'gitLab', number: 42, webUrl: 'https://gitlab.example.com/acme/shop/-/merge_requests/43' }, COMMIT)).toBeNull()
  })
})

describe('providerRawFileUrl', () => {
  it.each([
    ['github', 'https://github.com/acme/shop/pull/42', `https://github.com/acme/shop/raw/${COMMIT}/docs/logo%20dark.png`],
    ['gitLab', 'https://gitlab.example.com/acme/team/shop/-/merge_requests/42', `https://gitlab.example.com/acme/team/shop/-/raw/${COMMIT}/docs/logo%20dark.png`],
    ['forgejo', 'https://git.example.com/acme/shop/pulls/42', `https://git.example.com/acme/shop/raw/commit/${COMMIT}/docs/logo%20dark.png`],
  ] as const)('loads the content of a file of %s at the commit', (provider, webUrl, expected) => {
    expect(providerRawFileUrl({ provider, number: 42, webUrl }, COMMIT, 'docs/logo dark.png')).toBe(expected)
  })

  it('returns no address for Azure DevOps, which serves file content only through its API', () => {
    const webUrl = 'https://dev.azure.com/acme/Shop/_git/shop/pullrequest/42'
    expect(providerRawFileUrl({ provider: 'azureDevOps', number: 42, webUrl }, COMMIT, 'docs/logo.png')).toBeNull()
  })
})

describe('repositoryPathOf', () => {
  it('resolves a relative address against the folder of the file', () => {
    expect(repositoryPathOf('docs/guide/index.md', '../images/a%20b.png')).toEqual({ path: 'docs/images/a b.png', fragment: '' })
    expect(repositoryPathOf('docs/guide/index.md', 'setup.md#install')).toEqual({ path: 'docs/guide/setup.md', fragment: '#install' })
    expect(repositoryPathOf('README.md', './CONTRIBUTING.md')).toEqual({ path: 'CONTRIBUTING.md', fragment: '' })
  })

  it('resolves an address that starts with a slash against the root of the repository', () => {
    expect(repositoryPathOf('docs/guide/index.md', '/LICENSE')).toEqual({ path: 'LICENSE', fragment: '' })
  })

  it('resolves an address that climbs to the root of the repository and back into a folder', () => {
    expect(repositoryPathOf('docs/guide/index.md', '../../README.md')).toEqual({ path: 'README.md', fragment: '' })
    expect(repositoryPathOf('docs/index.md', '..\\src\\main.ts')).toEqual({ path: 'src/main.ts', fragment: '' })
  })

  it('returns null for an address that climbs above the root of the repository', () => {
    expect(repositoryPathOf('docs/index.md', '../../../etc/passwd')).toBeNull()
    expect(repositoryPathOf('README.md', '../other/README.md')).toBeNull()
    expect(repositoryPathOf('docs/index.md', '/../secrets.md')).toBeNull()
  })

  it('returns null for an address whose path holds an encoded slash or backslash', () => {
    expect(repositoryPathOf('docs/index.md', '..%2F..%2F..%2Fother')).toBeNull()
    expect(repositoryPathOf('docs/index.md', 'images%2Flogo.png')).toBeNull()
    expect(repositoryPathOf('docs/index.md', '..%5C..%5Cother')).toBeNull()
  })

  it('returns null for an absolute address, a fragment, a query and an address of another host', () => {
    expect(repositoryPathOf('docs/index.md', 'https://example.com/a.png')).toBeNull()
    expect(repositoryPathOf('docs/index.md', '//example.com/a.png')).toBeNull()
    expect(repositoryPathOf('docs/index.md', '#usage')).toBeNull()
    expect(repositoryPathOf('docs/index.md', '?plain=1')).toBeNull()
    expect(repositoryPathOf('docs/index.md', '')).toBeNull()
  })
})
