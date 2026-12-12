// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

// The retained-archive endpoints resolve the owning connection server-side, so reads are keyed on
// repository + pull request alone. The mock serves data for repository `backend-service`, PR #42.
const SCOPE_PATH = 'https://dev.azure.com/acme'
const ARCHIVE_REPOSITORY_ID = 'backend-service'
const ARCHIVE_PR_ID = '42'

// The mock retains provenance on the file-anchored AI comment: this is the review run that
// produced it, surfaced as the "View trace" link's target (`/jobs/{id}/protocol?clientId=1`).
const TRACE_JOB_ID = '11111111-2222-3333-4444-555555555555'
const EXPECTED_TRACE_HREF = `/jobs/${TRACE_JOB_ID}/protocol?clientId=1`

async function login(page: Page): Promise<void> {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

function prReviewUrl(overrides: Record<string, string> = {}): string {
  const query = new URLSearchParams({
    clientId: '1',
    providerScopePath: SCOPE_PATH,
    providerProjectKey: 'proj-x',
    repositoryId: ARCHIVE_REPOSITORY_ID,
    pullRequestId: ARCHIVE_PR_ID,
    ...overrides,
  })
  return `/pr-review?${query.toString()}`
}

test('renders retained threads, files, badges, and the selected file diff across the tabs', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  // The mock reads the changes of this pull request live. Here the provider refuses the credentials, so the Changes tab
  // shows the retained files and diffs.
  await page.addInitScript(() => {
    const original = window.fetch.bind(window)
    window.fetch = async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url, location.href)
      if (!url.pathname.endsWith('/pull-requests/view/files')) return original(input, init)
      const refused = { source: 'unavailable', readAt: null, liveFailure: 'refused', liveFailureMessage: null, revision: null, compareTo: null, lastReviewedHeadSha: null, files: [] }
      return new Response(JSON.stringify(refused), { headers: { 'Content-Type': 'application/json' } })
    }
  })

  await login(page)
  await page.goto(prReviewUrl())

  await expect(page.getByTestId('pr-view-title')).toBeVisible()

  // Conversation is the default tab.
  await expect(page.getByTestId('pr-tab-conversation')).toHaveClass(/tab-active/)

  // --- Conversation tab: PR-level discussion + file-anchored threads shown together. ---
  await page.getByTestId('pr-tab-conversation').click()

  // Assertions are scoped to the active panel: both panels stay mounted (v-show), so querying the page globally would
  // match the inactive panel's elements too.
  const conversation = page.getByTestId('pr-panel-conversation')

  // No pull request list of the client covers the repository, so the conversation comes from the retained threads.
  await expect(conversation.getByTestId('conversation-source-notice')).toContainText('The threads below come from the data that ProPR retained for this client.')
  await expect(conversation.getByTestId('conversation-error')).toHaveCount(0)

  // The pull-request-level discussion is part of the conversation.
  await expect(conversation.getByText('Can we double-check the token refresh path before merging?')).toBeVisible()

  // The file-anchored AI comment (distinct AI marker) and the human comment and status are shown.
  const aiComment = conversation.getByTestId('retained-comment-ai').first()
  await expect(aiComment).toBeVisible()
  await expect(aiComment).toContainText('This handler swallows the rejected token error')
  await expect(aiComment.getByText('AI', { exact: true })).toBeVisible()
  await expect(conversation.getByTestId('retained-comment-human').first()).toBeVisible()
  await expect(conversation.getByTestId('retained-thread-status').first()).toBeVisible()

  // The AI comment carries provenance, so it links to its originating review run's trace.
  const aiTraceLink = aiComment.getByTestId('comment-trace-link')
  await expect(aiTraceLink).toBeVisible()
  await expect(aiTraceLink).toHaveAttribute('href', EXPECTED_TRACE_HREF)

  // The PR-level human comment recorded no origin, so it shows no trace link.
  const humanComment = conversation.getByTestId('retained-comment-human').first()
  await expect(humanComment.getByTestId('comment-trace-link')).toHaveCount(0)

  // --- Changes tab: file list + change-type/comment badges + diffs of all files or the selected file. ---
  await page.getByTestId('pr-tab-changes').click()

  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('retained-archive-section')).toBeVisible()
  await expect(changes.getByTestId('changes-source-text')).toHaveText(
    'ProPR could not read the changes from the provider. The provider refused the credentials of the source control connection of this client.'
    + ' The files and diffs below come from the data that ProPR retained for this client.')
  await expect(changes.getByTestId('changes-comparison')).toHaveCount(0)

  const fileItems = changes.getByTestId('retained-file-item')
  await expect(fileItems).toHaveCount(2)
  await expect(changes.locator('[data-file-path="src/auth/middleware.ts"]')).toBeVisible()
  await expect(changes.locator('[data-file-path="src/auth/tokens.ts"]')).toBeVisible()
  await expect(changes.getByTestId('retained-file-change-type').first()).toBeVisible()
  await expect(changes.getByTestId('retained-file-comment-badge')).toBeVisible()

  // Without a selection, the diff pane shows the diffs of all changed files.
  await expect(changes.getByTestId('browser-diff-section')).toHaveCount(2)
  await expect(changes.locator('[data-diff-file-path="src/auth/middleware.ts"]')).toContainText('UnauthorizedError')
  await expect(changes.locator('[data-diff-file-path="src/auth/tokens.ts"]')).toContainText('return decode(token)')

  // Selecting a file shows only its diff.
  await changes.locator('[data-file-path="src/auth/middleware.ts"]').click()

  await expect(changes.getByTestId('browser-diff-section')).toHaveCount(1)
  await expect(changes.getByTestId('diff-viewer')).toBeVisible()
  await expect(changes.getByTestId('diff-file-path')).toContainText('src/auth/middleware.ts')
  await expect(changes.getByTestId('diff-viewer')).toContainText('UnauthorizedError')

  // The file-anchored thread (line 42) renders INLINE, inside the diff, at its line.
  const inlineThread = changes.getByTestId('diff-viewer').getByTestId('inline-thread')
  await expect(inlineThread).toBeVisible()
  await expect(inlineThread).toHaveAttribute('data-line', '42')
  await expect(inlineThread).toContainText('This handler swallows the rejected token error')
  await expect(inlineThread.getByTestId('inline-comment-ai')).toBeVisible()

  // The inline AI comment surfaces the same "View trace" link to its originating run.
  const inlineTraceLink = inlineThread.getByTestId('inline-comment-ai').getByTestId('comment-trace-link')
  await expect(inlineTraceLink).toBeVisible()
  await expect(inlineTraceLink).toHaveAttribute('href', EXPECTED_TRACE_HREF)

  // The inline human reply has no recorded origin, so it shows no trace link.
  await expect(inlineThread.getByTestId('inline-comment-human').getByTestId('comment-trace-link')).toHaveCount(0)

  // Every thread for this file anchored, so the below-diff unanchored fallback is absent.
  await expect(changes.getByTestId('retained-thread-panel')).toHaveCount(0)

  expect(pageErrors).toEqual([])
})

