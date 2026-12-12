// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

async function openSourceControlAccounts(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await page.goto('/settings')
  await page.getByTestId('settings-scm-accounts-tab').click()
  await expect(page.getByRole('heading', { name: 'Source control accounts' })).toBeVisible()
}

test('adds a personal token for selected repositories and deletes it again', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await openSourceControlAccounts(page)

  const list = page.getByTestId('scm-accounts-list')
  await expect(list.locator('li')).toHaveCount(1)
  await expect(list).toContainText('Forgejo acme')

  await page.getByTestId('scm-accounts-add').click()
  await page.getByTestId('scm-account-host').selectOption({ label: 'Forgejo · https://git.example.com' })
  await page.getByTestId('scm-account-scope').selectOption({ label: 'acme' })
  await page.getByTestId('scm-account-label').fill('Shop only')
  await page.getByTestId('scm-account-token').fill('alice-token')
  await page.getByTestId('scm-account-check').click()
  await expect(page.getByTestId('scm-account-login')).toContainText('alice')

  await page.getByTestId('scm-account-selected').check()
  await page.getByTestId('scm-account-filter').fill('shop')
  await page.getByTestId('scm-account-repositories').getByLabel('acme/shop').check()
  await page.getByTestId('scm-account-save').click()

  const added = list.locator('li', { hasText: 'Shop only' })
  await expect(added).toContainText('Account alice · acme/shop')
  await expect(list.locator('li')).toHaveCount(2)
  await expect(page.getByText('alice-token')).toHaveCount(0)

  await added.getByRole('button', { name: 'Delete' }).click()
  await page.locator('.confirm-dialog').getByRole('button', { name: 'Confirm' }).click()
  await expect(list.locator('li')).toHaveCount(1)
  expect(pageErrors).toEqual([])
})

test('keeps the dialog open with the reason when the host refuses the token', async ({ page }) => {
  await openSourceControlAccounts(page)

  await page.getByTestId('scm-accounts-add').click()
  await page.getByTestId('scm-account-host').selectOption({ label: 'Azure DevOps · https://dev.azure.com' })
  await expect(page.getByTestId('scm-account-scope')).toHaveValue('https://dev.azure.com/meister-dev')
  await page.getByTestId('scm-account-label').fill('Azure DevOps')
  await page.getByTestId('scm-account-token').fill('revoked-token')
  await page.getByTestId('scm-account-save').click()

  await expect(page.getByTestId('scm-account-form').getByRole('alert')).toContainText('the host refused the token')
  await expect(page.getByTestId('scm-account-form')).toBeVisible()
})
