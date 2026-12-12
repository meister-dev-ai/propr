// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// Mock close, reopening, publishing and conversion to a draft of the PR view. Each action follows the checks of ProPR in
// their order: the write access of the persona, then the entry of the action in action-access, whose state rules
// decide. The action stores the new state in the state store of the merge mocks, so the pull request list, the
// overview, the state of the PR view and action-access agree.
//
// A close keeps whether the pull request was a draft, and a reopening restores the draft, as every provider does: GitHub
// and Azure DevOps keep the draft flag of a closed pull request, and GitLab and Forgejo keep its title. Forgejo marks a
// draft by a prefix of its title. Publishing removes a leading WIP: or [WIP] in upper or lower case, and a draft whose
// title starts with another prefix is refused with action_unsupported. The conversion puts WIP: before the title, and a
// reopened Forgejo pull request with such a title is a draft. GitLab marks a draft by the prefix Draft:, [Draft] or
// (Draft) of its title: publishing removes the prefix, and the conversion puts Draft: before the title. The list entry
// takes the new title with the new state, as ProPR writes the title that the provider answered into the list. Azure
// DevOps removes all votes of a pull request that becomes a draft.

import { http, HttpResponse, delay } from 'msw'
import { mockUnlicensedWrite } from '@/mocks/pullRequestLicenseMocks'
import { storedPullRequestState, writePullRequestState } from '@/mocks/pullRequestStateMocks'
import { clearMockVotes, mockActionAccess, mockVoteKey, type VoteTarget } from '@/mocks/pullRequestVoteMocks'

const ACTIONS = ['close', 'reopen', 'ready', 'draft'] as const
type Action = (typeof ACTIONS)[number]

const OUTCOMES: Record<Action, string> = { close: 'closed', reopen: 'reopened', ready: 'ready', draft: 'drafted' }
const WIP_PREFIX = /^\s*(?:WIP:|\[WIP\])\s*/i
const GITLAB_DRAFT_PREFIX = /^\s*(?:Draft:|\[Draft\]|\(Draft\))\s*/i

const refusal = (status: number, code: string, error: string, extra: Record<string, unknown> = {}) =>
  HttpResponse.json({ error, code, retryAfterSeconds: null, providerStatus: null, ...extra }, { status })

/**
 * The handlers of the four endpoints. `find` returns the pull request of a request in the client of the path, with the
 * stored state and title, or null when the client does not reach it.
 */
export function pullRequestStateActionHandlers(base: string, find: (request: Request, clientId: string) => VoteTarget | null) {
  const notFound = () => HttpResponse.json({ error: 'The client does not reach this pull request.' }, { status: 404 })

  return ACTIONS.map((action) =>
    http.post(`${base}/clients/:clientId/pull-requests/view/${action}`, async ({ request, params }) => {
      await delay(400)
      const unlicensed = mockUnlicensedWrite()
      if (unlicensed) return unlicensed
      const clientId = params.clientId as string
      const target = find(request, clientId)
      if (!target) return notFound()
      const access = mockActionAccess(target)
      if (access.code) return refusal(access.code === 'not_live' ? 409 : 403, access.code, access.message!)
      const entry = access.actions.find((candidate) => candidate.name === action)!
      if (!entry.available) return refusal(409, entry.code!, entry.message!, entry.code === 'state_changed' ? { state: target.state } : {})

      const forgejo = target.provider === 'forgejo'
      const gitLab = target.provider === 'gitLab'
      const current = target.title ?? ''
      let title: string | undefined
      if (forgejo && action === 'ready') {
        if (!WIP_PREFIX.test(current)) {
          return refusal(409, 'action_unsupported', 'Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.')
        }
        title = current.replace(WIP_PREFIX, '')
      }
      if (forgejo && action === 'draft') title = `WIP: ${current}`
      if (gitLab && action === 'ready') title = current.replace(GITLAB_DRAFT_PREFIX, '')
      if (gitLab && action === 'draft') title = `Draft: ${current.replace(GITLAB_DRAFT_PREFIX, '')}`
      const key = mockVoteKey(target.provider, target.hostBaseUrl, target.repositoryId, target.number)
      const reopenedDraft = !!storedPullRequestState(key)?.draft || (forgejo && WIP_PREFIX.test(current)) || (gitLab && GITLAB_DRAFT_PREFIX.test(current))
      const state = action === 'close' ? 'closed' : action === 'draft' || (action === 'reopen' && reopenedDraft) ? 'draft' : 'open'
      const now = new Date().toISOString()
      const closedAt = action === 'close' ? now : null
      writePullRequestState(key, { state, closedAt, updatedAt: now, completionReads: null, title, draft: action === 'close' && target.state === 'draft' })
      if (target.provider === 'azureDevOps' && action === 'draft') clearMockVotes(key)
      return HttpResponse.json({ outcome: OUTCOMES[action], state: null, access: mockActionAccess(find(request, clientId)!), note: null })
    }),
  )
}
