// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

const AZURE_DEVOPS = { provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'repo-propr', number: '1187' }
const GITHUB = { provider: 'github', host: 'https://github.com', repository: 'acme/storefront', number: '7' }
const GITLAB = { provider: 'gitLab', host: 'https://gitlab.example.com', repository: '301', number: '12' }
const FORGEJO = { provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42' }

async function login(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
}

// The mock login signs in as the administrator, so the comment mocks act for the persona that this request chooses.
async function actAs(page: Page, name: 'alice' | 'victor') {
  const status = await page.evaluate(async (persona) =>
    (await fetch(`/api/__mock/pull-requests/view/comment-user?name=${persona}`, { method: 'POST' })).status, name)
  expect(status).toBe(200)
}

async function forceNextWrite(page: Page, code: string) {
  const status = await page.evaluate(async (outcome) =>
    (await fetch(`/api/__mock/pull-requests/view/comment-outcome?code=${outcome}`, { method: 'POST' })).status, code)
  expect(status).toBe(200)
}

async function openConversation(page: Page, identity: Record<string, string>) {
  await page.goto('/pull-requests/view?' + new URLSearchParams({ ...identity, clientId: '1' }))
  const conversation = page.getByTestId('pr-panel-conversation')
  await expect(conversation.getByTestId('retained-thread').first()).toBeVisible()
  return conversation
}

const thread = (page: Page, threadId: string) => page.getByTestId('pr-panel-conversation').locator(`[data-thread-id="${threadId}"]`)

// Opens the panel of the account in the header, which holds the token and what limits the user on the pull request.
async function openAccount(page: Page) {
  await page.getByTestId('pr-account').click()
  return page.getByTestId('pr-account-panel')
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the PR view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  // The images of the mock providers are answered here, so the test sends no request to the example hosts.
  await page.route(/^https:\/\/(git\.example\.com|gitlab\.example\.com|github\.com|dev\.azure\.com)\//, (route) => route.fulfill({ status: 404, body: '' }))
})

test('posts a general comment and a reply on Azure DevOps and sets a status from the menu of the chip', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page, AZURE_DEVOPS)

  await expect(page.getByTestId('pr-account')).toHaveText('alice')
  await expect((await openAccount(page)).getByTestId('comment-access-account')).toHaveText('You act as alice with the token Azure DevOps work.')
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-comments-account.png` })
  await page.keyboard.press('Escape')
  await expect(page.getByTestId('pr-account-panel')).toHaveCount(0)

  // The composer opens above the threads and takes the focus.
  await conversation.getByTestId('conversation-add-comment').click()
  const composer = conversation.getByTestId('conversation-stream').getByTestId('comment-composer')
  await expect(composer.getByTestId('comment-composer-text')).toBeFocused()
  await composer.getByTestId('comment-composer-text').fill('Ready to merge once the **rounding** is fixed.\n\n- Cart\n- Checkout')
  await expect(composer.getByTestId('comment-composer-count')).toHaveText('65 / 8,000')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-comments-composer-write.png` })
  await composer.getByTestId('comment-composer-preview-mode').click()
  await expect(composer.getByTestId('comment-composer-preview').locator('strong')).toHaveText('rounding')
  await page.screenshot({ path: `${SCREENSHOTS}/pr-comments-composer-preview.png` })
  await composer.getByTestId('comment-composer-write').click()
  await composer.getByTestId('comment-composer-text').press('Control+Enter')

  // The new thread stands at the end of the stream, written by alice.
  await expect(composer).toHaveCount(0)
  const posted = conversation.getByTestId('retained-thread').filter({ hasText: 'Ready to merge once the' })
  await expect(posted).toHaveCount(1)
  await expect(posted.getByTestId('retained-comment-own')).toHaveText('You')
  await expect(posted).toHaveClass(/retained-thread--highlighted/)
  await expect(posted).toBeInViewport()

  // A reply joins the thread.
  const cart = thread(page, 'file:src/cart.ts:40:9003')
  await cart.getByTestId('thread-reply').click()
  await expect(cart.getByTestId('comment-composer-note')).toHaveCount(0)
  await cart.getByTestId('comment-composer-text').fill('Agreed, the last code wins.')
  await cart.getByTestId('comment-composer-submit').click()
  await expect(cart.getByTestId('comment-composer')).toHaveCount(0)
  await expect(cart.locator('.retained-comment').last()).toContainText('Agreed, the last code wins.')

  // The status chip of Azure DevOps is a menu with the names of the chip.
  await cart.getByTestId('thread-status-menu').click()
  await expect(cart.getByTestId('thread-status-choice')).toHaveText(['Active', 'Pending', 'Fixed', 'Won\'t fix', 'Closed', 'By design'])
  await cart.screenshot({ path: `${SCREENSHOTS}/pr-comments-status-menu.png` })
  await cart.getByTestId('thread-status-choice').filter({ hasText: 'Won\'t fix' }).click()
  await expect(cart.getByTestId('retained-thread-status')).toHaveText('Won\'t fix')
  expect(pageErrors).toEqual([])
})

