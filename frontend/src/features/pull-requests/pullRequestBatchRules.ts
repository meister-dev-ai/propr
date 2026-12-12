// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { PullRequestClient, PullRequestHubItem } from '@/services/pullRequestHubService'
import type { PullRequestViewIdentity } from '@/features/pull-requests/pullRequestViewRoute'

/** A batch holds at most this many pull requests. */
export const BATCH_LIMIT = 50

/** The batch actions of the pull request list: a merge, a completion with a bypass of Azure DevOps branch policies, and a close. */
export type BatchAction = 'merge' | 'bypass' | 'close'

/** A pull request of a batch, with the client through which ProPR changes it. */
export interface BatchRow {
  key: string
  item: PullRequestHubItem
  client: PullRequestClient
  identity: PullRequestViewIdentity
}

/**
 * The state of a row of a batch: waiting for its turn, running, merged, queued for a later Azure DevOps completion,
 * closed, refused, sent without a confirmation of the outcome, or not started because the user stopped the batch or the
 * provider limited the changes.
 */
export type BatchRowStatus = 'waiting' | 'running' | 'merged' | 'queued' | 'closed' | 'refused' | 'unconfirmed' | 'notStarted'

export interface BatchRowResult {
  status: BatchRowStatus
  /** The code of a refusal, such as `revision_changed`, or null. */
  code: string | null
  /** The message of a refusal or of an unconfirmed outcome, or the note of a merge. */
  message: string | null
}

/** The state of the toolbar for the selected pull requests. */
export interface BatchToolbar {
  count: number
  /** Whether every selected pull request is on Azure DevOps, so the toolbar uses the labels Complete and Abandon. */
  azureDevOpsOnly: boolean
  mergeLabel: string
  closeLabel: string
  /** Why the merge is not possible, or null. */
  mergeBlocked: string | null
  /** Whether the toolbar offers the completion with a bypass of branch policies. */
  bypassOffered: boolean
  /** Why the close is not possible, or null. */
  closeBlocked: string | null
}

type HasUserRole = (clientId: string) => boolean

function isAzureDevOps(item: PullRequestHubItem): boolean {
  return item.provider === 'azureDevOps'
}

/**
 * The first client of the row in which the user holds the role Client administrator through a membership. The list
 * names the role of the user's membership for each client, and no role for a platform administrator, who cannot bypass
 * branch policies.
 */
function bypassClientOf(item: PullRequestHubItem): PullRequestClient | null {
  return item.clients.find((client) => client.role === 'clientAdministrator') ?? null
}

/**
 * The client through which ProPR changes the pull request: for a bypass the first client with a membership as Client
 * administrator, otherwise the first client of the row in which the user holds the role Client user.
 */
export function batchClientOf(item: PullRequestHubItem, action: BatchAction, hasUserRole: HasUserRole): PullRequestClient | null {
  if (action === 'bypass') return bypassClientOf(item)
  return item.clients.find((client) => hasUserRole(client.clientId)) ?? null
}

/** Whether the row can be selected: an open pull request or a draft that the user can change in one of its clients. */
export function isSelectable(item: PullRequestHubItem, hasUserRole: HasUserRole): boolean {
  return (item.state === 'open' || item.state === 'draft') && batchClientOf(item, 'merge', hasUserRole) !== null
}

/** The rows of a batch in the order of the list. */
export function batchRowsOf(items: PullRequestHubItem[], action: BatchAction, hasUserRole: HasUserRole): BatchRow[] {
  return items.flatMap((item) => {
    const client = batchClientOf(item, action, hasUserRole)
    if (!client) return []
    return [{
      key: item.key,
      item,
      client,
      identity: { provider: item.provider, host: item.hostBaseUrl, repository: client.repositoryId, number: item.number },
    }]
  })
}

/**
 * The toolbar for the selected pull requests. A batch holds at most 50 pull requests. The merge is not possible while a
 * draft is selected, because no provider merges a draft. The completion with a bypass appears when every selected pull
 * request is on Azure DevOps and the user holds the role Client administrator through a membership in a client of each.
 */
