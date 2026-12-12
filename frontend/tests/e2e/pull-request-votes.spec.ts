// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const AZURE_DEVOPS = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187' }
const AZURE_DEVOPS_OWN = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1201' }
const GITHUB = { provider: 'github', host: 'https://github.com', repository: 'acme/storefront', number: '7' }
const GITLAB = { provider: 'gitLab', host: 'https://gitlab.com', repository: '402', number: '5' }
const GITLAB_WITHOUT_TOKEN = { provider: 'gitLab', host: 'https://gitlab.example.com', repository: '301', number: '12' }
const FORGEJO_OWN = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }
const FORGEJO = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '39' }

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

// The mock login signs in as the administrator, so the comment and vote mocks act for the persona that this request
// chooses.
async function actAs(page: Page, name: 'alice' | 'victor') {
  const status = await page.evaluate(async (persona) =>
    (await fetch(`/api/__mock/pull-requests/view/comment-user?name=${persona}`, { method: 'POST' })).status, name)
  expect(status).toBe(200)
}

async function forceNextVote(page: Page, code: string) {
  const status = await page.evaluate(async (outcome) =>
    (await fetch(`/api/__mock/pull-requests/view/vote-outcome?code=${outcome}`, { method: 'POST' })).status, code)
  expect(status).toBe(200)
}

async function openView(page: Page, identity: Record<string, string>) {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...identity, clientId: '1' }))
  await expect(page.getByTestId('pr-view-title')).toBeVisible()
  await expect(page.getByTestId('pr-readiness-line')).toBeVisible()
}

async function openMenu(page: Page) {
  await page.getByTestId('pr-vote-menu-toggle').click()
  const menu = page.getByTestId('pr-vote-menu')
  await expect(menu).toBeVisible()
  return menu
}

// Opens the panel of the account in the header, which holds the token and what limits the user on the pull request.
async function openAccount(page: Page) {
  await page.getByTestId('pr-account').click()
  return page.getByTestId('pr-account-panel')
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The images of the mock providers are answered here, so the test sends no request to the example hosts.
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|gitlab\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('approves an Azure DevOps pull request with suggestions and resets the vote', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  await openView(page, AZURE_DEVOPS)

  const readiness = page.getByTestId('pr-readiness-line')
  await expect(readiness.getByTestId('pr-readiness-summary')).toHaveText('Blocked')
  await expect(readiness.getByTestId('pr-readiness-blocker')).toHaveText(['Minimum number of reviewers (rejected)', 'Build propr-ci (running)'])
  await expect(readiness.getByTestId('pr-readiness-auto-complete')).toHaveText('Auto-complete set by Dana Ops')
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approve')

  const menu = await openMenu(page)
  await expect(menu.getByTestId('pr-vote-account')).toHaveText('Voting as alice with the token Azure DevOps work.')
  await expect(menu.getByTestId('pr-vote-choice-label')).toHaveText(['Approve', 'Approve with suggestions', 'Wait for author', 'Reject'])
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-votes-menu.png` })
  await menu.getByTestId('pr-vote-choice').filter({ hasText: 'Approve with suggestions' }).click()

  // The vote needs no confirmation. The header shows it, and the reviewers of the overview list alice with it.
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approved with suggestions')
  await expect(page.getByTestId('pr-vote-pending')).toHaveCount(0)
  await expect(page.getByTestId('pr-view-votes')).toHaveAttribute('title', /Alice Example approved with suggestions/)

  // The menu marks the vote and ends with the reset, which withdraws it.
  const voted = await openMenu(page)
  await expect(voted.locator('[data-vote="approveWithSuggestions"]')).toHaveAttribute('aria-pressed', 'true')
  await expect(voted.getByTestId('pr-vote-current')).toHaveText('Your vote')
  await expect(voted.getByTestId('pr-vote-choice-label')).toHaveText(['Approve', 'Approve with suggestions', 'Wait for author', 'Reject', 'Reset feedback'])
  await voted.getByTestId('pr-vote-choice').filter({ hasText: 'Reset feedback' }).click()
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approve')
  await expect(page.getByTestId('pr-view-votes')).toHaveAttribute('title', /Alice Example has not voted/)
  expect(pageErrors).toEqual([])
})

test('requests changes on GitHub with a text that the conversation lists as a review', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, GITHUB)

  const readiness = page.getByTestId('pr-readiness-line')
  await expect(readiness.getByTestId('pr-readiness-summary')).toHaveText('Merge conflicts')
  await expect(readiness.getByTestId('pr-readiness-blocker')).toHaveText(['Required approvals are missing'])
  await expect(readiness.getByTestId('pr-readiness-checks')).toHaveText('Checks passed')

  const menu = await openMenu(page)
  await expect(menu.getByTestId('pr-vote-choice-label')).toHaveText(['Approve', 'Request changes…'])
  await menu.getByTestId('pr-vote-choice').filter({ hasText: 'Request changes' }).click()

  const dialog = page.getByTestId('pr-change-request-dialog')
  await expect(dialog.getByRole('heading')).toHaveText('Request changes on #7')
  await expect(dialog.getByTestId('comment-composer-text')).toBeFocused()
  await expect(dialog.getByTestId('comment-composer-submit')).toBeDisabled()
  await dialog.getByTestId('comment-composer-text').fill('Please show the **delivery date** below the total.')
  await dialog.getByTestId('comment-composer-preview-mode').click()
  await expect(dialog.getByTestId('comment-composer-preview').locator('strong')).toHaveText('delivery date')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-votes-change-request.png` })
  await dialog.getByTestId('comment-composer-write').click()
  await dialog.getByTestId('comment-composer-text').press('Control+Enter')

  await expect(dialog).toHaveCount(0)
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Changes requested')
  const review = page.getByTestId('pr-panel-conversation').getByTestId('retained-thread').filter({ hasText: 'below the total' })
  await expect(review.getByTestId('thread-review-state')).toHaveText('Review: Changes requested')
})