test('keeps the text of a comment that the provider did not confirm', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page, AZURE_DEVOPS)
  await expect(page.getByTestId('pr-account')).toHaveText('alice')

  await forceNextWrite(page, 'write_unconfirmed')
  await conversation.getByTestId('conversation-add-comment').click()
  const composer = conversation.getByTestId('comment-composer')
  await composer.getByTestId('comment-composer-text').fill('Please check the rounding.')
  await composer.getByTestId('comment-composer-submit').click()

  await expect(composer.getByTestId('comment-composer-notice'))
    .toHaveText('Azure DevOps did not confirm the comment. Check whether it appears before you post it again.')
  await expect(composer.getByTestId('comment-composer-text')).toHaveValue('Please check the rounding.')

  // Cancel with text asks before it discards the draft.
  await composer.getByTestId('comment-composer-cancel').click()
  await expect(page.locator('.confirm-dialog')).toContainText('Discard the draft?')
  await page.locator('.confirm-dialog').getByRole('button', { name: 'Discard' }).click()
  await expect(composer).toHaveCount(0)
})

test('resolves and reopens a GitHub review thread and quotes a general comment in a reply', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page, GITHUB)
  await expect(page.getByTestId('pr-account')).toHaveText('alice')

  const rounding = thread(page, 'file:src/discounts.ts:13:9009')
  await rounding.getByTestId('thread-status-toggle').click()
  await expect(rounding.getByTestId('retained-thread-status')).toHaveText('Fixed')
  await expect(rounding.getByTestId('thread-status-toggle')).toHaveText('Reopen')
  await rounding.getByTestId('thread-status-toggle').click()
  await expect(rounding.getByTestId('retained-thread-status')).toHaveText('Active')
  await expect(rounding.getByTestId('thread-status-toggle')).toHaveText('Resolve')
  await expect(thread(page, 'comment-9001').getByTestId('thread-status-toggle')).toHaveCount(0)

  const question = thread(page, 'comment-9001')
  await question.getByTestId('thread-reply').click()
  await expect(question.getByTestId('comment-composer-note'))
    .toHaveText('GitHub has no replies to this comment. ProPR posts your reply as a new comment that quotes it.')
  await question.getByTestId('comment-composer-text').fill('Product confirmed it.')
  await question.getByTestId('comment-composer-submit').click()
  const quoted = conversation.getByTestId('retained-thread').filter({ hasText: 'Product confirmed it.' })
  await expect(quoted).toHaveCount(1)
  await expect(quoted.locator('blockquote').first()).toContainText('I will ask product before we release it.')
})

