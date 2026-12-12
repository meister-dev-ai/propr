// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

import { expect, test, type Page } from '@playwright/test'

const pullRequestQuery = {
  provider: 'forgejo', host: 'https://git.example.com', repository: '7', number: '42', clientId: '1',
}
const pullRequestLink = '/pull-requests/view?' + new URLSearchParams(pullRequestQuery)

async function signInWithPassword(page: Page) {
  await page.getByLabel('Username').fill('admin')
  await page.getByLabel('Password').fill('admin')
  await page.locator('form.login-form button[type="submit"]').click()
}

async function expectPullRequestView(page: Page) {
  // The address of the login page holds the link in its query, so the test compares the path.
  await page.waitForURL((url) => url.pathname === '/pull-requests/view')
  expect(Object.fromEntries(new URL(page.url()).searchParams)).toEqual(pullRequestQuery)
  await expect(page.getByTestId('pr-view-title')).toHaveText('Validate the cart total before the checkout starts')
}

/** An unsigned access token of a platform administrator, which the mock API reads without checking a signature. */
function adminAccessToken(): string {
  const encode = (value: object) => Buffer.from(JSON.stringify(value)).toString('base64url')
  const payload = { global_role: 'Admin', unique_name: 'admin', exp: Math.floor(Date.now() / 1000) + 3600 }
  return `${encode({ alg: 'none', typ: 'JWT' })}.${encode(payload)}.signature`
}

/**
 * The stub stands in for the API and the identity provider of the tenant acme. It returns the browser to the callback
 * address of the sign-in with the session in the fragment.
 */
async function stubTenantIdentityProvider(page: Page) {
  await page.route('**/auth/external/challenge/acme/**', async (route) => {
    const returnUrl = new URL(route.request().url()).searchParams.get('returnUrl')
    await route.fulfill({
      status: 302,
      headers: { location: `${returnUrl}#accessToken=${adminAccessToken()}&expiresIn=900&tokenType=Bearer` },
    })
  })
}

async function openTenantSignIn(page: Page) {
  await page.goto(pullRequestLink)
  await page.waitForURL((url) => url.pathname === '/login')
  await page.getByTestId('tenant-login-start').click()
  await page.getByTestId('tenant-login-slug').fill('acme')
  await page.getByTestId('tenant-login-submit').click()
  await page.waitForURL((url) => url.pathname === '/tenants/acme/login')
}

test.beforeEach(async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== 'mock', 'Uses the mock data of the pull request view.')
  await page.setViewportSize({ width: 1600, height: 1000 })
})

test('opens a shared pull request link after the password sign-in', async ({ page }) => {
  await page.goto(pullRequestLink)
  await page.waitForURL((url) => url.pathname === '/login')
  expect(new URL(page.url()).searchParams.get('redirect')).toBe(pullRequestLink)

  // The destination stays in the address of the login page, so a reload keeps it.
  await page.reload()
  await signInWithPassword(page)

  await expectPullRequestView(page)
})

test('opens a shared pull request link after a sign-in through the identity provider of a tenant', async ({ page }) => {
  await stubTenantIdentityProvider(page)
  await openTenantSignIn(page)
  await page.getByTestId('tenant-provider-link-provider-1').click()

  await expectPullRequestView(page)
})

test('opens a shared pull request link when the callback address alone carries it', async ({ page, context }) => {
  await openTenantSignIn(page)
  expect(new URL(page.url()).searchParams.get('redirect')).toBe(pullRequestLink)
  const challenge = await page.getByTestId('tenant-provider-link-provider-1').getAttribute('href')

  // A new page has a session storage of its own and holds no stored destination, like a provider link that opens in
  // another tab.
  const otherTab = await context.newPage()
  await otherTab.setViewportSize({ width: 1600, height: 1000 })
  await stubTenantIdentityProvider(otherTab)
  await otherTab.goto(new URL(challenge!, page.url()).toString())

  await expectPullRequestView(otherTab)
})

for (const redirect of ['https://evil.example/', '//evil.example/']) {
  test(`opens the start page when the redirect query names the external address ${redirect}`, async ({ page, baseURL }) => {
    await page.goto('/login?' + new URLSearchParams({ redirect }))
    await signInWithPassword(page)

    await page.waitForURL(`${baseURL}/clients`)
    await expect(page.getByTestId('nav-pull-requests')).toBeVisible()
  })
}
