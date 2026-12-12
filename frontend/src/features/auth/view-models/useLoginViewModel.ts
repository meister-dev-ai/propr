// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

import { computed, onMounted, ref, type ComputedRef, type Ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { getActiveRuntime } from '@/app/runtime/runtimeContext'
import {
  getAuthOptions,
  getPlatformAdminSignInUrl,
  getProvisionedUserSignInUrl,
  supportsTenantSignIn,
  type AuthOptions,
  type PlatformAdminSignIn,
  type ProvisionedUserSignIn,
} from '@/services/authOptionsService'
import { useSession } from '@/composables/useSession'
import { offersPasswordSignIn } from '@/features/auth/installationSignIns'
import { callbackDestinationQuery, destinationQuery, rememberSignInDestination } from '@/features/auth/signInDestination'

type LoginEndpoint = (payload: { username: string; password: string }) => Promise<{ accessToken: string }>

class LoginInvalidCredentialsError extends Error {
  constructor() { super('Invalid username or password') }
}
class LoginRequestError extends Error {
  constructor(message: string) { super(message) }
}

const defaultLogin: LoginEndpoint = async (payload) => {
  const res = await fetch(getActiveRuntime().apiBaseUrl + '/auth/login', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
    credentials: 'include', // store the httpOnly refresh cookie set by the backend
  })
  if (res.status === 401) throw new LoginInvalidCredentialsError()
  if (!res.ok) throw new LoginRequestError('Login failed. Please try again.')
  return (await res.json()) as { accessToken: string }
}

export interface LoginViewModel {
  readonly name: 'useLoginViewModel'

  /** Auth options snapshot loaded on mount. Null while loading or on failure. */
  authOptions: Ref<AuthOptions | null>
  authOptionsError: Ref<string>
  signInMessage: ComputedRef<string>
  /** Whether the page shows the password form: before the sign-in options load, and while they list the password sign-in. */
  passwordSignInAvailable: ComputedRef<boolean>
  ssoCapabilityMessage: ComputedRef<string>
  canUseTenantSignIn: ComputedRef<boolean>
  /** Whether customers can sign in through the hosting platform or a tenant. */
  hasCustomerSignIn: ComputedRef<boolean>
  showStaffSignIn: Ref<boolean>
  /** The identity provider for platform administrators, or null when the installation offers none. */
  platformAdminSignIn: ComputedRef<PlatformAdminSignIn | null>
  /** The address that starts the sign-in through that provider; empty without a provider. */
  platformAdminSignInHref: ComputedRef<string>
  /** The identity provider for provisioned users, or null when the installation offers none. */
  provisionedUserSignIn: ComputedRef<ProvisionedUserSignIn | null>
  /** The address that starts the sign-in through that provider; empty without a provider. */
  provisionedUserSignInHref: ComputedRef<string>

  username: Ref<string>
  password: Ref<string>
  tenantSlug: Ref<string>
  showTenantSlugPrompt: Ref<boolean>
  loading: Ref<boolean>
  validationError: Ref<string>
  authError: Ref<string>
  tenantValidationError: Ref<string>

  loadAuthOptions: () => Promise<void>
  /**
   * Stores the page in the `redirect` query of the login page for the end of the sign-in. The page calls it when the
   * user starts a sign-in through an identity provider, which leaves the app. The callback address carries the page as
   * well, for a provider link that opens in another tab.
   */
  keepSignInDestination: () => void
  submitLogin: () => Promise<void>
  submitTenantLogin: () => Promise<void>
  closeTenantPrompt: () => void
}

export interface UseLoginViewModelOptions {
  /** Override the login service call. Used by tests. */
  loginService?: LoginEndpoint
  /** Override the auth-options fetcher. Used by tests. The view-model tolerates a
   *  null result (authOptions stays null), so the seam allows it explicitly. */
  authOptionsService?: () => Promise<AuthOptions | null>
  /** Skip the onMounted auth-options load; tests can call loadAuthOptions() explicitly. */
  autoLoadAuthOptions?: boolean
  /** Override the address builder of the platform administrator sign-in. Used by tests. */
  platformAdminSignInUrl?: (returnUrl: string) => string
  /** Override the address builder of the sign-in of provisioned users. Used by tests. */
  provisionedUserSignInUrl?: (returnUrl: string) => string
}