test('approves a GitLab merge request and revokes the approval', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, GITLAB)

  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['0 of 1 required approvals'])
  // The main part of the button approves while alice has not voted, and her approval completes the required approvals.
  await page.getByTestId('pr-vote-main').click()
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approved')
  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Ready to merge')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveCount(0)
  const activity = page.getByTestId('pr-panel-conversation')

  const menu = await openMenu(page)
  await expect(menu.getByTestId('pr-vote-choice-label')).toHaveText(['Approve', 'Request changes', 'Revoke approval'])
  await expect(menu.locator('[data-vote="approve"]')).toHaveAttribute('aria-pressed', 'true')
  await menu.getByTestId('pr-vote-choice').filter({ hasText: 'Revoke approval' }).click()
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approve')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['0 of 1 required approvals'])
  await expect(activity).toContainText('revoked the approval')
  // The focus returns to the toggle of the menu once the vote has ended.
  await expect(page.getByTestId('pr-vote-menu-toggle')).toBeFocused()

  // A change request is withdrawn under the name that GitLab gives it.
  await (await openMenu(page)).getByTestId('pr-vote-choice').filter({ hasText: 'Request changes' }).click()
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Changes requested')
  await expect((await openMenu(page)).getByTestId('pr-vote-choice-label').last()).toHaveText('Remove change request')
})

test('links a user without a token for the host to the Source control accounts', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, GITLAB_WITHOUT_TOKEN)

  await expect(page.getByTestId('pr-vote-control')).toHaveCount(0)
  await expect(page.getByTestId('pr-account')).toHaveText('Connect your account')
  const reason = await openAccount(page)
  await expect(reason).toContainText('add a source control account for acme/platform on gitlab.example.com in your settings.')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['The pipeline is still running (running)'])

  // The settings open in a new browser tab, so the PR view stays in this one.
  const [settings] = await Promise.all([page.context().waitForEvent('page'), reason.getByTestId('comment-settings-link').click()])
  await settings.waitForURL(/\/settings\?tab=scm-accounts$/)
  await expect(settings.getByTestId('settings-scm-accounts-tab')).toHaveClass(/active/)
  await expect(page).toHaveURL(/\/pull-requests\/view\?/)
})

test('shows a Client viewer the readiness line and no vote control', async ({ page }) => {
  await login(page)
  await actAs(page, 'victor')
  await openView(page, FORGEJO_OWN)

  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Blocked')
  await expect(page.getByTestId('pr-readiness-blocker')).toHaveText(['0 of 1 required approvals', 'ci/build (failed)'])
  await expect(page.getByTestId('pr-readiness-checks')).toHaveCount(0)
  await expect(page.getByTestId('pr-account')).toHaveText('Read only')
  await expect((await openAccount(page)).getByTestId('comment-access-reason')).toContainText('Your role in Acme Corp allows reading this pull request.')
  await expect(page.getByTestId('pr-vote-control')).toHaveCount(0)
  await expect(page.getByTestId('comment-settings-link')).toHaveCount(0)
})

test('offers to load the new commits after a vote on an earlier head commit, and the list follows the vote', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, FORGEJO)
  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Ready to merge')

  await forceNextVote(page, 'revision_changed')
  await page.getByTestId('pr-vote-main').click()
  const notice = page.getByTestId('pr-vote-notice')
  await expect(notice).toContainText('The pull request has new commits. Load them and check the changes before you vote.')
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approve')
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-votes-new-commits.png` })

  await notice.getByTestId('pr-vote-load-new-commits').click()
  await expect(notice).toHaveCount(0)
  await expect(page.getByTestId('pr-tab-changes')).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByTestId('pr-panel-changes').getByText('cart.ts').first()).toBeVisible()

  await page.getByTestId('pr-vote-main').click()
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approved')

  await page.goto('/pull-requests')
  const row = page.getByTestId('pull-request-row').filter({ hasText: 'retry payment webhooks' })
  await expect(row.getByTestId('pull-request-votes')).toHaveText('Approved')
})

test('notes an approval of the author on Azure DevOps and links a refused token to the settings', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, AZURE_DEVOPS_OWN)

  await expect(page.getByTestId('pr-readiness-summary')).toHaveText('Checking mergeability')
  await expect((await openAccount(page)).getByTestId('pr-account-notes'))
    .toContainText('Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes.')
  await page.keyboard.press('Escape')

  await forceNextVote(page, 'token_permission')
  await page.getByTestId('pr-vote-main').click()
  const notice = page.getByTestId('pr-vote-notice')
  await expect(notice).toContainText('Azure DevOps refused to cast the vote with your token (HTTP 403).')
  await expect(notice.getByTestId('comment-settings-link')).toBeVisible()
  await expect(page.getByTestId('pr-vote-main')).toHaveText('Approve')
})

test('disables the vote button on the own pull request on Forgejo with the reason', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  await openView(page, FORGEJO_OWN)

  const message = 'Forgejo does not let authors approve or reject their own pull requests.'
  await expect(page.getByTestId('pr-vote-main')).toBeDisabled()
  await expect(page.getByTestId('pr-vote-main')).toHaveAttribute('title', message)
  await expect((await openAccount(page)).getByTestId('pr-account-notes')).toContainText(message)
})