export function batchToolbarOf(selected: PullRequestHubItem[]): BatchToolbar {
  const count = selected.length
  const azureDevOpsOnly = count > 0 && selected.every(isAzureDevOps)
  const mergeLabel = azureDevOpsOnly ? 'Complete' : 'Merge'
  const overLimit = count > BATCH_LIMIT
    ? `A batch holds at most ${BATCH_LIMIT} pull requests. Clear ${count - BATCH_LIMIT} of the ${count} selected pull requests.`
    : null
  const draftSelected = selected.some((item) => item.state === 'draft')
  return {
    count,
    azureDevOpsOnly,
    mergeLabel,
    closeLabel: azureDevOpsOnly ? 'Abandon' : 'Close',
    mergeBlocked: overLimit ?? (draftSelected ? `${mergeLabel} is not possible while a draft is selected. Clear the drafts from the selection.` : null),
    bypassOffered: azureDevOpsOnly && selected.every((item) => bypassClientOf(item) !== null),
    closeBlocked: overLimit,
  }
}

/** The verb of the progress line for a row, in the wording of its provider, such as Completing or Closing. */
export function progressVerb(action: BatchAction, item: PullRequestHubItem): string {
  if (action === 'close') return isAzureDevOps(item) ? 'Abandoning' : 'Closing'
  return isAzureDevOps(item) ? 'Completing' : 'Merging'
}

/** The label of a row's state in the list of the batch dialog. */
export function rowStatusLabel(action: BatchAction, row: BatchRow, result: BatchRowResult): string {
  const azureDevOps = isAzureDevOps(row.item)
  switch (result.status) {
    case 'waiting': return 'Waiting'
    case 'running': return `${progressVerb(action, row.item)}…`
    case 'merged': return azureDevOps ? 'Completed' : 'Merged'
    case 'queued': return 'Completion requested'
    case 'closed': return azureDevOps ? 'Abandoned' : 'Closed'
    case 'refused': return 'Not changed'
    case 'unconfirmed': return 'Not confirmed'
    case 'notStarted': return 'Not started'
  }
}

/**
 * The wait that a provider asked for, such as "30 seconds" or "2 minutes and 30 seconds". The text names the exact
 * duration, so it agrees with the end of the wait that the note shows next to it.
 */
export function waitText(seconds: number): string {
  const unit = (value: number, name: string) => (value === 1 ? `1 ${name}` : `${value} ${name}s`)
  const minutes = Math.floor(seconds / 60)
  const rest = seconds % 60
  if (minutes === 0) return unit(rest, 'second')
  return rest === 0 ? unit(minutes, 'minute') : `${unit(minutes, 'minute')} and ${unit(rest, 'second')}`
}

/**
 * The note after a batch that ended at a throttled refusal: the pull request that the provider refused, the wait that
 * the provider asked for, and the time after which the user can start the batch again.
 */
export function batchWaitNoteOf(number: number, seconds: number, until: string): string {
  return `The provider limits the changes through your token and refused #${number}, so ProPR stopped the batch. ` +
    `Wait ${waitText(seconds)}, until ${until}, and then start the batch again for the pull requests that stay selected.`
}

/**
 * The summary of a batch, such as "5 merged · 1 completion requested · 2 not changed". A batch of Azure DevOps pull
 * requests counts completed and abandoned pull requests.
 */
export function batchSummaryOf(rows: BatchRow[], results: Record<string, BatchRowResult>): string {
  const azureDevOpsOnly = rows.length > 0 && rows.every((row) => isAzureDevOps(row.item))
  const count = (status: BatchRowStatus) => rows.filter((row) => results[row.key]?.status === status).length
  const parts: Array<[number, string]> = [
    [count('merged'), azureDevOpsOnly ? 'completed' : 'merged'],
    [count('queued'), count('queued') === 1 ? 'completion requested' : 'completions requested'],
    [count('closed'), azureDevOpsOnly ? 'abandoned' : 'closed'],
    [count('refused'), 'not changed'],
    [count('unconfirmed'), 'not confirmed'],
    [count('notStarted'), 'not started'],
  ]
  return parts.filter(([value]) => value > 0).map(([value, label]) => `${value} ${label}`).join(' · ')
}
