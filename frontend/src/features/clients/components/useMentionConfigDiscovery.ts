// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { useConnectionDiscovery } from '@/composables/useConnectionDiscovery'

/** Supplies connection-scoped selection for mention configuration. */
export function useMentionConfigDiscovery(clientId: () => string, active: () => boolean = () => true) {
  return useConnectionDiscovery(clientId, 'mention', active)
}
