// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { createAdminClient, getApiErrorMessage } from '@/services/api'
import type { components } from '@/types'

export type PullRequestListSelection = components['schemas']['PullRequestListSelectionResponse']
export type PullRequestListRepository = components['schemas']['PullRequestListRepositoryResponse']
export type PullRequestListRepositoryOption = components['schemas']['PullRequestListRepositoryOptionResponse']
export type PullRequestListProject = components['schemas']['ScmDiscoveryProjectOption']

const base = '/clients/{clientId}/provider-connections/{connectionId}/pull-request-list' as const

/** Reads the repositories of a connection that the pull request list shows. */
export async function getPullRequestListSelection(clientId: string, connectionId: string): Promise<PullRequestListSelection> {
  const { data, error, response } = await createAdminClient().GET(base, { params: { path: { clientId, connectionId } } })
  if (!response.ok || !data) throw new Error(getApiErrorMessage(error, 'The selected repositories could not be loaded.'))
  return data
}

/** Lists the projects of an organization scope, for a provider with projects. */
export async function listPullRequestListProjects(clientId: string, connectionId: string, scopeId: string): Promise<PullRequestListProject[]> {
  const { data, error, response } = await createAdminClient().GET(`${base}/scopes/{scopeId}/projects`, {
    params: { path: { clientId, connectionId, scopeId } },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'The projects could not be loaded.'))
  return data ?? []
}

/** Lists the repositories of a scope, or of one project of the scope, with their selection. */
export async function listPullRequestListOptions(
  clientId: string,
  connectionId: string,
  scopeId: string,
  projectId?: string,
): Promise<PullRequestListRepositoryOption[]> {
  const { data, error, response } = await createAdminClient().GET(`${base}/scopes/{scopeId}/repositories`, {
    params: { path: { clientId, connectionId, scopeId }, query: { projectId } },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'The repositories could not be loaded.'))
  return data ?? []
}

/** Replaces the selected repositories of a scope, or of one project of the scope. */
export async function savePullRequestListRepositories(
  clientId: string,
  connectionId: string,
  scopeId: string,
  projectId: string | undefined,
  repositoryIds: string[],
): Promise<PullRequestListRepository[]> {
  const { data, error, response } = await createAdminClient().PUT(`${base}/scopes/{scopeId}/repositories`, {
    params: { path: { clientId, connectionId, scopeId } },
    body: { projectId: projectId ?? null, repositoryIds },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'The selection could not be saved.'))
  return data ?? []
}

/** Removes one repository from the pull request list. */
export async function removePullRequestListRepository(clientId: string, connectionId: string, selectionId: string): Promise<void> {
  const { error, response } = await createAdminClient().DELETE(`${base}/repositories/{selectionId}`, {
    params: { path: { clientId, connectionId, selectionId } },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'The repository could not be removed.'))
}
