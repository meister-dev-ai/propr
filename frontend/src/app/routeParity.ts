// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

/**
 * Route parity contract used by tests to keep the frontend router aligned with
 * the documented route inventory in
 * `specs/062-vuetify-frontend-rebuild/contracts/frontend-ui-parity.md`.
 */

export interface RouteParityItem {
  /** Stable route name; matches the route table in the parity contract. */
  id: string
  /** User-facing workflow covered by the route. */
  workflowName: string
}

export const routeParity: RouteParityItem[] = [
  { id: 'home', workflowName: 'Role-aware default redirect' },
  { id: 'login', workflowName: 'Platform recovery sign-in' },
  { id: 'login-callback', workflowName: 'Sign-in completion through an identity provider of the installation' },
  { id: 'extension-consent', workflowName: 'Consent to browser extension access through the current website session' },
  { id: 'tenant-directory', workflowName: 'Tenant directory access' },
  { id: 'tenant-login', workflowName: 'Tenant-scoped sign-in' },
  { id: 'tenant-login-callback', workflowName: 'External tenant sign-in completion' },
  { id: 'tenant-settings', workflowName: 'Tenant admin settings' },
  { id: 'tenant-members', workflowName: 'Tenant member administration' },
  { id: 'clients', workflowName: 'Client access' },
  { id: 'reviews', workflowName: 'Authenticated review history' },
  { id: 'pull-requests', workflowName: 'Pull requests of the accessible clients' },
  { id: 'pull-request-view', workflowName: 'PR view of one pull request through a client' },
  { id: 'job-protocol', workflowName: 'Review diagnostics' },
  { id: 'settings', workflowName: 'Account settings' },
  { id: 'sign-in-link', workflowName: 'Confirmation of a tenant sign-in link' },
  { id: 'users', workflowName: 'Platform admin user management' },
  { id: 'thread-memory', workflowName: 'Platform admin thread memory diagnostics' },
  { id: 'provider-settings', workflowName: 'Platform provider activation' },
  { id: 'provider-add-ins', workflowName: 'Platform admin AI provider add-in inventory' },
  { id: 'licensing', workflowName: 'Platform admin licensing' },
  { id: 'usage-statistics', workflowName: 'Platform admin anonymous usage statistics' },
  { id: 'elevations', workflowName: 'Platform admin elevations into tenant content' },
  { id: 'runners', workflowName: 'Tenant admin runners' },
  { id: 'client-detail-providers', workflowName: 'Client provider shortcut' },
  { id: 'pr-review', workflowName: 'Redirect of old PR review links to the PR view' },
  { id: 'access-denied', workflowName: 'Access denied display' },
  { id: 'client-detail', workflowName: 'Client detail' },
  { id: 'client-procursor-source-events', workflowName: 'ProCursor source event diagnostics' },
]

export const routeParityIds = routeParity.map((item) => item.id)