test('offers no status on Forgejo, replies on the line of a file thread and quotes a general comment', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page, FORGEJO)

  await expect(conversation.getByTestId('conversation-add-comment')).toBeVisible()
  const account = await openAccount(page)
  await expect(account.getByTestId('comment-access-account')).toHaveText('You act as alice with the token Forgejo work.')
  await expect(account.getByTestId('pr-account-notes')).toContainText('Forgejo has no API to resolve a conversation. Resolve it in Forgejo.')
  await page.keyboard.press('Escape')
  await expect(conversation.getByTestId('thread-status-menu')).toHaveCount(0)
  await expect(conversation.getByTestId('thread-status-toggle')).toHaveCount(0)

  const rounding = thread(page, 'file:src/discounts.ts:13:9009')
  await rounding.getByTestId('thread-reply').click()
  await expect(rounding.getByTestId('comment-composer-note'))
    .toHaveText('Forgejo has no API for replies. ProPR posts your reply as a new review comment on the same line.')
  await rounding.getByTestId('comment-composer-text').fill('It rounds down to the cent.')
  await rounding.screenshot({ path: `${SCREENSHOTS}/pr-comments-reply-line-note.png` })
  await rounding.getByTestId('comment-composer-submit').click()
  await expect(rounding).toContainText('It rounds down to the cent.')
  await expect(conversation.getByTestId('retained-thread').filter({ hasText: 'It rounds down to the cent.' })).toHaveCount(1)

  const question = thread(page, 'comment-9007')
  await question.getByTestId('thread-reply').click()
  await expect(question.getByTestId('comment-composer-note'))
    .toHaveText('Forgejo has no API for replies. ProPR posts your reply as a new comment that quotes the last comment of this thread.')
  await question.getByTestId('comment-composer-text').fill('Yes, after the release.')
  await question.getByTestId('comment-composer-submit').click()
  const quoted = conversation.getByTestId('retained-thread').filter({ hasText: 'Yes, after the release.' })
  await expect(quoted).toHaveCount(1)
  await expect(quoted.locator('blockquote').first()).toBeVisible()
})

test('names the missing token on GitLab with a link to the source control accounts', async ({ page }) => {
  await login(page)
  await actAs(page, 'alice')
  const conversation = await openConversation(page, GITLAB)

  await expect(page.getByTestId('pr-account')).toHaveText('Connect your account')
  const account = await openAccount(page)
  await expect(account).toContainText('add a source control account for acme/platform on gitlab.example.com in your settings.')
  await expect(conversation.getByTestId('conversation-add-comment')).toHaveCount(0)
  await expect(conversation.getByTestId('thread-reply')).toHaveCount(0)
  await page.locator('.header-stack').screenshot({ path: `${SCREENSHOTS}/pr-comments-refusal.png` })

  // The settings open in a new browser tab, so the PR view and a draft stay in this one.
  const [settings] = await Promise.all([page.context().waitForEvent('page'), account.getByTestId('comment-settings-link').click()])
  await settings.waitForURL(/\/settings\?tab=scm-accounts$/)
  await expect(settings.getByTestId('settings-scm-accounts-tab')).toHaveClass(/active/)
  await expect(page).toHaveURL(/\/pull-requests\/view\?/)
})

test('shows the role of a client viewer and no controls', async ({ page }) => {
  await login(page)
  await actAs(page, 'victor')
  const conversation = await openConversation(page, AZURE_DEVOPS)

  await expect(page.getByTestId('pr-account')).toHaveText('Read only')
  await expect((await openAccount(page)).getByTestId('comment-access-reason'))
    .toContainText('Your role in Acme Corp allows reading this pull request.')
  await expect(page.getByTestId('comment-settings-link')).toHaveCount(0)
  await expect(conversation.getByTestId('conversation-add-comment')).toHaveCount(0)
  await expect(conversation.getByTestId('thread-actions')).toHaveCount(0)
  await expect(conversation.getByTestId('thread-status-menu')).toHaveCount(0)
})
