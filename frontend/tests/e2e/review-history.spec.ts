// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test } from '@playwright/test'

const SCREENSHOTS = process.env.PR_VIEW_SCREENSHOT_DIR ?? 'test-results'

test('opens the PR view from review history', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))

  await page.goto('/login')

  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()

  await page.waitForURL('**/clients')
  await page.goto('/reviews')

  await expect(page.locator('h2.view-title')).toHaveText('Review History')
  await expect(page.getByRole('link', { name: 'PR View ↗' }).first()).toBeVisible()

  // The card of backend-service #42, whose review job the PR view describes.
  await page.locator('.pr-group-card').filter({ hasText: 'feat: Add authentication middleware' })
    .getByRole('link', { name: 'PR View ↗' }).click()

  // The link names the coordinates of the job; the view replaces them by the identity of the pull request.
  await page.waitForURL(/\/pull-requests\/view\?provider=/)
  const query = new URL(page.url()).searchParams
  expect({
    provider: query.get('provider'),
    host: query.get('host'),
    repository: query.get('repository'),
    number: query.get('number'),
    clientId: query.get('clientId'),
  }).toEqual({ provider: 'azureDevOps', host: 'https://dev.azure.com', repository: 'backend-service', number: '42', clientId: '1' })
  expect(query.has('scope')).toBe(false)
  await expect(page.getByTestId('pr-view-title')).toContainText('feat: Add authentication middleware')
  await expect(page.getByTestId('pr-back-link')).toHaveText('← Back to reviews')
  await page.getByTestId('pr-tab-reviews').click()
  await expect(page.getByRole('heading', { name: 'Review Jobs' })).toBeVisible()
  expect(pageErrors).toEqual([])
})

// The review of infrastructure #12 failed before its first file and recorded no protocol, so its row links no job page
// and says that no protocol exists. The completed review of backend-service #42 keeps its link.
// A review that failed before its first file has no protocol. Its card links the job page as Details, and the job page
// shows the Restart button and the reason for the missing protocol.
test('links the job page as Details in the review history for a review that failed before its first file', async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the review history.')
  await page.setViewportSize({ width: 1600, height: 1000 })
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(error.message))
  await page.goto('/login')
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
  await page.waitForURL('**/clients')
  await page.goto('/reviews')

  const failed = page.locator('.pr-group-card').filter({ hasText: 'chore: Update Terraform modules' })
  await expect(failed.getByTestId('review-history-no-protocol')).toHaveText('No protocol')
  await expect(failed.getByRole('link', { name: 'Protocol ↗' })).toHaveCount(0)
  const reviewed = page.locator('.pr-group-card').filter({ hasText: 'feat: Add authentication middleware' })
  await expect(reviewed.getByRole('link', { name: 'Protocol ↗' })).toBeVisible()
  await expect(reviewed.getByTestId('review-history-no-protocol')).toHaveCount(0)
  await expect(failed.getByTestId('review-history-details')).toHaveText('Details ↗')
  await failed.scrollIntoViewIfNeeded()
  await page.screenshot({ path: `${SCREENSHOTS}/review-history-no-protocol-1600.png` })

  await failed.getByTestId('review-history-details').click()
  await page.waitForURL(/\/jobs\/job-125\/protocol/)
  await expect(page.getByTestId('protocol-none'))
    .toHaveText('ProPR recorded no protocol for this review, because the review ended before it reached its first file.')
  await expect(page.getByRole('button', { name: /Restart review/ })).toBeVisible()
  // The page shows the error message of the failed job in the failure banner.
  await expect(page.getByTestId('job-failure-banner').locator('strong')).toHaveText('Failed')
  await expect(page.getByTestId('job-failure-message')).toHaveText('Failed to access ADO repository due to expired token.')
  await page.screenshot({ path: `${SCREENSHOTS}/job-page-no-protocol-1600.png` })
  await page.setViewportSize({ width: 1280, height: 900 })
  await page.screenshot({ path: `${SCREENSHOTS}/job-page-no-protocol-1280.png` })
  expect(pageErrors).toEqual([])
})
