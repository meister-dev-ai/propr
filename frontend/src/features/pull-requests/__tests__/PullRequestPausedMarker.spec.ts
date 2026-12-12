// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { afterEach, describe, expect, it } from 'vitest'
import { enableAutoUnmount, mount } from '@vue/test-utils'
import type { PullRequestClient, PullRequestHubItem } from '@/services/pullRequestHubService'
import PullRequestPausedMarker from '@/features/pull-requests/components/PullRequestPausedMarker.vue'

function client(clientId: string, clientName: string, automaticReviewsSuppressed = false): PullRequestClient {
  return {
    clientId,
    clientName,
    role: null,
    providerScopePath: 'https://git.example.com',
    providerProjectKey: 'acme',
    repositoryId: '7',
    latestReview: null,
    automaticReviewsSuppressed,
    hasActiveReview: false,
    hasRunningReview: false,
  }
}

function item(clients: PullRequestClient[]): PullRequestHubItem {
  return {
    key: 'forgejo|https://git.example.com|7|42',
    provider: 'forgejo',
    hostBaseUrl: 'https://git.example.com',
    owner: 'acme',
    repositoryPath: 'acme/shop',
    repositoryName: 'shop',
    number: 42,
    title: 'Validate the cart total',
    state: 'open',
    author: null,
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-04T10:00:00Z',
    closedAt: null,
    sourceBranch: 'feature/cart',
    targetBranch: 'main',
    headSha: 'a1',
    webUrl: null,
    buildStatus: 'none',
    reviewers: [],
    votes: 'none',
    clients,
    latestReview: null,
    areaPaths: [],
    teams: [],
  }
}

describe('PullRequestPausedMarker', () => {
  enableAutoUnmount(afterEach)

  it('marks a pull request whose review a user stopped', () => {
    const wrapper = mount(PullRequestPausedMarker, { props: { item: item([client('client-a', 'Alpha', true)]) } })

    expect(wrapper.get('[data-testid="pull-request-paused"]').attributes('title'))
      .toBe('A user stopped the review. ProPR starts no automatic review of this pull request until the next push.')
  })

  it('names the clients of the stop when several clients reach the pull request', () => {
    const wrapper = mount(PullRequestPausedMarker, {
      props: { item: item([client('client-a', 'Alpha', true), client('client-b', 'Beta'), client('client-c', 'Gamma', true)]) },
    })

    expect(wrapper.get('[data-testid="pull-request-paused"]').attributes('title')).toBe(
      'A user stopped the review in Alpha, Gamma. In these clients, ProPR starts no automatic review of this pull request until the next push.')
  })

  it('names the one client of the stop', () => {
    const wrapper = mount(PullRequestPausedMarker, {
      props: { item: item([client('client-a', 'Alpha'), client('client-b', 'Beta', true)]) },
    })

    expect(wrapper.get('[data-testid="pull-request-paused"]').attributes('title')).toBe(
      'A user stopped the review in Beta. In this client, ProPR starts no automatic review of this pull request until the next push.')
  })

  it('shows no marker while no stop holds', () => {
    const wrapper = mount(PullRequestPausedMarker, { props: { item: item([client('client-a', 'Alpha')]) } })

    expect(wrapper.find('[data-testid="pull-request-paused"]').exists()).toBe(false)
  })
})
