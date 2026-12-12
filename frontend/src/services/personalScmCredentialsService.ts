// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'

type GeneratedCredential = components['schemas']['PersonalScmCredentialResponse']
type GeneratedOptions = components['schemas']['PersonalScmCredentialOptionsResponse']
type GeneratedTokenCheck = components['schemas']['PersonalScmTokenCheckResponse']
type GeneratedRepository = components['schemas']['PersonalScmRepositoryResponse']

export type ScmProvider = components['schemas']['ScmProvider']
export type PersonalScmRepositorySelection = components['schemas']['PersonalScmRepositorySelection']
// The API refuses a create or update request without a repository selection, so these types require one, although the
// generated schema marks every request property optional.
export type CreatePersonalScmCredentialRequest = components['schemas']['CreatePersonalScmCredentialRequest'] & {
  repositorySelection: PersonalScmRepositorySelection
}
export type UpdatePersonalScmCredentialRequest = components['schemas']['UpdatePersonalScmCredentialRequest'] & {
  repositorySelection: PersonalScmRepositorySelection
}
export type CheckPersonalScmTokenRequest = components['schemas']['CheckPersonalScmTokenRequest']

export interface PersonalScmRepository {
  externalRepositoryId: string
  projectPath: string
  displayName: string
}

export interface PersonalScmCredential {
  id: string
  provider: ScmProvider
  hostBaseUrl: string
  scopePath: string
  displayName: string
  accountLogin: string
  repositorySelection: PersonalScmRepositorySelection
  repositories: PersonalScmRepository[]
  createdAt: string
  updatedAt: string
  lastVerifiedAt: string | null
  lastVerificationError: string | null
}

export interface PersonalScmTarget {
  provider: ScmProvider
  hostBaseUrl: string
  scopes: Array<{ scopePath: string; displayName: string }>
}

export interface PersonalScmCredentialOptions {
  personalTokensPermitted: boolean
  targets: PersonalScmTarget[]
}

export interface PersonalScmTokenCheck {
  accountLogin: string
  repositories: PersonalScmRepository[]
}

// The API always fills these fields; the generated schema marks every response property optional, so the
// service fills the gaps once instead of every component checking each field.
function toRepository(repository: GeneratedRepository): PersonalScmRepository {
  return {
    externalRepositoryId: repository.externalRepositoryId ?? '',
    projectPath: repository.projectPath ?? '',
    displayName: repository.displayName ?? repository.projectPath ?? '',
  }
}

function toCredential(credential: GeneratedCredential): PersonalScmCredential {
  return {
    id: credential.id ?? '',
    provider: credential.provider ?? 'github',
    hostBaseUrl: credential.hostBaseUrl ?? '',
    scopePath: credential.scopePath ?? '',
    displayName: credential.displayName ?? '',
    accountLogin: credential.accountLogin ?? '',
    repositorySelection: credential.repositorySelection ?? 'all',
    repositories: (credential.repositories ?? []).map(toRepository),
    createdAt: credential.createdAt ?? '',
    updatedAt: credential.updatedAt ?? '',
    lastVerifiedAt: credential.lastVerifiedAt ?? null,
    lastVerificationError: credential.lastVerificationError ?? null,
  }
}

function toOptions(options: GeneratedOptions): PersonalScmCredentialOptions {
  return {
    personalTokensPermitted: options.personalTokensPermitted === true,
    targets: (options.targets ?? []).map((target) => ({
      provider: target.provider ?? 'github',
      hostBaseUrl: target.hostBaseUrl ?? '',
      scopes: (target.scopes ?? []).map((scope) => ({
        scopePath: scope.scopePath ?? '',
        displayName: scope.displayName ?? scope.scopePath ?? '',
      })),
    })),
  }
}

function toTokenCheck(check: GeneratedTokenCheck): PersonalScmTokenCheck {
  return { accountLogin: check.accountLogin ?? '', repositories: (check.repositories ?? []).map(toRepository) }
}

export async function getPersonalScmCredentialOptions(): Promise<PersonalScmCredentialOptions> {
  const { data, error } = await createAdminClient().GET('/users/me/scm-credentials/options')
  if (!data) throw new Error(getApiErrorMessage(error, 'Could not load the hosts of your clients.'))
  return toOptions(data)
}

export async function listPersonalScmCredentials(): Promise<PersonalScmCredential[]> {
  const { data, error } = await createAdminClient().GET('/users/me/scm-credentials')
  if (!data) throw new Error(getApiErrorMessage(error, 'Could not load your source control accounts.'))
  return data.map(toCredential)
}

export async function checkPersonalScmToken(request: CheckPersonalScmTokenRequest): Promise<PersonalScmTokenCheck> {
  const { data, error } = await createAdminClient().POST('/users/me/scm-credentials/check', { body: request })
  if (!data) throw new Error(getApiErrorMessage(error, 'The token could not be checked.'))
  return toTokenCheck(data)
}

export async function createPersonalScmCredential(request: CreatePersonalScmCredentialRequest): Promise<PersonalScmCredential> {
  const { data, error } = await createAdminClient().POST('/users/me/scm-credentials', { body: request })
  if (!data) throw new Error(getApiErrorMessage(error, 'The token could not be saved.'))
  return toCredential(data)
}

export async function updatePersonalScmCredential(
  credentialId: string,
  request: UpdatePersonalScmCredentialRequest,
): Promise<PersonalScmCredential> {
  const { data, error } = await createAdminClient().PUT('/users/me/scm-credentials/{credentialId}', {
    params: { path: { credentialId } },
    body: request,
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'The token could not be changed.'))
  return toCredential(data)
}

export async function verifyPersonalScmCredential(credentialId: string): Promise<PersonalScmCredential> {
  const { data, error } = await createAdminClient().POST('/users/me/scm-credentials/{credentialId}/verify', {
    params: { path: { credentialId } },
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'The token could not be verified.'))
  return toCredential(data)
}

export async function listPersonalScmCredentialRepositories(credentialId: string): Promise<PersonalScmTokenCheck> {
  const { data, error } = await createAdminClient().GET('/users/me/scm-credentials/{credentialId}/repositories', {
    params: { path: { credentialId } },
  })
  if (!data) throw new Error(getApiErrorMessage(error, 'The repositories of the token could not be loaded.'))
  return toTokenCheck(data)
}

export async function deletePersonalScmCredential(credentialId: string): Promise<void> {
  const { response, error } = await createAdminClient().DELETE('/users/me/scm-credentials/{credentialId}', {
    params: { path: { credentialId } },
  })
  if (!response.ok) throw new Error(getApiErrorMessage(error, 'The token could not be deleted.'))
}
