// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import type { ChatDefinitionOwner } from '@/services/chatService'

const OWNERS: Record<ChatDefinitionOwner, string> = { tenant: 'tenant', client: 'client', builtIn: 'ProPR' }

interface Named {
  id: string
  owner: ChatDefinitionOwner
  name: string
}

/** The name of a definition. When the tenant, the client or ProPR offer the same name, the owner follows in parentheses. */
export function definitionLabel(definition: Named, offered: readonly Named[]): string {
  const name = definition.name.toLowerCase()
  const shared = offered.some(other => other.id !== definition.id && other.name.toLowerCase() === name)
  return shared ? `${definition.name} (${OWNERS[definition.owner]})` : definition.name
}

/** Who wrote the definition, as the list of the applying definitions shows it. */
export function ownerOf(definition: Named): string {
  return definition.owner === 'builtIn' ? 'ProPR' : definition.owner === 'tenant' ? 'Tenant' : 'Client'
}
