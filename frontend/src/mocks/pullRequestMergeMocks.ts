// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock merge of the PR view. The merge follows the checks of ProPR in their order: the checks of the request that
// answer 400, the write access of the persona, the bypass of branch policies, the merge entry of action-access, the
// merge options of the repository, the head commit that the user saw, and last the refusal of Azure DevOps for a
// completion that only a bypass would let through. A simulated push of the PR view mocks moves the head, so the next
// merge answers revision_changed.
//
// Azure DevOps queues the completion of #1201 and answers 202 queued; the pull request turns merged after two reads of
// action-access. Every other merge completes at once and stores the state merged, which the pull request list, the
// overview and action-access show. GitHub refuses the deletion of the source branch of acme/handbook #9, so its merge
// carries the note of ProPR. A completion with a bypass needs alice to be a Client administrator through a membership,
// which POST {base}/__mock/pull-requests/view/action-role?role=clientAdministrator sets.

import { http, HttpResponse, delay } from 'msw'
import { mockUnlicensedWrite } from '@/mocks/pullRequestLicenseMocks'
import {
  KNOWN_STRATEGIES,
  mockCompletionReads,
  mockMergeOptions,
  mockRefusedBranchDeletion,
  writePullRequestState,
  type MockMergeOptions,
} from '@/mocks/pullRequestStateMocks'
import { mockActionAccess, mockActionRole, mockVoteKey, type VoteTarget } from '@/mocks/pullRequestVoteMocks'

type Provider = VoteTarget['provider']

interface MergeBody {
  headSha?: unknown
  strategy?: unknown
  squash?: unknown
  deleteSourceBranch?: unknown
  message?: unknown
  transitionWorkItems?: unknown
  bypassPolicies?: unknown
  bypassReason?: unknown
}

const PROVIDER_NAMES: Record<Provider, string> = { azureDevOps: 'Azure DevOps', github: 'GitHub', gitLab: 'GitLab', forgejo: 'Forgejo' }
const MESSAGE_LIMIT = 8_000
const REASON_LIMIT = 500

const refusal = (status: number, code: string, error: string, extra: Record<string, unknown> = {}) =>
  HttpResponse.json({ error, code, retryAfterSeconds: null, providerStatus: null, ...extra }, { status })

// The checks of ProPR before it looks for a token. Returns the message of the 400 answer, or null.
function invalidMerge(provider: Provider, body: MergeBody | null): string | null {
  if (!body || typeof body !== 'object') return 'Send the head commit and the options of the merge as a JSON object.'
  const head = typeof body.headSha === 'string' ? body.headSha.trim() : ''
  if (!/^([0-9a-f]{40}|[0-9a-f]{64})$/i.test(head)) return 'Send the full head commit of the revision that you merge in headSha.'
  if (body.strategy != null && !KNOWN_STRATEGIES[provider].includes(String(body.strategy))) {
    return `Unknown strategy. Send one of ${KNOWN_STRATEGIES[provider].join(', ')}.`
  }
  if (body.squash != null && provider !== 'gitLab') return 'squash applies to GitLab only. Choose a squash strategy on this provider.'
  if (body.transitionWorkItems != null && provider !== 'azureDevOps') return 'transitionWorkItems applies to Azure DevOps only.'
  if (typeof body.message === 'string' && body.message.length > MESSAGE_LIMIT) return 'The message of a merge commit can have at most 8000 characters.'
  if (body.bypassPolicies === true) {
    const reason = typeof body.bypassReason === 'string' ? body.bypassReason.trim() : ''
    if (reason.length === 0 || reason.length > REASON_LIMIT) return 'A bypass of branch policies needs a reason of 1 to 500 characters.'
  }
  return null
}

// Why the repository does not allow the options of the merge, or null. GitLab merges with the method of the project and
// squashes as the project allows; a repository that deletes merged branches itself keeps no branch.
function optionProblem(provider: Provider, body: MergeBody, options: MockMergeOptions): string | null {
  if (body.strategy != null) {
    const allowed = provider === 'gitLab'
      ? body.strategy === options.defaultStrategy
      : options.strategies.some((strategy) => strategy.name === body.strategy)
    if (!allowed) return `The repository does not allow the merge strategy ${String(body.strategy)}.`
  }
  const squash = options.squash
  if (body.squash != null && squash && squash.mode !== 'optional' && body.squash !== (squash.mode === 'always')) {
    return squash.mode === 'always' ? 'The project squashes the commits of every merge.' : 'The project does not squash commits.'
  }
  if (body.deleteSourceBranch === false && options.deleteSourceBranch.fixed) return 'The repository deletes merged branches itself.'
  if (body.deleteSourceBranch === true && !options.deleteSourceBranch.available) return 'ProPR deletes no source branch of a pull request from a fork.'
  return null
}

