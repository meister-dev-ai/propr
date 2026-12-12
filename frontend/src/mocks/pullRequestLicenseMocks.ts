// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// The capability `pull-request-actions` of the mock installation, which covers commenting on pull requests and the pull
// request actions of the pull request hub. The mock offers the capability while the mock installation has a license and
// no override turns the capability off. POST {base}/__mock/pull-requests/actions-license?enabled=false stands for a
// license that does not include the capability, and enabled=true takes that back. The switch stays in the local storage
// of the browser, as the other mock switches of the pull request hub do.
//
// Without the capability, the access answers of the comment and action mocks carry the code `unlicensed` with the
// message of the capability, and every write answers 409 with the payload of an unavailable capability before any other
// check, as ProPR answers it.

import { http, HttpResponse } from 'msw'

/** The key of the capability. */
export const PULL_REQUEST_ACTIONS_KEY = 'pull-request-actions'

/** The message of a license that does not include the capability, as ProPR words it. */
export const NOT_IN_LICENSE_MESSAGE = "This installation's license does not cover pull request actions. A license that includes them is required."

/** The message of an installation without a license, as ProPR words it. */
export const COMMERCIAL_REQUIRED_MESSAGE =
  'A commercial license is required to comment on pull requests and to take pull request actions in ProPR, including in self-hosted deployments.'

const SWITCH_KEY = 'propr.mock.pullRequestActionsLicense'
const memory = new Map<string, string>()

// Whether the memory holds the switch. A write that the local storage refuses, for example because its quota is used up,
// goes to the memory, and reads take the memory until a later write to the local storage succeeds. Otherwise a read would
// return the older value of the local storage and the switch would have no effect.
let inMemory = false

/** The availability and message of the capability, as the licensing mocks of the installation resolve it. */
export interface MockPullRequestActionsCapability {
  isAvailable: boolean
  message: string | null
  reason?: string | null
}

// The resolver of the capability. The licensing mocks of the installation register theirs, which applies the license
// and the overrides; without one, the switch alone decides.
let resolve: () => MockPullRequestActionsCapability = () => ({
  isAvailable: mockPullRequestActionsIncluded(),
  message: mockPullRequestActionsIncluded() ? null : NOT_IN_LICENSE_MESSAGE,
  reason: mockPullRequestActionsIncluded() ? null : 'notInLicense',
})

function read(): string | null {
  if (!inMemory) {
    try {
      if (globalThis.localStorage) return globalThis.localStorage.getItem(SWITCH_KEY)
    } catch {
      // The memory holds the switch when the local storage refuses access.
    }
  }
  return memory.get(SWITCH_KEY) ?? null
}

function write(value: string | null): void {
  try {
    if (globalThis.localStorage) {
      if (value === null) globalThis.localStorage.removeItem(SWITCH_KEY)
      else globalThis.localStorage.setItem(SWITCH_KEY, value)
      inMemory = false
      memory.delete(SWITCH_KEY)
      return
    }
  } catch {
    // The memory holds the switch when the local storage refuses access.
  }
  inMemory = true
  if (value === null) memory.delete(SWITCH_KEY)
  else memory.set(SWITCH_KEY, value)
}

/** Whether the license of the mock installation includes the capability, which the switch decides. */
export function mockPullRequestActionsIncluded(): boolean {
  return read() !== 'excluded'
}

/** Registers how the licensing mocks of the installation resolve the capability. */
export function registerMockPullRequestActionsCapability(resolver: () => MockPullRequestActionsCapability): void {
  resolve = resolver
}

/** The refusal of the access answers without the capability, or null while the capability is available. */
export function mockUnlicensedAccess(): { code: 'unlicensed'; message: string } | null {
  const capability = resolve()
  if (capability.isAvailable) return null
  return { code: 'unlicensed', message: capability.message ?? COMMERCIAL_REQUIRED_MESSAGE }
}

/** The answer of a write without the capability, or null while the capability is available. */
export function mockUnlicensedWrite() {
  const capability = resolve()
  if (capability.isAvailable) return null
  return HttpResponse.json(
    {
      error: 'premium_feature_unavailable',
      feature: PULL_REQUEST_ACTIONS_KEY,
      message: capability.message ?? COMMERCIAL_REQUIRED_MESSAGE,
      reason: capability.reason ?? 'noLicense',
    },
    { status: 409 },
  )
}

/** The handler of the switch. */
export function pullRequestLicenseHandlers(base: string) {
  return [
    http.post(`${base}/__mock/pull-requests/actions-license`, ({ request }) => {
      const enabled = new URL(request.url).searchParams.get('enabled') !== 'false'
      write(enabled ? null : 'excluded')
      return HttpResponse.json({ enabled })
    }),
  ]
}
