// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

async function openPullRequests(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await page.getByTestId('nav-pull-requests').click()
  await page.waitForURL('**/pull-requests')
  await expect(page.getByRole('heading', { name: 'Pull Requests' })).toBeVisible()
}

async function screenshots(page: Page, name: string) {
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/${name}-1280.png` })
  await page.setViewportSize({ width: 1600, height: 1000 })
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the pull request list.')
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('filters Azure DevOps pull requests by area path and team', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await openPullRequests(page)
  const rows = page.getByTestId('pull-request-row')
  await expect(rows).toHaveCount(4)

  const moreFilters = page.getByTestId('pull-requests-more-filters')
  await moreFilters.click()
  await page.getByTestId('pull-requests-provider').selectOption('azureDevOps')
  await expect(rows).toHaveCount(1)
  const areaPath = page.getByTestId('pull-requests-area-path')
  await expect(areaPath.locator('option')).toHaveText(['All', 'Platform', 'Platform\\Hub', 'Platform\\Hub\\Filters'])
  await expect(page.getByTestId('pull-requests-team').locator('option')).toHaveText(['All', 'Hub', 'Platform Core'])

  await page.getByTestId('pull-requests-state-closed').click()
  await expect(rows).toHaveCount(2)
  await moreFilters.click()
  await page.getByTestId('pull-requests-team').selectOption('team-core')
  await expect(rows).toHaveCount(2)
  await areaPath.selectOption('Platform\\Hub')
  await expect(rows).toHaveCount(1)
  await expect(rows.first()).toContainText('Show the pull requests of all clients in one list')
  await expect(page).toHaveURL(/areaPath=Platform%5CHub/)
  await screenshots(page, 'pull-requests-area-path-team')

  await areaPath.selectOption('Platform')
  await expect(rows).toHaveCount(2)
  expect(pageErrors).toEqual([])
})

test('saves, applies, changes and deletes filter sets', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await openPullRequests(page)
  const rows = page.getByTestId('pull-request-row')
  const trigger = page.getByTestId('pull-requests-filter-sets')
  const menu = page.getByTestId('pull-requests-filter-set-menu')
  await expect(rows).toHaveCount(4)

  await trigger.click()
  await expect(menu.getByTestId('pull-requests-filter-set')).toHaveText([/Former client\s*Client unavailable/, 'Hub team', 'Umbrella changes requested'])
  await screenshots(page, 'pull-requests-filter-set-menu')
  await page.keyboard.press('Escape')
  await expect(menu).toBeHidden()
  await expect(trigger).toBeFocused()

  await trigger.click()
  await menu.getByTestId('pull-requests-filter-set').filter({ hasText: 'Hub team' }).click()
  await expect(menu).toBeHidden()
  await expect(trigger).toBeFocused()
  await expect(trigger).toContainText('Hub team')
  await expect(rows).toHaveCount(1)
  await expect(page).toHaveURL(/set=set-hub/)
  await expect(page.getByTestId('pull-requests-more-filters-chip').filter({ hasText: 'Team:' })).toHaveText('Team: Hub')

  await page.getByTestId('pull-requests-more-filters').click()
  await page.getByTestId('pull-requests-votes').selectOption('approved')
  await expect(page.getByTestId('pull-requests-filter-set-changed')).toHaveText('(changed)')
  await trigger.click()
  await screenshots(page, 'pull-requests-filter-set-changed')
  await menu.getByTestId('pull-requests-filter-set-overwrite').click()
  await expect(menu).toBeHidden()
  await expect(page.getByTestId('pull-requests-filter-set-changed')).toBeHidden()

  await page.getByTestId('pull-requests-client').filter({ hasText: 'Umbrella Corp' }).click()
  await trigger.click()
  await menu.getByTestId('pull-requests-filter-set-save-new').click()
  await menu.getByTestId('pull-requests-filter-set-name').fill('hub TEAM')
  await menu.getByTestId('pull-requests-filter-set-name-save').click()
  await expect(menu.getByTestId('pull-requests-filter-set-error')).toHaveText('You already have a filter set with this name.')
  await menu.getByTestId('pull-requests-filter-set-name').fill('Umbrella open')
  await menu.getByTestId('pull-requests-filter-set-name-save').click()
  await expect(menu).toBeHidden()
  await expect(trigger).toContainText('Umbrella open')

  await trigger.click()
  await menu.getByTestId('pull-requests-filter-set-delete').click()
  await menu.getByTestId('pull-requests-filter-set-delete-confirm').click()
  await expect(menu).toBeHidden()
  await expect(trigger).toContainText('Filter sets')
  await trigger.click()
  await expect(menu.getByTestId('pull-requests-filter-set')).toHaveCount(3)

  await menu.getByTestId('pull-requests-filter-set').filter({ hasText: 'Former client' }).click()
  await expect(page.getByTestId('pull-requests-filter-set-notice')).toContainText('names a client whose pull requests you can no longer list')
  await expect(rows).toHaveCount(0)
  expect(pageErrors).toEqual([])
})
