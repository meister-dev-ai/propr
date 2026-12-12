// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { describe, expect, it } from 'vitest'
import {
  legacyPullRequestViewRoute,
  previousEntryIsOrigin,
  pullRequestViewRoute,
  readCommit,
  readIdentity,
  readLegacyCoordinates,
  readOrigin,
  readTab,
  redirectLegacyPrReview,
} from '@/features/pull-requests/pullRequestViewRoute'
import { pullRequestViewLink } from '@/features/pull-requests/pullRequestFormat'
import {
  fromFilterSetFilters,
  pullRequestFilterQuery,
  readPullRequestFilters,
  sameFilters,
  sameFilterSetFilters,
  toFilterSetFilters,
} from '@/features/pull-requests/pullRequestFilterQuery'
import type { PullRequestHubItem } from '@/services/pullRequestHubService'

const identity = { provider: 'forgejo' as const, host: 'https://git.example.com', repository: '7', number: 42 }

describe('route of the PR view', () => {
  it('maps the parameters of an old /pr-review link to the coordinates the PR view resolves', () => {
    expect(redirectLegacyPrReview({
      query: {
        clientId: 'client-a',
        providerScopePath: 'https://dev.azure.com/acme',
        providerProjectKey: 'proj-x',
        repositoryId: 'backend-service',
        pullRequestId: '42',
      },
    })).toEqual({
      name: 'pull-request-view',
      query: { clientId: 'client-a', scope: 'https://dev.azure.com/acme', project: 'proj-x', repository: 'backend-service', number: '42' },
    })
  })

  it('reads the identity of a canonical address and the coordinates of an old one', () => {
    const canonical = { provider: 'Forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-a' }
    expect(readIdentity(canonical)).toEqual(identity)
    expect(readLegacyCoordinates(canonical)).toBeNull()

    const legacy = { clientId: 'client-a', repository: 'acme/shop', number: '42' }
    expect(readIdentity(legacy)).toBeNull()
    expect(readLegacyCoordinates(legacy)).toEqual({ clientId: 'client-a', scope: null, project: null, repository: 'acme/shop', number: 42 })
    expect(readLegacyCoordinates({ clientId: 'client-a', repository: 'acme/shop', number: 'x' })).toBeNull()
  })

  it('reads an unknown tab as the Conversation tab and every origin but the pull request list as the review history', () => {
    expect(readTab({ tab: 'reviews' })).toBe('reviews')
    expect(readTab({ tab: 'stats' })).toBe('conversation')
    expect(readOrigin({ from: 'pull-requests' })).toBe('pull-requests')
    expect(readOrigin({ from: 'elsewhere' })).toBe('reviews')
  })

  it('reads the Commits tab and a full commit hash in lower case, and no commit for a malformed value', () => {
    const sha = '9A0B84B92F6D3E4C5B6A7F8E9D0C1B2A3F4E5D6C'
    expect(readTab({ tab: 'commits' })).toBe('commits')
    expect(readCommit({ commit: sha })).toBe(sha.toLowerCase())
    expect(readCommit({ commit: 'ab'.repeat(32) })).toBe('ab'.repeat(32))
    expect(readCommit({ commit: '9a0b84b' })).toBeNull()
    expect(readCommit({ commit: 'z'.repeat(40) })).toBeNull()
    expect(readCommit({})).toBeNull()
  })

  it('leaves the default tab and the review history as origin out of a link', () => {
    expect(pullRequestViewRoute(identity, { clientId: 'client-a', tab: 'conversation', from: 'reviews' })).toEqual({
      name: 'pull-request-view',
      query: { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-a' },
    })
    expect(legacyPullRequestViewRoute({ clientId: 'client-a', scope: null, project: 'acme', repository: 'acme/shop', number: 42 }, { tab: 'reviews' })).toEqual({
      name: 'pull-request-view',
      query: { clientId: 'client-a', project: 'acme', repository: 'acme/shop', number: '42', tab: 'reviews' },
    })
  })

  it('goes back in the history only when the previous entry is the list that opened the view', () => {
    expect(previousEntryIsOrigin('/pull-requests?state=merged', 'pull-requests')).toBe(true)
    expect(previousEntryIsOrigin('/reviews', 'pull-requests')).toBe(false)
    expect(previousEntryIsOrigin('/reviews#top', 'reviews')).toBe(true)
    expect(previousEntryIsOrigin(null, 'reviews')).toBe(false)
  })

  it('links a row of the pull request list to the PR view in the first readable client, opened from the list', () => {
    const item = {
      provider: 'forgejo',
      hostBaseUrl: 'https://git.example.com',
      number: 42,
      clients: [{ clientId: 'client-a', repositoryId: '7' }, { clientId: 'client-b', repositoryId: '7' }],
    } as PullRequestHubItem
    expect(pullRequestViewLink(item, (clientId) => clientId === 'client-b')).toEqual({
      name: 'pull-request-view',
      query: { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: 'client-b', from: 'pull-requests' },
    })
    expect(pullRequestViewLink(item, () => false)).toBeNull()
  })
})

describe('filters of the Pull Requests tab in the query', () => {
  it('reads the defaults from an empty query and writes nothing for them', () => {
    const filters = readPullRequestFilters({})
    expect(filters).toEqual({
      clientId: null, search: '', states: ['open', 'draft'], provider: '', owner: '', repositories: [], authors: [], vote: '', areaPath: '', team: '',
    })
    expect(pullRequestFilterQuery(filters)).toEqual({})
  })

  it('writes and reads every filter without loss', () => {
    const query = {
      clientId: 'client-a', search: 'cart', state: 'merged,closed', provider: 'gitLab', owner: 'acme', repository: ['acme/billing', 'acme/shop'], author: ['alice'],
      vote: 'changesRequested', areaPath: 'Shop\\Payments', team: 'team-1',
    }
    expect(pullRequestFilterQuery(readPullRequestFilters(query))).toEqual(query)
  })

  it('reads an address with one repository and one author, and writes the selected values in one order without repetition', () => {
    const filters = readPullRequestFilters({ repository: 'acme/shop', author: 'alice' })
    expect(filters).toEqual(expect.objectContaining({ repositories: ['acme/shop'], authors: ['alice'] }))
    expect(pullRequestFilterQuery({ ...filters, repositories: ['acme/shop', 'acme/billing', 'acme/shop'] }).repository).toEqual(['acme/billing', 'acme/shop'])
    expect(sameFilterSetFilters({ ...filters, authors: ['bob', 'alice'] }, { ...filters, authors: ['alice', 'bob'] })).toBe(true)
    expect(readPullRequestFilters({ author: ['Alice', 'alice', ' '] }).authors).toEqual(['Alice'])
  })

  it('ignores a state, provider or vote that it does not know', () => {
    expect(readPullRequestFilters({ state: 'gone', provider: 'svn', vote: 'maybe' })).toEqual(expect.objectContaining({
      states: ['open', 'draft'],
      provider: '',
      vote: '',
    }))
  })

  it('stores the default states and empty filters of the tab as null in a filter set, and restores them', () => {
    const tab = readPullRequestFilters({ provider: 'azureDevOps', areaPath: 'Shop', search: '  ' })
    const stored = toFilterSetFilters(tab)

    expect(stored).toEqual({
      clientId: null, search: null, states: null, provider: 'azureDevOps', owner: null, repositories: null, authors: null, vote: null,
      areaPath: 'Shop', team: null,
    })
    expect(sameFilters(fromFilterSetFilters(stored), readPullRequestFilters({ provider: 'azureDevOps', areaPath: 'Shop' }))).toBe(true)
  })

  it('compares the filters without regard to the order of the states', () => {
    const stored = toFilterSetFilters(readPullRequestFilters({ state: 'closed,merged' }))

    expect(stored.states).toEqual(['merged', 'closed'])
    expect(sameFilters(fromFilterSetFilters(stored), readPullRequestFilters({ state: 'merged,closed' }))).toBe(true)
    expect(sameFilters(fromFilterSetFilters(stored), readPullRequestFilters({ state: 'merged' }))).toBe(false)
  })

  it('compares the filters with a saved set in the stored form, so surrounding spaces of the search do not count', () => {
    const typed = readPullRequestFilters({ search: '  cart ', owner: 'acme ' })
    const saved = fromFilterSetFilters(toFilterSetFilters(typed))

    expect(saved.search).toBe('cart')
    expect(sameFilterSetFilters(typed, saved)).toBe(true)
    expect(sameFilterSetFilters(readPullRequestFilters({ search: 'carts' }), saved)).toBe(false)
  })
})