export function useLoginViewModel(options: UseLoginViewModelOptions = {}): LoginViewModel {
  const router = useRouter()
  const route = useRoute()
  const { establishSession } = useSession()
  const loginFn = options.loginService ?? defaultLogin
  const authOptionsFn = options.authOptionsService ?? getAuthOptions
  const autoLoad = options.autoLoadAuthOptions ?? true

  const authOptions = ref<AuthOptions | null>(null)
  const authOptionsError = ref('')
  const username = ref('')
  const password = ref('')
  const tenantSlug = ref('')
  const showTenantSlugPrompt = ref(false)
  const showStaffSignIn = ref(false)
  const loading = ref(false)
  const validationError = ref('')
  const authError = ref('')
  const tenantValidationError = ref('')

  const passwordSignInAvailable = computed(() => offersPasswordSignIn(authOptions.value))

  const signInMessage = computed(() => {
    const options = authOptions.value
    if (!options) return 'Sign in with your username and password.'
    if (options.provisionedUserSignIn) return 'Sign in with your customer account to open your reviews.'
    const offersSingleSignOn = options.availableSignInMethods.includes('sso')
      || Boolean(options.platformAdminSignIn)
      || Boolean(options.provisionedUserSignIn)
    if (passwordSignInAvailable.value) {
      return offersSingleSignOn
        ? 'Password and single sign-on are available for this installation.'
        : 'Password sign-in is available for this installation.'
    }

    return offersSingleSignOn
      ? 'This installation signs people in through single sign-on only.'
      : 'This installation offers no sign-in at the moment. Contact the operator of the installation.'
  })

  const ssoCapabilityMessage = computed(() =>
    authOptions.value?.capabilities.find((capability) => capability.key === 'sso-authentication')?.message ?? '',
  )

  const canUseTenantSignIn = computed(() => supportsTenantSignIn(authOptions.value))

  const platformAdminSignIn = computed(() => authOptions.value?.platformAdminSignIn ?? null)
  const provisionedUserSignIn = computed(() => authOptions.value?.provisionedUserSignIn ?? null)
  const hasCustomerSignIn = computed(() => Boolean(provisionedUserSignIn.value) || canUseTenantSignIn.value)

  // Both providers return the browser to the callback page of this frontend, as an absolute address on its origin. The
  // address carries the destination of the sign-in in its query; the API checks only the origin of the address.
  function callbackReturnUrl(): string {
    const callbackPath = router.resolve({ name: 'login-callback', query: callbackDestinationQuery(route.query.redirect) }).href
    return typeof window === 'undefined'
      ? callbackPath
      : new URL(callbackPath, window.location.origin).toString()
  }

  const platformAdminSignInHref = computed(() => platformAdminSignIn.value
    ? (options.platformAdminSignInUrl ?? getPlatformAdminSignInUrl)(callbackReturnUrl())
    : '')

  const provisionedUserSignInHref = computed(() => provisionedUserSignIn.value
    ? (options.provisionedUserSignInUrl ?? getProvisionedUserSignInUrl)(callbackReturnUrl())
    : '')

  async function loadAuthOptions(): Promise<void> {
    try {
      authOptions.value = await authOptionsFn()
    } catch {
      authOptionsError.value = 'Unable to load sign-in options right now.'
    }
  }

  function keepSignInDestination(): void {
    rememberSignInDestination(route.query.redirect)
  }

  async function submitLogin(): Promise<void> {
    validationError.value = ''
    authError.value = ''

    if (!username.value.trim()) {
      validationError.value = 'Username is required'
      return
    }
    if (!password.value) {
      validationError.value = 'Password is required'
      return
    }

    loading.value = true
    try {
      const session = await loginFn({ username: username.value, password: password.value })
      await establishSession(session)
      // The start page opens the destination of the sign-in.
      keepSignInDestination()
      await router.push({ name: 'home' })
    } catch (err) {
      if (err instanceof LoginInvalidCredentialsError) {
        authError.value = err.message
      } else if (err instanceof LoginRequestError) {
        authError.value = err.message
      } else {
        authError.value = 'Connection error. Please try again.'
      }
    } finally {
      loading.value = false
    }
  }

  async function submitTenantLogin(): Promise<void> {
    tenantValidationError.value = ''
    if (!tenantSlug.value.trim()) {
      tenantValidationError.value = 'Tenant slug is required'
      return
    }
    // The sign-in of the tenant continues at an identity provider and returns to the start page.
    keepSignInDestination()
    await router.push({
      name: 'tenant-login',
      params: { tenantSlug: tenantSlug.value.trim() },
      query: destinationQuery(route.query.redirect),
    })
  }

  function closeTenantPrompt(): void {
    tenantValidationError.value = ''
    tenantSlug.value = ''
    showTenantSlugPrompt.value = false
  }

  if (autoLoad) {
    onMounted(loadAuthOptions)
  }

  return {
    name: 'useLoginViewModel',
    authOptions,
    authOptionsError,
    signInMessage,
    passwordSignInAvailable,
    ssoCapabilityMessage,
    canUseTenantSignIn,
    hasCustomerSignIn,
    showStaffSignIn,
    platformAdminSignIn,
    platformAdminSignInHref,
    provisionedUserSignIn,
    provisionedUserSignInHref,
    username,
    password,
    tenantSlug,
    showTenantSlugPrompt,
    loading,
    validationError,
    authError,
    tenantValidationError,
    loadAuthOptions,
    keepSignInDestination,
    submitLogin,
    submitTenantLogin,
    closeTenantPrompt,
  }
}