test('shows the empty notices of the conversation and the Changes tab when no data is retained for the pull request', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))

  await login(page)

  // A repository + pull request with nothing retained: the read endpoints return empty arrays
  // (and 404 for diffs), so the tab degrades to a calm empty notice.
  await page.goto(prReviewUrl({ repositoryId: 'unknown-repo' }))

  await expect(page.getByTestId('pr-view-title')).toBeVisible()

  await page.getByTestId('pr-tab-conversation').click()

  // ProPR could not read the conversation and retained no threads, so the conversation shows a notice and stays empty.
  const conversation = page.getByTestId('pr-panel-conversation')
  await expect(conversation.getByTestId('conversation-source-notice')).toContainText('it retained no threads of this pull request for this client')
  await expect(conversation.getByTestId('retained-thread-empty')).toHaveText('ProPR could not read the conversation and retained no threads of this pull request.')

  // No error state and no diff: a clean degrade, not a failure.
  await expect(conversation.getByTestId('conversation-error')).toHaveCount(0)
  await expect(conversation.getByTestId('diff-viewer')).toHaveCount(0)

  // The Changes tab degrades the same way: ProPR could not read the changes live and retained no diffs.
  await page.getByTestId('pr-tab-changes').click()
  const changes = page.getByTestId('pr-panel-changes')
  await expect(changes.getByTestId('changes-source-text')).toHaveText(
    'ProPR could not read the changes from the provider. No crawl configuration, webhook configuration or enabled scope of this client covers the repository.')
  await expect(changes.getByTestId('retained-empty')).toBeVisible()

  expect(pageErrors).toEqual([])
})
