// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { components } from '@/types'
import { createAdminClient, getApiErrorMessage } from '@/services/api'

export type ClientConfigurationSource = components['schemas']['ClientConfigurationSource']
export type ClientConfigurationSourceConnections = components['schemas']['ClientConfigurationSourceConnections']
export type ClientConfigurationCopyRequest = components['schemas']['ClientConfigurationCopyRequest']

export async function listConfigurationSources(clientId: string): Promise<ClientConfigurationSource[]> {
  const { data, error } = await createAdminClient().GET('/clients/{clientId}/configuration-copy/sources', {
    params: { path: { clientId } },
  })
  if (!data) {
    throw new Error(getApiErrorMessage(error, 'Could not load source clients.'))
  }
  return data
}

export async function listConfigurationSourceConnections(
  clientId: string,
  sourceClientId: string,
): Promise<ClientConfigurationSourceConnections> {
  const { data, error } = await createAdminClient().GET('/clients/{clientId}/configuration-copy/sources/{sourceClientId}', {
    params: { path: { clientId, sourceClientId } },
  })
  if (!data) {
    throw new Error(getApiErrorMessage(error, 'Could not load the source connections.'))
  }
  return data
}

export async function copyClientConfiguration(clientId: string, body: ClientConfigurationCopyRequest): Promise<void> {
  const { response, error } = await createAdminClient().POST('/clients/{clientId}/configuration-copy', {
    params: { path: { clientId } },
    body,
  })
  if (!response.ok) {
    throw new Error(getApiErrorMessage(error, 'Could not copy the configuration.'))
  }
}