/**
 * The handler of the merge endpoint. `find` returns the pull request of a request in the client of the path, with the
 * stored state, or null when the client does not reach it.
 */
export function pullRequestMergeHandlers(base: string, find: (request: Request, clientId: string) => VoteTarget | null) {
  const notFound = () => HttpResponse.json({ error: 'The client does not reach this pull request.' }, { status: 404 })

  return [
    http.post(`${base}/clients/:clientId/pull-requests/view/merge`, async ({ request, params }) => {
      await delay(400)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const clientId = params.clientId as string
      const target = find(request, clientId)
      if (!target) return notFound()
      const body = await request.json().catch(() => null) as MergeBody | null
      const problem = invalidMerge(target.provider, body)
      if (problem) return HttpResponse.json({ error: problem }, { status: 400 })
      const merge = body!

      const access = mockActionAccess(target)
      if (access.code) return refusal(access.code === 'not_live' ? 409 : 403, access.code, access.message!)
      const provider = PROVIDER_NAMES[target.provider]
      if (merge.bypassPolicies === true) {
        if (target.provider !== 'azureDevOps') return refusal(409, 'action_unsupported', `${provider} has no bypass of branch policies.`)
        if (mockActionRole() !== 'clientAdministrator') {
          return refusal(403, 'bypass_role', `Bypassing branch policies needs your membership in ${target.clientName} with the role Client administrator.`)
        }
      }

      const readiness = access.readiness!
      const entry = access.actions.find((action) => action.name === 'merge')!
      if (!entry.available) {
        return refusal(409, entry.code!, entry.message!, {
          state: entry.code === 'state_changed' ? target.state : null,
          blockers: entry.code === 'merge_blocked' ? readiness.blockers : null,
        })
      }
      const options = mockMergeOptions(target.provider, target.hostBaseUrl, target.repositoryId)
      const optionRefusal = optionProblem(target.provider, merge, options)
      if (optionRefusal) return refusal(409, 'strategy_not_allowed', optionRefusal)
      const revision = target.revision()
      if ((merge.headSha as string).trim().toLowerCase() !== (revision.headSha ?? '').toLowerCase()) {
        return refusal(409, 'revision_changed', 'New commits arrived after you loaded the pull request. Check the new changes before you merge.', { revision })
      }
      // The merge entry is available for a completion that only blocking branch policies keep back when the user may
      // bypass them; without the bypass, Azure DevOps refuses the completion with rejectedByPolicy.
      if (readiness.mergeability === 'blocked' && merge.bypassPolicies !== true) {
        const names = readiness.blockers.map((blocker) => blocker.name).join('; ')
        return refusal(409, 'merge_blocked', `${provider} refused the completion because of the branch policies: ${names}.`, { blockers: readiness.blockers })
      }

      const key = mockVoteKey(target.provider, target.hostBaseUrl, target.repositoryId, target.number)
      const reads = mockCompletionReads(key)
      if (reads !== null) {
        writePullRequestState(key, { state: 'open', closedAt: null, updatedAt: new Date().toISOString(), completionReads: reads })
        return HttpResponse.json({ outcome: 'queued', state: null, access: mockActionAccess(find(request, clientId)!), note: null }, { status: 202 })
      }
      const now = new Date().toISOString()
      writePullRequestState(key, { state: 'merged', closedAt: now, updatedAt: now, completionReads: null })
      const deletes = typeof merge.deleteSourceBranch === 'boolean' ? merge.deleteSourceBranch : options.deleteSourceBranch.default
      const refused = deletes ? mockRefusedBranchDeletion(key) : null
      const note = refused
        ? `${provider} merged the pull request but did not delete the branch ${target.sourceBranch ?? 'of the pull request'} (HTTP ${refused}).`
        : null
      return HttpResponse.json({ outcome: 'merged', state: null, access: mockActionAccess(find(request, clientId)!), note })
    }),
  ]
}
