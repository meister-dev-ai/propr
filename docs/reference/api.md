# API reference - ProPR backend

The endpoints below automate administrative tasks the frontend also offers. Use the frontend for
interactive configuration and these endpoints for scripting.

Every example targets the evaluation stack's origin, `https://localhost:5443`. Its certificate is
self-signed, so the examples pass `curl -k`. Behind your own ingress, substitute your API base URL.

## PR finding metadata

`GET /api/code-quality/findings` returns collected finding metadata to callers with client access and the
Code Insights capability. Scope the read with `clientId`, `repositoryId`, and `pullRequestId`. `from` and
`to` are inclusive dates; omit them for the default thirty-day window.

`limit` is clamped to 1–200. `offset` skips matching rows and treats negative values as zero. Rows are
ordered by review observation time descending and finding ID ascending. Read successive pages until a
page contains fewer than `limit` rows. Each row includes the provider thread ID, legacy severity classification,
nullable `riskAssessment`, classified core tags, disposition and nullable `rejectionReason`. An absent rejection reason represents an unknown
or inapplicable reason.

`riskAssessment` contains `impact`, `likelihood`, `confidence`, derived `severity`, `impactReason`, `likelihoodReason`, `confidenceReason`,
`source` and `rubricVersion`. HTTP enum values use lower camel case; Unknown serializes as `unknown` and
Not applicable as `notApplicable`. Missing assessments remain null. The
[finding risk rubric](../concepts/reviews.md#finding-risk) defines severity and incomplete evidence.
Confidence uses `low`, `medium`, `high` and `certain`; `unknown` is the unassessed state. Confidence
requires a bounded rationale and does not change the severity matrix or numeric classifier confidence.
Review status, completed results and protocol finding DTOs carry the same optional assessment.

Code Quality reads accept independent `impact`, `likelihood`, `confidence` and `riskSeverity` query selections. Omit a
selection to include all values; use `Unknown` for unassessed evidence. Names are case-insensitive and
unrecognized selections select Unknown. These filters also apply to findings drill-through and the
legacy reviewer-performance metric reads. `GET /api/code-quality/risk-over-time` returns bucketed counts
with `dimension=impact`, `likelihood`, `confidence` or `riskSeverity` (default), using the existing type-series response
shape. It accepts the same date, client, repository, PR, file and risk scope and `bucket=day|week|month`.

## Admin authentication

Exchange admin credentials for a JWT:

```bash
curl -k -X POST https://localhost:5443/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"username": "admin", "password": "<strong-password-here>"}'
```

The response body carries `accessToken`, `expiresIn` (seconds) and `tokenType`. The refresh token is
issued as an httpOnly cookie, not in the body. Send `Authorization: Bearer <accessToken>` on subsequent
requests. `POST /api/auth/refresh` reads that cookie and returns a new access token. It accepts a
`refreshToken` field in the request body as a fallback for callers that cannot hold cookies.

An installation that turns off the password sign-in answers `POST /api/auth/login` with `409` for every account; see
[installation sign-in policy](#installation-sign-in-policy). Scripts on such an installation
authenticate with a personal access token.

`GET /api/auth/me` returns the caller's global role, per-client and per-tenant roles, the installation
edition, and the state of every licensed capability. Its `proCursorConfigured` field is `false` while the
installation runs [without ProCursor](../operate/deploy.md#running-without-procursor).

### Personal access tokens

For scripts and CI, use a personal access token, not an admin password. Create one under
**Settings → Personal Access Tokens** in the frontend, or:

```bash
curl -k -X POST https://localhost:5443/api/users/me/pats \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <accessToken>" \
  -d '{"label": "ci-pipeline", "expiresAt": "2027-01-01T00:00:00Z"}'
```

`label` is required; `expiresAt` is optional and must be in the future when supplied. An expired date returns
`400` without creating a token. The plaintext `token` is returned once and cannot be retrieved again. Send it in
place of the bearer header:

```bash
curl -k https://localhost:5443/api/clients \
  -H "X-User-Pat: <token>"
```

List tokens with `GET /api/users/me/pats` and revoke one with `DELETE /api/users/me/pats/<pat-id>`. What
a PAT can do, and how it is stored, is in [automation credentials](security.md#automation-credentials).
Administrators can sign in through SSO and create a token under **Settings → Personal Access Tokens**.

`GET /api/users/me/pats/policy` returns `maximumLifetimeDays` for the authenticated user. A null value means no
installation lifetime limit applies. Token creation and listing return the effective `expiresAt`, including the
limit for provisioned users. If a request omits the expiry or selects a later date, ProPR uses the limit.

## Tenant machine credentials

A platform administrator creates a credential with `POST /api/admin/tenants/{tenantId}/machine-credentials`,
supplying `label` and optional future `expiresAt`. The token is returned once. `GET` lists metadata;
`DELETE /api/admin/tenants/{tenantId}/machine-credentials/{credentialId}` revokes a credential.

External services send `X-Tenant-Machine-Token` and keep the token server-side.

| Access | Contract |
|---|---|
| Client operations | ProPR checks current tenant ownership for client configuration, review reads and configured-coordinate submission. Foreign client access returns 403. |
| Administrative operations | Tenant creation, user administration and unrelated administrative endpoints reject machine credentials. Credential lifecycle operations require a platform administrator JWT or PAT. |
| Logical models | Machine callers can read effective models and purpose routes, but cannot change logical mappings or inherited profiles. Unavailable references omit profile metadata. |
| AI configuration | Machine callers can verify candidate edits and select verified client-owned Default, High and Embedding purposes. See [AI credentials](../ai/credentials.md). |
| Rate limits | Requests can return 429. The API-host limit defaults to 256 requests/second; `MEISTER_MACHINE_AUTH_GLOBAL_PERMITS_PER_SECOND` is clamped to 1–4096. Each credential permits 16 BCrypt verifications/second. Retry after the next one-second window. |

## Provisioned users

A hosting platform keeps the accounts of its customers with these endpoints. They require a platform administrator
and the identity provider for provisioned users, which
[single sign-on for provisioned users](../operate/configuration.md#single-sign-on-for-provisioned-users) configures.
Without the provider, ProPR answers them with `404` and `provisioned_sign_in_not_configured`. `{subject}` is the subject of the
person at that provider, as the `sub` claim of the ID token carries it, encoded as a path segment. Every operation is
idempotent. Who signs in, and when the access of a user ends, is described under
[provisioned users](security.md#provisioned-users-and-the-identity-provider-of-a-hosting-platform).

| Operation | Request | Outcome |
|---|---|---|
| Create or update a user | `PUT /api/admin/provisioned-users/{subject}` with `email` and an optional `displayName` | ProPR creates the user and answers `201`, or updates the email address and the display name and answers `200`. The answer contains `subject`, `userId`, `username`, `email`, `displayName` and `isActive`. |
| Set a membership | `PUT /api/admin/tenants/{tenantId}/provisioned-members/{subject}` with `clientIds` and an optional `role`, `clientViewer` or `clientUser` | ProPR gives the user the role `TenantUser` in the tenant and the client role of the request on exactly these clients, `ClientUser` when the request names none, and answers `200` with the membership. ProPR answers `400` with `invalid_request` for another client role, `400` with `client_not_in_tenant` for a client of another tenant, `404` with `provisioned_user_not_found` for a subject without user, and `409` for the System tenant. |
| Remove a membership | `DELETE /api/admin/tenants/{tenantId}/provisioned-members/{subject}` | ProPR removes the membership and the roles on the clients of the tenant, and answers `204` also when there was nothing to remove. When the user holds no membership any more, ProPR disables it and revokes its refresh tokens and personal access tokens. |
| List the members of a tenant | `GET /api/admin/tenants/{tenantId}/provisioned-members` | ProPR returns the provisioned users with a membership in the tenant, ordered by subject, each with `subject`, `userId`, `email`, `displayName`, `isActive`, `role`, `clientIds` and `clientRoles`, the role of the user on each of these clients. |

ProPR answers a request for a subject whose account holds platform administrator rights with `409` and
`platform_administrator`, and changes nothing. To delete a provisioned user, delete its account with
`DELETE /api/admin/users/{userId}/permanent`. The platform can provision the subject again afterwards.

```bash
curl -k -X PUT "https://localhost:5443/api/admin/provisioned-users/7f1c2b9e-3a4d-4e5f-8a6b-9c0d1e2f3a4b" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"email": "ada@customer.example", "displayName": "Ada Customer"}'

curl -k -X PUT "https://localhost:5443/api/admin/tenants/<tenant-id>/provisioned-members/7f1c2b9e-3a4d-4e5f-8a6b-9c0d1e2f3a4b" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"clientIds": ["<client-id>"]}'
```

The person signs in through the button on `/login`, which opens `GET /api/auth/provisioned-user/challenge` with the
page to return to in `returnUrl`.

## Installation sign-in policy

These endpoints answer differently while the installation turns off the password sign-in
(`MEISTER_LOCAL_SIGN_IN_ENABLED=false`) or the identity providers of tenants (`MEISTER_TENANT_SSO_ENABLED=false`); see
[installation sign-in policy](../operate/configuration.md#installation-sign-in-policy).

| Setting | Request | Outcome |
|---|---|---|
| `MEISTER_LOCAL_SIGN_IN_ENABLED=false` | `POST /api/auth/login` | ProPR answers `409` with `local_sign_in_disabled` in `code` for every account and checks no password. |
| `MEISTER_LOCAL_SIGN_IN_ENABLED=false` | `POST /api/auth/tenants/{tenantSlug}/local-login` | ProPR answers `409` with `local_sign_in_disabled` in `error` for every account, also in a tenant that allows local login. |
| `MEISTER_LOCAL_SIGN_IN_ENABLED=false` | `POST /api/users/me/password` | ProPR answers `409` with `local_sign_in_disabled` in `code` and keeps the password. |
| `MEISTER_LOCAL_SIGN_IN_ENABLED=false` | `POST /api/admin/users` | ProPR answers `409` with `local_sign_in_disabled` in `code` and creates no account. |
| `MEISTER_LOCAL_SIGN_IN_ENABLED=false` | `GET /api/auth/options` and `GET /api/auth/tenants/{tenantSlug}/providers` | ProPR lists no `password` in `availableSignInMethods` and answers `localLoginEnabled` with `false`. |
| `MEISTER_TENANT_SSO_ENABLED=false` | `GET /api/auth/external/challenge/{tenantSlug}/{providerId}`, `GET /api/auth/external/callback/{tenantSlug}`, `GET /api/auth/external/pending-link`, `POST /api/auth/external/pending-link/confirm`, `POST /api/auth/external/pending-link/new-account` and `GET /api/auth/external/links` | ProPR answers `409` with `tenant_sso_disabled` in `error`. |
| `MEISTER_TENANT_SSO_ENABLED=false` | `POST /api/admin/tenants/{tenantId}/sso-providers`, and `PUT /api/admin/tenants/{tenantId}/sso-providers/{providerId}` with `isEnabled` set to `true` | ProPR answers `409` with `tenant_sso_disabled` in `error` and changes no provider. Reading, disabling and deleting a provider work as before. |
| `MEISTER_TENANT_SSO_ENABLED=false` | `GET /api/auth/options` and `GET /api/auth/tenants/{tenantSlug}/providers` | ProPR lists no `sso` in `availableSignInMethods` and answers with an empty `providers` list. |

## Platform administrator elevations

A platform administrator starts an elevation for themselves to read the content of one tenant, or of one client
of a tenant, for a limited time. The endpoints that need one are listed under
[platform administrator access to tenant content](security.md#platform-administrator-access-to-tenant-content).
All elevation endpoints require a platform administrator and the `multi-tenancy` capability.

| Operation | Request | Outcome |
|---|---|---|
| Start | `POST /api/admin/elevations` with `tenantId`, optional `clientId`, `reason` and `durationMinutes` | ProPR starts an elevation of the caller and answers `201` with it. An empty reason, a duration above the maximum of the installation, an empty `clientId` and the System tenant answer `400`; leave out `clientId` to cover every client of the tenant. |
| Active elevations | `GET /api/admin/elevations/active` | ProPR returns the active elevations of the caller and `maxDurationMinutes`. |
| End | `POST /api/admin/elevations/{elevationId}/end` | ProPR ends the elevation and answers `200`. An elevation that has already ended or expired answers `409`. |
| List | `GET /api/admin/elevations` with optional `tenantId`, `page` and `pageSize` | ProPR returns the elevations of all platform administrators, the newest first, each with its number of content reads. |
| Records | `GET /api/admin/elevations/{elevationId}/audit-entries` | ProPR returns the start, the content reads and the end or expiry of one elevation. |

```bash
curl -k -X POST https://localhost:5443/api/admin/elevations \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <accessToken>" \
  -d '{"tenantId": "<tenant-id>", "clientId": "<client-id>", "reason": "SUP-1042", "durationMinutes": 60}'
```

A content request of a platform administrator without an elevation answers `403`:

```json
{ "error": "...", "code": "elevation_required", "tenantId": "<tenant-id>", "clientId": "<client-id>" }
```

## Tenant audit history

`GET /api/admin/tenants/{tenantId}/audit-entries` with optional `page` and `pageSize` returns the audit history of
a tenant, the newest entry first, to its tenant administrators and to platform administrators. Each entry has an
`eventType`, a `summary`, an optional `detail`, the acting user and the time. An entry that belongs to an
elevation carries its `elevationId`; the event types of elevations are `elevation.started`, `elevation.ended`,
`elevation.expired`, `elevation.content_read` and `elevation.content_write`. The endpoint requires the `multi-tenancy`
capability.

## Tenant review limits

A platform administrator limits how the reviews of a tenant run. `GET /api/admin/tenants/{tenantId}/review-limits`
returns the two limits, and `PUT` on the same path stores them. Both answer `200` with the stored values:

```json
{ "maxConcurrentReviews": 2, "maxReviewDurationSeconds": 1800 }
```

| Field | Accepted values | Effect |
|---|---|---|
| `maxConcurrentReviews` | `1` or more, or `null` | ProPR runs at most this many review jobs of the tenant at the same time, in process and on runners together. |
| `maxReviewDurationSeconds` | `60` to `86400`, or `null` | A review of the tenant starts no further files after this time and completes with the files it has reviewed. |

`PUT` stores both fields, so a field that is `null` or left out clears that limit. Sending the stored values again
changes nothing. ProPR answers `400` with the field in `errors` when a value is outside its range, `404` for an
unknown tenant, `401` without credentials and `403` when the caller is not a platform administrator. A change is
recorded in the audit history of the tenant as `tenant.review_limits.updated`. Members of the tenant read the limits
as `reviewExecutionLimits` in `GET /api/admin/tenants/{tenantId}`. How the limits act on reviews is described under
[tenant review limits](../concepts/reviews.md#tenant-review-limits).

```bash
curl -k -X PUT "https://localhost:5443/api/admin/tenants/<tenant-id>/review-limits" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"maxConcurrentReviews": 2, "maxReviewDurationSeconds": 1800}'
```

## Repository review targets

All paths below start with `/api/clients/{clientId}/review-targets`. The client requires the crawl
configuration capability. Each repository has its own target identity, including repositories in the
same project or namespace.

| Operation | Input | Outcome |
|---|---|---|
| `GET /` | No provider credentials are required for saved targets. | ProPR returns configured targets. |
| `GET /repositories` | `connectionId` selects an active, verified, client-owned connection; `scopePath` selects an enabled scope. | ProPR returns repository IDs, names, project keys/display names and owner namespaces. |
| `POST /` | Supply `connectionId`, `providerProjectKey`, `repositoryId`, `repositoryName` and optional `providerScopePath`, `targetBranchPatterns` and `lifecycle` (`enabled` by default, or `disabled`). | ProPR verifies repository access and returns 201. An identical existing target returns 200 with its saved lifecycle; conflicting identity or policy returns 409. A new target takes the requested lifecycle with crawling off, and an enabled target allows manual reviews. |
| `PATCH /{targetId}` | Supply `connectionId`, `expectedTargetBranchPatterns` and `targetBranchPatterns`. Both arrays are required. | ProPR replaces only destination policy. A stale expected policy or identity returns 409 without changing activation or other settings. |
| `GET /management` | Accepts `search`, `provider`, `status` (`enabled` or `disabled`), `page` and `pageSize` (default 25, maximum 100). | ProPR returns saved metadata without SCM access, excluding removed targets, ordered by repository name and ID. |
| `GET /management/{targetId}` | The target must belong to the client. | ProPR returns the saved target, including removed state. Missing or foreign targets return 404. Use this read to resolve uncertain lifecycle writes. |
| `PATCH /{targetId}/lifecycle` | Supply `expectedRevision` and `lifecycle` (`enabled`, `disabled`, `removed`). Removal also requires the saved repository name in `confirmationName`. | A stale revision returns 409. Every lifecycle write leaves crawling off; already accepted reviews and history remain recorded. |
| `PATCH /{targetId}/automation` | Supply `expectedRevision` and explicit `isActive`; enabling also requires a nonempty `connectionId` with current authority. | The response contains activity and revision confirmed under the operation's admission lease, even when a later mutation changes saved state. Pausing requires no connection or provider credentials. Stale revisions return 409; unavailable enable authority returns 403. |

Azure DevOps uses the saved organization URL as `scopePath` and requires `providerScopePath` on the
selected connection's origin. Enabled organization metadata must belong to that exact connection;
a shared `dev.azure.com` origin does not establish coverage. Other providers use an owner or namespace
and derive target scope from the connection host. Discovery returns the full namespace for nested
repositories. Azure `providerProjectKey` is the stable project ID; `providerProjectDisplayName` is its
browser-visible name. Provider-family values are `azureDevOps`, `github`, `gitLab` and `forgejo`.

| Constraint | Contract |
|---|---|
| Revision | `revision`, `expectedRevision` and `expectedRemovedRevision` are positive decimal strings, from `"1"` through `"9223372036854775807"`. Preserve them as strings, including values above JavaScript's safe integer limit. |
| Management pagination | The opaque `snapshotVersion` covers **all matching target representations**, including identity, metadata, revision, lifecycle, crawl state and policy. Combine pages only when every version matches; equal counts are insufficient. |
| Removal | Removed identities continue to exclude customer submissions through overlapping configurations. A missing item on a management page does not confirm removal. |
| Restoration | Creating a removed repository returns 409 with `removedTarget`. Restore through creation with `restoreRemovedTarget: true`, `expectedRemovedRevision` and current provider access. Restoration preserves the target ID, sets the requested lifecycle, replaces destination policy and leaves crawling off. Lifecycle PATCH cannot restore a removed target. |
| Administrative writes | Canonical target deletion returns 409 in every lifecycle state. Protected lifecycle/filter conflicts also return 409 without partial settings changes. Generic crawl configurations retain administrative deletion. |
| Branch patterns | Empty patterns allow all branches. Up to 100 patterns of at most 512 characters are accepted; this bound does not truncate provider branch names. Exact names and case-insensitive `*`/`**` path globs are supported. |
| Pattern validation | ProPR removes `refs/heads/` and surrounding whitespace. Empty and dot segments do not affect matching or duplicate detection. Blank/control-character patterns, patterns without effective segments and equivalent duplicates return field errors without a write. |
| Candidate policy | Restricted policies exclude candidates without a destination branch. Fresh coordinate submissions check the current branch and canonical identity; generic configurations cannot bypass target policy. |

## Pull request discovery

All paths below start with `/api/clients/{clientId}/review-targets`. Every read, including cached reads,
requires current client access, target policy and an active, verified selected connection covering the
enabled saved scope. Adapters use that connection's current credentials without another connection or
installation-credential fallback. Tenant machine callers require current tenant ownership.

Installed adapters require positive native pull request or merge request numbers. The domain also
stores an external review identifier; these operations do not accept opaque-only review identities.

| Operation | Input | Outcome |
|---|---|---|
| `GET /{targetId}/open-reviews` | Supply `connectionId`. | ProPR returns at most 100 policy-matching open or draft reviews with available branches, author, URL and revision. Successful empty results are empty lists; provider failures return fixed 502 feedback. |
| `GET /{targetId}/open-reviews/{number}/metadata` | Supply `connectionId` and a positive native number. | ProPR returns nullable message/discussion counts, `isComplete` and `resolutionSupported`. Provider failures return fixed 502 feedback. |
| `POST /overview` | Supply `sources` (target/connection pairs), non-secret selection `binding`, optional `cursor`, `page`, `pageSize`, `loadMore` and `reload`. | ProPR returns immutable cumulative rows, source outcomes, coverage, nullable `totalRows`, observation times, freshness, expiry and next refresh time. Responses use `Cache-Control: no-store`. |

The example ingress URL is `POST https://localhost:5443/api/clients/{clientId}/review-targets/overview`.
Backend-relative OpenAPI paths omit the ingress `/api` prefix.

| Overview constraint | Contract |
|---|---|
| Pages | `pageSize` defaults to 25 and permits at most 100. Pages above one require a generation cursor. |
| Loading | `loadMore` creates a cumulative generation returned at page 1. `reload` uses the displayed generation cursor; omitting it starts a new read. |
| Timing | Observations are fresh for 60 seconds. Refresh attempts share a 60-second cooldown, including failures. Generation eligibility is at most 15 minutes and cannot exceed original listing or metadata deadlines. |
| Coverage | Each load attempts at most 8 sources and consumes native pages under one source refresh. Each generation covers at most 100 sources. Source `isComplete` is true only after terminal native coverage; null denotes older observations without coverage evidence. Source `collectedRows` counts distinct eligible observations. Page `isComplete` reports complete listing coverage for all selected sources, independent of visible metadata completeness. `totalRows` counts collected display rows, not an upstream total. |
| Response capacity | Serialized responses are limited to 2 MiB. Capacity refusal returns no items or actionable cursor and `totalRows: null`, with source outcomes and next permitted refresh time. Unavailable totals are not zero. |
| Expiry | Expired navigation requires a new read. Replacements cannot reactivate an expired cursor. |
| Confirmed denial | `accessDenied` invalidates affected observations and retained cursors. Metadata-only permission denial keeps eligible listing rows with unavailable counts. |
| Transient failure | `throttled` and other transient failures can retain eligible stale rows with their original observation times and deadlines. |
| Metadata | Unavailable or incomplete counts are not zero. Nullable fields, `isComplete` and `resolutionSupported` describe the result; independently known counts can remain available. Complete empty collections have zero counts. Listing does not read discussions for every candidate. |

| Metadata field | Meaning |
|---|---|
| `totalComments` | Published user messages from all authors, not only the reviewer. Deleted/system messages and unpublished review drafts are excluded where the provider exposes them. |
| `resolvedDiscussions`, `unresolvedDiscussions` | Native discussion counts, not message counts or review approvals. Forgejo returns null for both and `resolutionSupported: false`. |
| `isComplete` | The bounded provider read completed. Missing states, malformed fields or overlapping pagination can leave counts unknown. |
| Read limits | REST reads use at most 12 data requests per review and at most 2 MiB per response, with pages up to 100 items. GitLab inspects at most 3,000 notes; Azure DevOps permits at most 1,000 threads and 10,000 comments. Reads have a 15-second deadline. |

GitHub counts conversation comments, review comments and nonblank published review summaries; GitLab
uses discussion notes; Azure DevOps uses live text comments and native thread status. Forgejo counts
issue comments, published code comments and nonblank published review summaries once. Selected Forgejo
verification and metadata preserve deployment prefixes; open-review discovery does not support them.

## Pull request list

All paths below start with `/api/pull-requests`. ProPR answers for the active clients in which the caller
holds a role. For a platform administrator, ProPR answers for the clients of the System tenant and the
clients that an active elevation covers, and each listed client that an elevation covers adds a content
read to the elevation. A `clientId` of another client answers `403` with the code `elevation_required`.
Every operation answers `503` when the installation runs without a database.

| Operation | Input | Outcome |
|---|---|---|
| `GET /` | Optional `clientId`, repeated `state`, `provider`, `repository`, `author` and `vote`, and `owner`, `search`, `areaPath`, `team` and `limit` (1–1000, default 200). | ProPR returns the matching pull requests newest change first, each once with the clients that reach it, the total number of matches, the refresh state of each client and the filter choices. Each client of a pull request carries `latestReview`, the latest review job in that client, and `automaticReviewsSuppressed`, which is true while a stop pauses the automatic reviews of the pull request in that client. `hasActiveReview` is true while the client has a queued, running or held review job of the pull request, also when the latest review job has finished. `hasRunningReview` is true for a queued or running job and for a job that waits for admission, and false for a job that a budget holds. An Azure DevOps pull request carries `areaPaths`, the area paths of its linked work items, and `teams`, the teams that own them, each with `id`, `name` and `project`, from every client that reaches it. `areaPath` matches the pull requests with that area path or a path below it, without regard to case, and `team` takes the `id` of a team. The filter choices list the area paths with the paths above them and the teams. ProPR queues a refresh of every repository whose last refresh is more than two minutes old. |
| `POST /refresh` | Optional `clientId`. | ProPR makes every repository of the client, or of every client of the caller, due at once. Per client the response contains `forced: false` and `retryAt` when the last forced refresh of that client is less than 30 seconds old. |
| `GET /filter-sets` | None. | ProPR returns the filter sets of the caller, ordered by name, each with `id`, `name`, `filters`, `createdAt`, `updatedAt` and `clientAvailable`, which is false when the set names a client whose pull requests the caller can no longer list. |
| `POST /filter-sets` | The body `{ "name": "...", "filters": { ... } }`. `filters` takes `clientId`, `search`, `states`, `provider`, `owner`, `repositories`, `authors`, `vote`, `areaPath` and `team`, each optional. `states`, `repositories` and `authors` are lists. | ProPR saves the set for the caller and answers `201` with the set. A name of 1 to 100 characters, texts of at most 256 characters and a `clientId` whose pull requests the caller can list are required; otherwise ProPR answers `400`. A caller holds at most 50 sets, and a further set answers `400`. A name that another set of the caller has, without regard to case, answers `409`. |
| `PUT /filter-sets/{id}` | The body of `POST /filter-sets`. | ProPR replaces the name and the filters of the set and answers with the set. The same checks apply, and a set of another user answers `404`. |
| `DELETE /filter-sets/{id}` | None. | ProPR deletes the set and answers `204`, or `404` when the caller has no set with this identifier. |

The [pull requests](../concepts/pull-requests.md) page describes the refresh and the columns. To start or
stop a review of a listed pull request, send the `providerScopePath`, `providerProjectKey` and
`repositoryId` of a client of the pull request, with the number as `pullRequestId`, to
[`by-coordinates`](#trigger-a-review-from-coordinates-alone) or
[`by-coordinates/stop`](#stop-the-reviews-of-a-pull-request).

## Pull request view

The PR view names a pull request by its provider, the base URL of its host, its repository ID and its number. The
operations below take them as the query parameters `provider`, `host`, `repository` and `number`. ProPR compares the
host without a trailing slash, and compares the host and the repository without regard to case. Review jobs and thread
passes that ProPR wrote before it recorded the host count for the host of their scope coordinate. For Azure DevOps the
scope coordinate is the organization address, and for GitHub, GitLab and Forgejo it is the address of the host. ProPR
leaves out such a record when its scope coordinate lies on another host. ProPR answers for the
clients of the [pull request list](#pull-request-list): for a user, the clients in which the user holds a role, and for
a platform administrator, the clients of the System tenant and the clients that an active elevation covers. A path or a
`clientId` that names a client in which the user holds no role answers `403`. An operation under
`/api/clients/{clientId}/pull-requests/view` answers `404` when neither the pull request list nor a review job of the
client contains the pull request. Every operation answers `503` when the installation runs without a database.

The overview, the conversation and the state read the pull request with the source-control connection of the
client. ProPR keeps a temporary copy of each read and reads each part of the copy, the overview or the conversation,
from the provider at most once a minute; within the minute the operations answer from the copy. ProPR reads the
provider within the minute in three cases: after a forced refresh with `POST .../view/refresh`, on every request when
`PULL_REQUEST_VIEW_COPY_IDLE_MINUTES` is `0`, and on every request for a part that is larger than the size limit of the
copy, 32 MiB, because ProPR stores no content for such a part.

The changed files and the diffs belong to a revision of the pull request: its head commit, its base commit and, on
Azure DevOps, its iteration. ProPR keeps them in the copy until the pull request has a new revision or a forced refresh
runs. ProPR stores no diff that is larger than 2 MiB and reads such a diff from the provider on every request. A
comparison with `compareTo` takes the head commit of a completed ProPR review of the pull request in the client, as
`lastReviewedHeadSha` of the file list gives it, the head commit of a reviewed mark of the caller, as
`lastMarkedHeadSha` of the reviewed marks gives it, or a commit of the revision list of the pull request, as
`view/revisions` lists it. ProPR accepts the head commit of a mark also after a force push removed it from the revision
list; the comparison then reads the provider, which can fail for a commit that is no longer part of the branch. The
commit list of `view/commits` and the files and diffs of each commit belong to the revision of the pull request as
well, and ProPR keeps them in the copy until the pull request has a new revision.

A user marks files of a pull request as reviewed with `PUT .../view/review-marks`, and ProPR keeps the marks per user
and client. ProPR stores each mark with the head commit of the file list that the user marked the file in and, when that
commit is the current head, with the diff version of the file. The head commit has to be the current head or a commit of
the revision list of the pull request. Azure DevOps lists the Git objects of both sides of a
change, GitHub the Git object at the head and the patch, and GitLab the diff, and ProPR builds the diff version from
them; Forgejo lists no patch, and a file without a diff in the list has no diff version. A mark at the current head is
`valid`. A mark with a diff version stays `valid` while the file list gives the file the same diff version, also after
a rebase or a force push, and ProPR reads no comparison for it. A mark without a diff version stays `valid` while the
comparison between its head commit and the current head does not list the file; ProPR compares the 10 newest such head
commits, and the marks at older ones are `outdated`. A mark is `outdated` when ProPR cannot read the file list or the
comparison. ProPR deletes the marks of a pull request 30 days after it was merged or closed.

Comments and pull request actions need the capability `pull-request-actions`; see
[editions and licensed features](editions.md). Without it, `POST .../view/comments`, `POST .../view/comments/replies`,
`PUT .../view/comments/status`, `PUT` and `DELETE .../view/comments/own`, every `POST` and `PUT` under
`.../view/review-drafts`, `PUT .../view/vote`, `POST .../view/merge`, `POST .../view/close`, `POST .../view/reopen`, `POST .../view/ready` and `POST .../view/draft` answer `409` with
`error` set to `premium_feature_unavailable`, `feature` set to `pull-request-actions`, `message` and `reason`, as every
unavailable capability does. ProPR checks the capability after the role of the caller in the client and before it
checks the parameters and the body of the request, looks for a token or calls the provider. `comment-access` and
`action-access` answer with the code `unlicensed` and the message of the capability, and this code takes precedence
over every other code of the access. The reading operations, the deletion of drafts, the reviewed marks, the refresh and
the start and stop of reviews need no capability.

| Operation | Input | Outcome |
|---|---|---|
| `GET /api/pull-requests/view/clients` | The four identity parameters. | ProPR returns the clients of the caller that list the pull request in their pull request list or that reviewed it, ordered by name. For a user these are clients in which the user holds a role. For a platform administrator these are all active clients, and `contentReadable` marks the clients whose content the administrator can read. Each client carries the role of the caller and the coordinates of the pull request in that client: those of the pull request list when the list of the client contains the repository, and otherwise those of the newest review job. The review actions of the view send these coordinates. `defaultClientId` is the first of these clients whose content the caller can read, or the first client when the caller can read none. The answer holds no content of a client. |
| `GET /api/clients/{clientId}/pull-requests/view/resolve` | `repository` and `number`, optional `scope` and `project`, as the review jobs of the client name the pull request. | ProPR returns `provider`, `hostBaseUrl`, `repositoryId` and `number`. Use `hostBaseUrl` as the `host` query parameter and `repositoryId` as `repository` in the other operations. The newest review job of the client at these coordinates gives the host: the host that the job recorded, or the host of its scope coordinate. Without such a job, ProPR uses the pull request list of the client when exactly one host lists the repository with a pull request of that number. Otherwise ProPR answers `404`. |
| `GET /api/clients/{clientId}/pull-requests/view` | The four identity parameters. | ProPR returns the overview of the pull request in the client. When the client covers the repository and the provider answers, the title, the state, the author, the branches, the head and base commits, the address, the description and the linked items come from the provider or from the temporary copy. `contentSource` is then `live` or `copy`, `contentReadAt` is the time when that read began, and each linked item carries its type, title, state and address. When ProPR cannot read the provider, `contentSource` is `retained` and `liveFailure` contains the reason: `notCovered`, `noConnection`, `notFound`, `refused`, `throttled` or `failed`. The description and the base commit are then null and the linked items are empty, and the title, the state, the author, the branches and the head commit are the fallback values: those of the pull request list of the client, or, when the list does not contain the pull request, those of the newest review job of the client, without a state. `source` is `index` when the fallback values come from the pull request list and `reviewJob` when they come from the review job. The build status, the votes and the times of creation, change and closing come from the pull request list in either case, and a pull request with `source` set to `reviewJob` has none. `reviewProviderScopePath`, `reviewProviderProjectKey` and `reviewRepositoryId` are the coordinates of the newest review job, under which ProPR stores the retained threads, diffs and findings. `blockedCoordinates` lists the coordinates under which the pull request is blocked in the client, from the pull request list or from a review job; `POST .../reviewing/blocked-prs/unblock` lifts a block with these coordinates. `hasActiveReview` and `hasRunningReview` cover every review job of the pull request in the client, as in the pull request list. A platform administrator needs an elevation for a client outside the System tenant. |
| `GET /api/clients/{clientId}/pull-requests/view/threads` | The four identity parameters. | ProPR returns the conversation of the pull request: the file threads, the general comments, the review summaries and the activity entries of the provider, each thread with its comments in order. `kind` is `file`, `general`, `reviewSummary` or `activity`. For a file thread, `line` is the line on the new side, and for a range of lines its last line; a thread on the old side has `line` set to null and `oldLine` set to its line on the old side. `startLine` is the first line of a range on the side of the thread, and null for a thread on one line. A comment carries `isAiAuthored` when ProPR wrote it, under the account of the connection or as recorded for a review job, and `originatingJobId` is the identifier of that job when ProPR recorded it. `source` is `live` or `copy`, as for the overview. When ProPR cannot read the provider, the threads come from the retained comment threads of the client with `source` set to `retained`, or the list is empty with `source` set to `unavailable`, and `liveFailure` contains the reason. A platform administrator needs an elevation for a client outside the System tenant. |
| `GET /api/clients/{clientId}/pull-requests/view/state` | The four identity parameters. | ProPR returns the head and base commits, the iteration, the number of threads and comments, the time of the newest activity, the times when the reads began and `stamp`, which changes when the revision, the title, the description, the linked items, the conversation or a value of the pull request list or the review jobs, such as the latest review or the build status, changes. The answer holds no content, and the view polls it to learn about changes. ProPR reads the provider when the temporary copy is older than one minute. For a platform administrator without an elevation for the client, ProPR reads no provider and returns the state of the copy, or `source` set to `unavailable` when there is no copy. |
| `GET /api/clients/{clientId}/pull-requests/view/files` | The four identity parameters, optional `compareTo`. | ProPR returns the changed files of the pull request at its current revision, in the order of the provider. Each file carries `filePath`, `originalPath` for a renamed file, `changeType` (`Added`, `Modified`, `Deleted` or `Renamed`), `revisionKey` and the numbers of added and deleted lines. Azure DevOps lists no line counts, and Forgejo lists none for a comparison, so `additions` and `deletions` are null for them; the diff of a file carries its line counts. `revision` holds the key, the head and base commits and the iteration. With `compareTo`, ProPR lists the files that changed between that commit and the current head commit. A `compareTo` that is no full commit hash, or neither the head commit of a completed review of the client nor a commit of the revision list of the pull request, answers `400`. When a rebase or a force push removed that commit from the history of the branch, GitHub and Forgejo compare from an older commit, so ProPR answers with `liveFailure` set to `failed` and a message. `source` is `live` or `copy`. When ProPR cannot read the provider, the list is empty, `source` is `unavailable`, `liveFailure` contains the reason, and `liveFailureMessage` describes the failed read, for example that GitLab returned only part of the changes. GitHub lists at most 3,000 files of a pull request and 300 files of a comparison, and ProPR answers a pull request beyond these limits with `liveFailure` set to `failed`. With `commit`, a full commit hash of the commit list of `view/commits`, ProPR lists the files that the commit changes against its first parent. `commit` and `commitParent` then hold the commit and its first parent, and `revision` stays the revision of the pull request. On GitHub, the limit of 300 files of a comparison applies to a commit as well. A `commit` that is no full commit hash, that the commit list does not hold, or that comes together with `compareTo` answers `400`. A commit without a parent answers with `liveFailure` set to `failed` and a message. A platform administrator needs an elevation for a client outside the System tenant. |
| `GET /api/clients/{clientId}/pull-requests/view/file-diff` | The four identity parameters, `revision` and `path` as the file list gives them in `revisionKey` and `filePath`, optional `compareTo` or `commit`. | ProPR returns the diff of the file in unified format with file headers. The diff of a renamed file compares the old path with the new path. `availability` is `Available`, `Binary`, or `ProviderUnavailable` when ProPR cannot show the diff of the file; `availabilityMessage` gives the reason. Azure DevOps and Forgejo return no diff, so ProPR builds it from the content of the file at the base and at the head. ProPR shows no diff of a file larger than 2 MiB and treats a file with a NUL byte in its first 8,000 bytes as binary. When the pull request has a new revision, ProPR answers `409` with the code `revision_changed` and the current revision in `revision`, and the caller loads the file list again. A path that the pull request does not change in the revision answers `404`. With `commit`, the diff shows the change of the file in that commit against its first parent, and `commit` holds the commit. The checks of `commit` are those of the file list, and a path that the commit does not change answers `404`. When ProPR cannot read the provider, `availability` is `ProviderUnavailable` and `liveFailure` contains the reason. A platform administrator needs an elevation for a client outside the System tenant. |
| `GET /api/clients/{clientId}/pull-requests/view/revisions` | The four identity parameters. | ProPR returns the iterations of an Azure DevOps pull request or the commits of a GitHub, GitLab or Forgejo pull request, newest first and at most 250. Each entry carries `headSha`, `iteration` for Azure DevOps, `title`, `author` and `createdAt`. `truncated` is true when the pull request has more revisions. ProPR keeps the list in the copy until the pull request has a new revision. `source`, `liveFailure` and `liveFailureMessage` behave as for the file list. A platform administrator needs an elevation for a client outside the System tenant. |
| `GET /api/clients/{clientId}/pull-requests/view/commits` | The four identity parameters. | ProPR returns the commits of the pull request in the order of the provider, at most the number in `limit`, 250. Each commit carries `sha`, `parents` with the first parent first, `message`, `subject` with the first line of the message, `messageTruncated`, `authorName` and `authoredAt`. When the provider lists no parents with the commits, as Azure DevOps does, `parents` is empty, and the file list of a commit gives the first parent in `commitParent`. Azure DevOps lists a long message shortened and sets `messageTruncated`. `truncated` is true when the pull request has more commits. `source`, `liveFailure` and `liveFailureMessage` behave as for the file list. ProPR retains no commits, so the list is empty when ProPR cannot read the provider. A platform administrator needs an elevation for a client outside the System tenant. |
| `GET /api/clients/{clientId}/pull-requests/view/review-marks` | The four identity parameters. | ProPR returns the files that the caller marked as reviewed, ordered by path, each with `filePath`, `headSha`, `markedAt` and `status` (`valid` or `outdated`), together with the current `revision` and `lastMarkedHeadSha`, the head commit of the newest mark that is not at the current head. A caller reads only their own marks. Without marks, ProPR reads no provider. For a platform administrator, ProPR reads no provider, also during an elevation, and the marks at earlier head commits are `outdated`. |
| `PUT /api/clients/{clientId}/pull-requests/view/review-marks` | The four identity parameters and the body `{ "headSha": "...", "files": [{ "path": "...", "reviewed": true }] }`. | ProPR marks the files with `reviewed: true` at `headSha`, the head commit of the file list that the caller saw, removes the marks of the files with `reviewed: false`, and answers `204`. Marking a file again moves its mark to the new head commit. ProPR takes the diff versions from the file list of the current revision; the request carries none. `headSha` must be a full commit hash, and `files` lists 1 to 3,000 files, each once, with a path of at most 1,024 characters; otherwise ProPR answers `400`. When the request marks a file, `headSha` must be the current head or a commit of the revision list of the pull request, and ProPR answers `400` for another commit and when it cannot read the revisions. For a platform administrator, ProPR reads no provider and accepts only the head commit of the temporary copy. A user holds at most 10,000 marks per pull request, and a change beyond answers `400`. |
| `POST /api/clients/{clientId}/pull-requests/view/refresh` | The four identity parameters. | ProPR reads the overview and the conversation from the provider again and returns the state. The next request for the file list or a diff reads the provider as well. ProPR accepts one refresh per pull request and connection of the client every 10 seconds and answers a further refresh with `429`, the code `refresh_too_soon`, `retryAfterSeconds` and the `Retry-After` header. When `PULL_REQUEST_VIEW_COPY_IDLE_MINUTES` is `0`, ProPR keeps no copy and does not limit the refresh. A platform administrator needs an elevation for a client outside the System tenant, because a refresh reads content from the provider. |
| `GET /api/clients/{clientId}/pull-requests/view/comment-access` | The four identity parameters. | ProPR returns whether the caller can comment on the pull request in the client: `canComment`, and when the caller cannot, `code` and `message`. The codes are `unlicensed` when the license of the installation does not cover pull request actions, `comment_role` for a role below `ClientUser`, `elevation_required` for a platform administrator without an elevation for the client, `not_live` when ProPR cannot read the pull request with the connection of the client, `personal_tokens_disabled` when the tenant of the client does not permit personal tokens, `no_covering_token` when no token of the caller covers the organization and the repository, and `token_refused` when the provider refused every covering token at its last check. `token` carries the identifier, the label and the account of the token that ProPR uses. Of several covering tokens, ProPR takes a token whose selection names the repository before a token for every repository, then the token verified most recently. `statuses` lists the thread statuses to offer for the provider: every status on Azure DevOps, `active` and `fixed` on GitHub and GitLab, and none on Forgejo, where `statusNote` explains why. `editableThreadKinds` and `deletableThreadKinds` list the kinds of thread in which the caller can edit and delete own comments: `general` and `file` on every provider, and for an edit also `reviewSummary` on GitHub. The answer holds no content. |
| `GET /api/clients/{clientId}/pull-requests/view/action-access` | The four identity parameters, optional `fresh`. | ProPR returns which votes the caller can cast and which actions the caller can take on the pull request in the client, and the readiness of the pull request. `votes` lists the votes of the provider in the order of the vote menu: `approve`, `approveWithSuggestions`, `waitForAuthor`, `reject` and `reset` on Azure DevOps, `approve`, `requestChanges` and `reset` on GitLab, and `approve` and `requestChanges` on GitHub and Forgejo. GitHub withdraws a vote only through a dismissal, and Forgejo only by deleting the review with its comments, so ProPR offers no `reset` there. Each vote carries `label`, `available`, `requiresText`, and `code` and `message` when the caller cannot cast it; an available vote can carry a note in `message`. The checks run in the order of the comments, with `action_role` in place of `comment_role`, and ProPR uses the token that the comment access names. A vote is also unavailable with `state_changed` on a merged or closed pull request, on an Azure DevOps draft and for a `reset` without a vote of the caller, and with `own_pull_request` when the account of the token wrote the pull request on GitHub or Forgejo, or wants to approve on a GitLab project that prevents it. Azure DevOps accepts the votes of the author, and an approval then carries a note when the minimum reviewers policy does not count it. `currentVote` is the vote of the account of the token, and `isAuthor` tells whether that account wrote the pull request. `readiness` holds the state, the `revision`, whose `key` compares with `revisionKey` of the file list, the author, the reviewers with their votes, `mergeability` (`mergeable`, `blocked`, `conflicts`, `checking` or `unknown`), the `blockers` with `kind`, `name` and `status`, `checksState`, and `mergeOptions` with the merge strategies of the repository, the default strategy, the squash setting of a GitLab project, the deletion of the source branch, and whether the provider takes a merge message and completes work items. A required check that has not reported carries the status `expected`. `checksState` is the combined state of every check of the head commit on GitHub and Forgejo; it also covers checks that the branch does not require, so only the entries of `blockers` block the merge. ProPR reads the readiness with the connection of the client and keeps it in the temporary copy for one minute; with `fresh=true` it reads the provider again when the readiness is older than 10 seconds. `actions` lists `merge`, `close`, `reopen`, `ready` and `draft` with `label`, the name that the provider uses, such as `Complete` and `Abandon` on Azure DevOps, `available`, and `code` and `message` when the action is unavailable; an available merge can carry a note in `message`. The checks above apply to every action with their codes. An action is also unavailable with `state_changed` when the state of the pull request does not allow it: a merge needs an open pull request that is not a draft, a close an open pull request or a draft, a reopening a closed pull request, `ready` a draft, and `draft` an open pull request. A merge is also unavailable with `completion_queued`, `merge_conflict` or `merge_blocked`, the last with the names of the blockers in `message`. An available `draft` on Azure DevOps carries a note in `message` that Azure DevOps removes all votes, and an available `ready` or `draft` on Forgejo a note that ProPR changes the title. `bypass` is null on providers without a bypass of branch policies. On Azure DevOps, `available`, `code` and `message` of `bypass` state whether ProPR offers the caller a completion despite blocking branch policies, and the reason when not: the checks above, `not_live` without a readiness, the merge state, `merge_conflict`, `no_blocking_policy` when no branch policy blocks the completion, and `bypass_role` when the caller holds no membership in the client with the role `ClientAdministrator` or is a platform administrator. When `bypass` is available and only branch policies block the completion, the merge stays available. When the read of the readiness fails, `readiness` is null and `readinessFailure` contains the reason. A refusal of the checks above keeps its code, so a caller below `ClientUser` keeps `action_role`; otherwise every vote and every action is unavailable with `not_live`. Without the capability `pull-request-actions`, `code`, every vote, every action and `bypass` carry `unlicensed`, and the answer keeps the readiness. `readinessFailure` is null when ProPR did not try to read the readiness, which is the case when the client cannot read the pull request live and for a platform administrator without an elevation. A platform administrator without an elevation for the client receives `elevation_required`, and ProPR reads no provider for the answer. Under an elevation, ProPR records the read of the readiness in the audit history of the tenant and answers `503` without the readiness when it cannot write the record. |
| `PUT /api/clients/{clientId}/pull-requests/view/vote` | The four identity parameters and the body `{ "vote": "...", "headSha": "...", "text": "..." }`. | ProPR casts the vote with the personal token that `action-access` names and answers `200` with `outcome` set to `voted`, the `state` after a new read of the conversation, and `access`, the answer of `action-access` with the readiness that ProPR reads after the vote. `vote` takes a name of `votes`. Every vote except `reset` needs `headSha`, the full head commit that the caller saw. `text` holds 1 to 8,000 characters and is required for `requestChanges` on GitHub and Forgejo; the other votes take no text. An unknown vote, a missing or shortened `headSha`, a missing text or a text for a vote without one answers `400` before ProPR looks for a token. ProPR runs the checks of `action-access` again on a readiness of at most 10 seconds and, for every vote except `reset`, reads the head commit from the provider before the write. GitHub and Forgejo bind the vote to `headSha`, and so does GitLab for `approve`. Azure DevOps votes and GitLab change requests carry no commit, so ProPR checks the head right before the write, and a commit that arrives between the check and the write can still be covered by the vote. A role below `ClientUser`, a disabled tenant switch, a missing, refused or insufficient token and a token of the account of the connection answer `403` with `code` and `error`: `action_role`, `personal_tokens_disabled`, `no_covering_token`, `token_refused`, `token_permission` or `same_account_as_connection`. `409` answers `not_live`, `state_changed` with the `state` of the pull request, `own_pull_request`, `action_unsupported` for a vote that the provider does not have, and `revision_changed` with the current revision in `revision` when the head commit of the provider differs from `headSha`. When the provider refuses the token, ProPR records the refusal on the token. GitLab answers `401` both for a refused token and for an account that may not approve, so ProPR answers an approval refused with `401` with `token_permission` and does not record a refusal on the token. A limit of the provider answers `429` with `retryAfterSeconds` and the `Retry-After` header. A vote that the provider refused for another reason, did not confirm, or that did not reach the provider answers `502` with `write_refused`, `write_unconfirmed` or `provider_unavailable`. After a vote, ProPR writes the reviewers and their votes into the pull request list of the client. When a read after the vote fails, the answer is still `200`, and `state` or `access` is null; the provider recorded the vote nevertheless. A platform administrator needs an elevation for a client outside the System tenant, and ProPR records the readiness of the answer as a content read. When the elevation ends during the vote, `access` carries the code `elevation_required` and no readiness. When ProPR cannot write the record of the read, it answers `503`, although the provider recorded the vote. After an answer that leaves open whether the provider recorded the vote, such as `write_unconfirmed`, `provider_unavailable`, a `503` or a lost connection, the caller reads `currentVote` from `action-access` with `fresh=true` before it votes again. |
| `POST /api/clients/{clientId}/pull-requests/view/merge` | The four identity parameters and the body `{ "headSha": "..." }`, with the optional fields `strategy`, `deleteSourceBranch` and `message`, `squash` on GitLab, and `transitionWorkItems`, `bypassPolicies` and `bypassReason` on Azure DevOps. | ProPR merges the pull request, and on Azure DevOps completes it, with the personal token that `action-access` names. It answers `200` with `outcome` set to `merged`, or `202` with `queued` when Azure DevOps still holds the completion in its queue after four reads within four seconds. The answer carries `state` and `access` as the answer of a vote does, and `note` when the provider merged the pull request but the source branch remains, for example after a refused deletion on GitHub or Forgejo. On GitHub, ProPR deletes the source branch after the merge only when the branch still points at `headSha`. `headSha` is the full head commit that the caller saw and is required. `strategy` takes a name of `mergeOptions.strategies` of `action-access`, `squash` is accepted on GitLab and `transitionWorkItems` on Azure DevOps, and `message` holds at most 8,000 characters. An option that the request leaves out takes the default of `mergeOptions`. `bypassPolicies` is `true` only with `bypassReason` of 1 to 500 characters, and `bypassReason` is sent only with `bypassPolicies`. A missing or shortened `headSha`, an unknown strategy, an option on a provider without it, a message that is too long, a bypass without a reason and a reason without a bypass answer `400` before ProPR looks for a token. The checks of `action-access` answer with their codes. A bypass needs a membership of the caller in the client with the role `ClientAdministrator`. A `ClientUser`, a tenant administrator without such a membership and a platform administrator, also with a membership and under an elevation, receive `403` with `bypass_role`, and a bypass on another provider than Azure DevOps answers `409` with `action_unsupported`. ProPR reads the readiness again before the merge: a merged, closed or draft pull request answers `409` with `state_changed` and its `state`, a queued Azure DevOps completion answers `completion_queued`, and a strategy, a squash setting or a branch deletion that `mergeOptions` does not allow answers `strategy_not_allowed`. GitLab merges with the merge method of the project and takes no strategy, so a `strategy` for GitLab other than that method, or any `strategy` when `mergeOptions` holds no method, also answers `strategy_not_allowed`. On GitLab, a merge that keeps the source branch first clears the option Delete source branch of the merge request, and ProPR does not merge when GitLab refuses to clear it. A head commit of the provider that differs from `headSha` answers `revision_changed` with the current revision, and every provider also checks the head commit at the merge. For a bypass, ProPR writes `pull_request.policy_bypass` with the reason to the audit history of the tenant before it sends the completion, and answers `503` with `audit_unavailable` and sends nothing when it cannot write the entry. A merge that a policy, an approval, a check or a discussion blocks answers `409` with `merge_blocked`, the text of the provider in `error` and the `blockers` of a new readiness read; conflicts answer `merge_conflict`. A token without the permission answers `403` with `token_permission`, a limit of the provider answers `429`, and another refusal, an unconfirmed merge or an unreachable provider answers `502` as for a vote. After a merge, ProPR shows the pull request as merged in the pull request list of the client, with the time of the merge, until the next refresh that reads the pull request. A platform administrator needs an elevation for a client outside the System tenant; ProPR records the merge request as a content write before the merge, and the readiness of the answer and the `blockers` of a refused merge as a content read. When the elevation ends during the merge, or ProPR cannot write the record of the read, a refused merge answers without `blockers`. After an answer that leaves open whether the provider merged the pull request, the caller reads the readiness with `fresh=true` before it merges again. |
| `POST /api/clients/{clientId}/pull-requests/view/close` | The four identity parameters, no body. | ProPR closes the pull request without a merge, and on Azure DevOps abandons it, with the personal token that `action-access` names. It answers `200` with `outcome` set to `closed`, and with `state` and `access` as the answer of a vote does. A close carries no head commit. ProPR runs the checks of `action-access` and reads the pull request from the provider: a merged or closed pull request answers `409` with `state_changed` and its `state`, and a pull request that ProPR cannot read live answers `not_live`. The refusals of the token and of the provider answer as for a vote. After the close, ProPR shows the pull request as closed in the pull request list of the client, with the time of the close, until the next refresh that reads the pull request. A platform administrator needs an elevation for a client outside the System tenant; ProPR records the close as a content write before it calls the provider, and the readiness of the answer as a content read. |
| `POST /api/clients/{clientId}/pull-requests/view/reopen` | The four identity parameters, no body. | ProPR reopens the closed pull request, and on Azure DevOps reactivates it, with the personal token that `action-access` names. It answers `200` with `outcome` set to `reopened`, and with `state` and `access` as the answer of a vote does. An open or merged pull request answers `409` with `state_changed` and its `state`, because no provider reopens a merged pull request. A provider can also refuse to reopen a closed pull request, for example GitHub when the source repository was deleted; ProPR then answers `409` with `state_changed` and the reason of the provider. Otherwise the reopening answers as a close does. After the reopening, ProPR shows the pull request as open in the pull request list of the client, or as a draft when the readiness after the reopening shows a draft. |
| `POST /api/clients/{clientId}/pull-requests/view/ready` | The four identity parameters, no body. | ProPR publishes the draft with the personal token that `action-access` names. It answers `200` with `outcome` set to `ready`, and with `state` and `access` as the answer of a vote does. An open, closed or merged pull request answers `409` with `state_changed` and its `state`. On Forgejo, ProPR removes the prefix `WIP:` or `[WIP]` from the start of the title, in upper or lower case, and a draft whose title starts with another prefix answers `409` with `action_unsupported`. On GitHub, ProPR sends the node id of the pull request from the readiness. Otherwise the publishing answers as a close does. After the publishing, ProPR shows the pull request as open in the pull request list of the client, with the title that the provider returned. |
| `POST /api/clients/{clientId}/pull-requests/view/draft` | The four identity parameters, no body. | ProPR converts the open pull request to a draft with the personal token that `action-access` names. It answers `200` with `outcome` set to `drafted`, and with `state` and `access` as the answer of a vote does. A draft, a closed and a merged pull request answer `409` with `state_changed` and the `state`. Azure DevOps removes all votes of the pull request. On Forgejo, ProPR puts `WIP: ` before the title; when the instance does not treat that prefix as a draft, ProPR answers `409` with `action_unsupported` and changes the title back, or asks the user in the message to change it in Forgejo when that change fails. On GitHub, a repository without drafts answers `409` with `action_unsupported`. Otherwise the conversion answers as a close does. After the conversion, ProPR shows the pull request as a draft in the pull request list of the client, with the title that the provider returned. |
| `POST /api/clients/{clientId}/pull-requests/view/comments` | The four identity parameters and the body `{ "text": "..." }`, with an optional `anchor` for a comment on lines of a changed file. | ProPR posts a general comment with the personal token of the caller and answers `201` with `commentId`, `threadKey` and the `state` after a new read of the conversation. The text holds 1 to 8,000 characters, and ProPR sends it unchanged. With `anchor`, the comment starts a thread on lines of a file: a review comment on GitHub and Forgejo, a discussion with a position on GitLab and a thread with a file context on Azure DevOps. `anchor` holds `revisionKey` and `path` as the file list gives them in `revisionKey` and `filePath`, `side` (`new` or `old`), `line`, and optionally `startLine` for a range, `oldLine` for a context line on the side `new`, `startColumn` and `endColumn` for a selection, and `quote`, the selected text of at most 1,500 characters, which ProPR appends to the text as a quote. A field out of range answers `400` before ProPR looks for a token. ProPR reads the revision of the pull request from the provider before the write and answers `409` with `revision_changed` and the current revision in `revision` when it differs from `revisionKey`, and `409` with `line_outside_diff` when the revision does not change the file or the lines do not lie in one hunk of the diff on their side. A position that the provider refuses answers `409` with `anchor_refused` and `providerStatus`. GitLab and Forgejo have no ranges, so ProPR posts a range there on its last line. On GitHub and Forgejo, `threadKey` comes from the conversation that ProPR reads after the write, and it is null when that read does not list the comment yet. A role below `ClientUser`, a disabled tenant switch, a missing, refused or insufficient token and a token of the account of the connection answer `403` with `code` and `error`: `comment_role`, `personal_tokens_disabled`, `no_covering_token`, `token_refused`, `token_permission` or `same_account_as_connection`. When the provider refuses the token, ProPR records the refusal on the token. `not_live` answers `409`. A limit of the provider answers `429` with `retryAfterSeconds` and the `Retry-After` header. A write that the provider refused for another reason, did not confirm, or that did not reach the provider answers `502` with `write_refused`, `write_unconfirmed` or `provider_unavailable`; after `write_unconfirmed`, ProPR reads the conversation again, and the caller checks for the comment before posting it again. A platform administrator needs an elevation for a client outside the System tenant. |
| `POST /api/clients/{clientId}/pull-requests/view/comments/replies` | The four identity parameters and the body `{ "threadKey": "...", "text": "..." }`, with the key of the thread as `threadId` of the conversation gives it. | ProPR posts a reply to the thread and answers `201` as for a general comment. On Forgejo, the reply to a thread on a line is a review comment on the same path, side and line, which the conversation lists in the same thread; the reply to a comment without a line is an issue comment that opens with a quote of the answered comment. ProPR looks up the thread in the conversation that it reads with the connection of the client and answers `404` with `thread_not_found` for a key that the conversation does not hold, and `409` with `action_unsupported` for an activity entry. The other answers are those of a general comment. |
| `PUT /api/clients/{clientId}/pull-requests/view/comments/status` | The four identity parameters and the body `{ "threadKey": "...", "status": "..." }`. | ProPR changes the status of the thread and answers `200` with `threadKey` and `state`. `status` is `active`, `pending`, `fixed`, `wontFix`, `closed` or `byDesign`, and another value answers `400` before ProPR looks for a token. Azure DevOps accepts every status. GitHub and GitLab resolve a thread for `fixed`, `wontFix`, `closed` and `byDesign` and reopen it for `active` and `pending`. A thread without a status, and every thread on Forgejo, answers `409` with `action_unsupported`. The other answers are those of a reply. |
| `PUT /api/clients/{clientId}/pull-requests/view/comments/own` | The four identity parameters and the body `{ "threadKey": "...", "commentId": "...", "text": "..." }`, with the keys as `threadId` and `commentId` of the conversation give them. | ProPR replaces the text of a comment of the caller with the personal token of the caller and answers `200` with `commentId`, `threadKey` and `state`. The text holds 1 to 8,000 characters, and ProPR sends it unchanged. A missing `threadKey` or `commentId`, or a text out of range, answers `400` before ProPR looks for a token. ProPR looks up the thread and the comment in the conversation that it reads with the connection of the client. A comment belongs to the caller when its author is the account of the covering token, compared without regard to case. A comment that ProPR posted belongs to no caller. GitHub, GitLab and Forgejo let an account with write access change the comments of other accounts, so ProPR checks the author itself and answers a comment of another account with `403` and `not_own_comment`. A key that the conversation does not hold answers `404` with `thread_not_found`. A comment that the thread does not hold, or that the provider does not find, answers `404` with `comment_not_found`. An activity entry and a kind of thread outside `editableThreadKinds` answer `409` with `action_unsupported`. Forgejo has no edit of a submitted review. The other answers are those of a reply. |
| `DELETE /api/clients/{clientId}/pull-requests/view/comments/own` | The four identity parameters, `threadKey` and `commentId`. | ProPR deletes a comment of the caller with the personal token of the caller and answers `200` with `commentId`, `threadKey` and `state`. `threadKey` is the key of the thread that holds the other comments of the thread after the deletion, and null when no comment remains. On Forgejo, the key of a thread on a line contains its first comment, so the key changes when the first comment is deleted. GitHub and Forgejo delete no submitted review, so `deletableThreadKinds` holds no review summary. Azure DevOps keeps a deleted comment marked as deleted, and the conversation leaves it out. The checks and the other answers are those of an edit, with `deletableThreadKinds` in place of `editableThreadKinds`. |
| `GET /api/clients/{clientId}/pull-requests/view/review-drafts` | The four identity parameters. | ProPR returns the drafts of the review that the caller writes on the pull request, in `drafts` in the order in which the caller wrote them. A draft holds `id`, `kind` (`comment`, `line`, `reply` or `status`), `state`, `text`, `threadKey`, `status`, `anchor`, `refusalCode` and `refusalMessage` of the last refusal, `createdAt` and `updatedAt`. `state` is `in_review`, `posting` while a request posts the draft, or `unconfirmed` when the provider did not confirm the write. ProPR returns the drafts only to the user who wrote them. |
| `POST /api/clients/{clientId}/pull-requests/view/review-drafts` | The four identity parameters and the body `{ "text": "..." }` for a general comment, with `threadKey` for a reply, or with `anchor` for a comment on lines. The body `{ "threadKey": "...", "status": "..." }` is a status change. For a comment that the chat prepared, the body also holds the id of its message as `chatMessageId`. The fields have the form of the comment endpoints, and a text holds at most 8,000 characters together with `anchor.quote`. | ProPR stores the draft and answers `201` with it. For a comment of the chat that is in a review, posted or discarded already or belongs to another pull request, ProPR answers `409` with `draft_unavailable`. ProPR checks the role of the caller, the thread and the lines, refuses them with the codes of the comment endpoints, and sends nothing to the provider. ProPR checks the personal token when the caller posts the draft. |
| `PUT /api/clients/{clientId}/pull-requests/view/review-drafts/{draftId}` | The four identity parameters and the body `{ "text": "..." }` or `{ "status": "..." }`. `{ "general": true }` makes a comment on lines a general comment. | ProPR changes the draft and answers `200` with it. A change that does not fit the kind of the draft, such as a `text` for a status change, answers `400`. A draft that does not exist, that a request posts now, or that another request changed at the same time, answers `409` with `draft_unavailable`. |
| `DELETE /api/clients/{clientId}/pull-requests/view/review-drafts/{draftId}` | The four identity parameters. | ProPR deletes the draft and answers `204`. A draft that a request posts now stays. |
| `DELETE /api/clients/{clientId}/pull-requests/view/review-drafts` | The four identity parameters. | ProPR deletes every draft of the review and answers `204`. A draft that a request posts now stays. |
| `POST /api/clients/{clientId}/pull-requests/view/review-drafts/{draftId}/post` | The four identity parameters. | ProPR posts one draft with the personal token of the caller and answers `200` as for a comment without a draft. The draft leaves the review. A refused draft stays in the review with the reason. ProPR also posts an `unconfirmed` draft, whose comment can exist at the provider already. When the pull request has a new revision, a comment on lines stays on its lines if they have the same text, and otherwise moves to the lines with the same text. If the diff of the new revision does not contain the text, or contains it only at several other places, ProPR answers `409` with `revision_changed`. |
| `POST /api/clients/{clientId}/pull-requests/view/review-drafts/submit` | The four identity parameters and the body `{ "draftIds": ["..."] }` with the ids of the drafts to post. | ProPR posts these drafts in the order of the review with the personal token of the caller and answers `200` with `results`, the remaining `drafts` and the `state` after a new read of the conversation. `state` is null when ProPR posted no draft or could not read the conversation. Each result holds the `draftId` and either `written`, as for a comment without a draft, or `refused` with the code and the message. The `threadKey` of a comment on lines is null on GitHub and Forgejo; the conversation holds it. A draft that the body does not list stays in the review. ProPR leaves out `unconfirmed` drafts, and it ends the submission when another request posts a draft of the review. After a refusal that concerns every draft, such as `token_refused` or `throttled`, ProPR posts no further draft. |
| `GET /api/pull-requests/view/reviews` | The four identity parameters, optional `clientId`, `page` (default 1) and `pageSize` (1–100, default 20). | ProPR returns the review jobs of the pull request in every client that the caller reads, newest first, each with its client, together with the totals over all these jobs. `costIsApproximate` is true when a breakdown entry is approximate, when priced and unpriced usage are merged, or when the usable breakdown entries of a job do not add up to the input and output tokens that the job recorded, because the cost then leaves out part of the spend of that job. The answer lists the newest 50 thread passes. `totalThreadPasses` and the thread pass cost cover all thread passes. `hasProtocol` on a review job is true when the job recorded a protocol or took over the results of files from an earlier job, whose protocol the job page shows. `hasProtocol` on a thread pass is true when the pass recorded a protocol. The memory records belong to `clientId`. ProPR reads the contributing records from the protocols of the newest 20 review jobs of that client; when the client has more review jobs of the pull request, `contributionsLimitedToNewestJobs` is 20, and otherwise it is null. For a platform administrator, each listed client that an elevation covers adds a content read to the elevation, and a `clientId` outside the readable clients answers `403` with the code `elevation_required`. |

## Client review history

All paths below start with `/api/clients/{clientId}/reviewing`. Reads remain available after SCM
connections or targets are removed. Missing or foreign jobs return 404.

| Operation | Input | Outcome |
|---|---|---|
| `GET /dashboard` | The caller requires current client access. | ProPR returns processing reviews and findings persisted in completed results over `[windowStart, windowEnd)`, the preceding 30 days. Disabling comment publication does not remove findings from the count. |
| `GET /history` | `page` defaults to 1; `pageSize` defaults to 25 and permits 1–100; optional `status` is a named job status. | ProPR returns `totalCount`, paging fields and metadata items, ordered by submission time and review ID descending. Invalid bounds/status return 400. |
| `GET /jobs/{jobId}/status` | The client must own the job. | ProPR returns job status and persisted result. |

## Completed-review usage export

`GET /api/clients/{clientId}/reviewing/completed-usage` requires `X-Tenant-Machine-Token` and current
tenant ownership of the client.

| Input or field | Contract |
|---|---|
| `after` | The optional sequence cursor is exclusive. |
| `limit` | The default and maximum are 100; valid values are 1–100. |
| `items` | Only completed reviews with finalized protocols and measured execution duration produce facts. Facts have immutable sequence and content. |
| `nextCursor` | The cursor is the last returned sequence; an empty page returns null. Persist each fact before advancing. Keep the supplied cursor on an empty page, and request another page after a non-empty page to confirm completion. |
| Replay | Replaying a cursor preserves existing facts and can include newly finalized facts. |
| `executionDurationMilliseconds` | The duration covers processing across attempts and excludes queue time. |
| `aiConnectionId` | The ID identifies the connection, not BYOK or platform billing mode. Resolve billing mode from the consuming service's approved configuration. |
| `estimatedCostUsd` | The nullable decimal amount has up to six fractional digits. Null means no reliable price, not zero cost. |
| `costIsApproximate` | The flag is true when a component is estimated or the priced total excludes an unpriced component. |

Facts also contain `sequence`, `jobId`, `clientId` and `completedAt`. The response contains no
machine token, provider secret or customer credit rate.

## Client management

All paths below start with `/api/clients`.

| Operation | Input | Outcome |
|---|---|---|
| `GET /` | The caller requires client access. | ProPR lists accessible clients. |
| `POST /` | Supply `displayName` and required `tenantId`. | ProPR creates a client and returns its ID. |

Creating a client requires tenant administration; creating one in the System tenant requires platform
administration. `GET /api/admin/tenants` lists available tenants. The seeded System tenant ID is
`11111111-1111-1111-1111-111111111111`.

The client configuration copy endpoints are below `/api/clients/{clientId}/configuration-copy`,
where `clientId` identifies the destination. Platform administrators can copy between eligible clients.
Tenant administrators can copy between clients in tenants they administer. Tenant administration
grants effective client-administrator access to the clients in that tenant.

| Method and path | Behavior |
| --- | --- |
| `GET /sources` | Lists the other clients the caller can copy from. |
| `GET /sources/{sourceClientId}` | Lists selectable SCM and AI connection identifiers and labels. |
| `POST /` | Copies the selected categories from `sourceClientId` in one operation. |

The POST requires `sourceClientId` and accepts `clientSettings`, `scmConnections`, `aiConnections`, `budgetSettings`,
`proCursorSettings`, `codeInsightsSettings`, and `aiDefinitions` as booleans. A selected connection category requires
at least one identifier in `scmConnectionIds` or `aiConnectionIds`. A successful copy returns
`204 No Content`. Client settings replace the destination review pass list, including removing passes
absent from the source. Existing logical model names and AI purpose routes take precedence over
copied routing. Connection and ProCursor source collisions return `409 Conflict`, as do incompatible
custom Code Insights tags, review passes without a matching AI model, and ProCursor sources without
a matching SCM scope. Copied connections start inactive with no credentials. Configure any custom
AI HTTP headers or query parameters on the destination.

`aiDefinitions` adds the newest version of each instruction, skill and agent of the source client and needs the
capability `ai-chat`. A name that the destination already has for the same kind returns `409 Conflict`. An agent keeps
its preferred model when the copy includes the connection of the model, or when a connection of the tenant of both
clients provides it. Between clients of one tenant, the destination also takes over which skills and agents of the tenant
are switched off.

## SCM provider connections

All paths below start with `/api/clients/{clientId}/provider-connections`.
Provider and authentication fields depend on the [support matrix](../platforms/index.md#support-matrix).
Secrets are write-only.

`GET /api/clients/{clientId}/provider-families` returns the activation of every provider family of the
installation, with `providerFamily` and `isEnabled`, to a caller with client access and to a tenant machine caller
that owns the client. ProPR refuses a new connection of a disabled provider family with 409, so a service that
creates connections for a client offers only the enabled families.

| Operation | Input | Outcome |
|---|---|---|
| `POST /` | Supply `providerFamily`, `authenticationKind`, `hostBaseUrl`, display name, secret and mode-specific identifiers. | ProPR stores a protected provider connection. Creation does not verify provider access. |
| `PATCH /{connectionId}` | Supply changed connection fields. | ProPR updates the owned connection. See the platform page for credential replacement requirements. |
| `POST /{connectionId}/scopes` | Supply `scopeType`, `externalScopeId`, `scopePath`, `displayName` and `isEnabled`. | ProPR saves the provider scope. Azure DevOps uses an organization or collection URL. |
| `POST /{connectionId}/verify` | Azure DevOps requires an enabled organization scope. | ProPR verifies provider access with the stored credentials of this connection, also while the connection is inactive. The check is separate from caller authorization. |
| `GET /{connectionId}/reviewer-identities/resolve` | Supply `search`. | ProPR resolves provider users. |
| `PUT /{connectionId}/reviewer-identity` | Supply `externalUserId`, `login`, `displayName` and `isBot`. | ProPR saves the reviewer identity. |

## AI connection profiles

All paths below start with `/api/clients/{clientId}/ai-connections`.
[AI credentials](../ai/credentials.md) describes provider-specific configuration.

| Operation | Input | Outcome |
|---|---|---|
| `GET /` | The caller requires client access. | ProPR lists profile metadata, including creation correlation identifiers, without secrets. Use this read to recover an interrupted creation response. |
| `GET /permitted-providers` | The caller requires client access. | ProPR returns installed family keys, tenant permissions, authentication modes, credential fields and protocol modes. |
| `POST /probe` | Supply `providerKind`, `baseUrl` and `auth`. | ProPR probes the unsaved candidate. |
| `POST /discover-models` | Supply the candidate provider, URL and authentication. | ProPR discovers available models. A failed discovery answers 200 with `discoveryStatus` `failed`, `failureCategory` and `httpStatus`, also when the call got no answer. `catalogModels` holds up to 200 catalog models of the family that the provider did not list, with `source` `knownCatalog`, also when the discovery failed. Listed and catalog embedding models carry filled-in [embedding values](../ai/models-and-catalog.md#values-of-an-embedding-model). |
| `POST /` | Supply `displayName` (at most 200 characters), `providerKind`, `baseUrl`, `auth`, and non-empty `configuredModels` and `purposeBindings`. | ProPR creates a profile with model IDs; missing required fields return 400. |
| `POST /{connectionId}/verify` | The connection must belong to the client. | ProPR stores the verification result. |
| `POST /{connectionId}/check-models` | Supply `models`: one to three `{ configuredModelId, operation }` entries of this profile, `operation` being `chat` or `embedding`. | ProPR calls each model once with the stored credential: a chat model for at most 16 output tokens, an embedding model with one short text whose vector length must equal the configured dimensions. Each result states `passed`, and on failure `reason` (`unreachable`, `credentials`, `modelUnavailable`, `rejected`, `rateLimited`, `providerError`, `dimensions` or `unknown`), `httpStatus`, `summary` and `actionHint`. An embedding result contains `returnedDimensions`, the length of the returned vector, also when it passed. Nothing is stored. The calls cost a few tokens, so ask the owner of the credential first. |
| `POST /{connectionId}/verify-update` | Supply candidate profile edits. | ProPR verifies the candidate before replacement; concurrent configuration conflicts require readback and retry. |
| `POST /{connectionId}/activate` | The profile requires successful verification since its last configuration change. | ProPR activates the profile; an unverified profile returns 400. |
| `POST /select-purposes` | Supply `default`, `high` and `embedding`, each with `connectionId` and `configuredModelId`, and optionally a `reasoningLevel` for `default` and `high`. | ProPR selects verified client-owned models, stores the levels on the bindings and rejects conflicting logical or managed bindings. A level that the model does not list, a level for `embedding` and an embedding model configured for another width than 1536 dimensions return 400. |

Optional `creationRequestId` is a non-empty UUID for interrupted-creation readback. Create and list
responses retain this immutable client-scoped identifier. Concurrent or later duplicate creation
returns 409 without updating the existing profile or replaying 201. Retrieve the profile list to recover
an uncertain result. The identifier is not a credential or TTL-based idempotency ledger; physical
profile deletion permits later reuse. Omitted correlation remains null.

Every profile carries `configurationRevision`, which starts at 1. ProPR advances it when an update
changes the provider, base URL, authentication mode, credential, default headers, default query
parameters or provider settings. A rename, a model change and a credential the provider family renews
on its own keep the revision.

### Purpose bindings

| Field | Contract |
|---|---|
| `purpose` | Each [AI purpose](../ai/purposes.md#ai-purposes) can occur once. |
| `remoteModelId` or `configuredModelId` | The binding selects a configured model on this profile. |
| `protocolMode`, `isEnabled` | Defaults are `Auto` and true. Embedding purposes require an embedding-capable model and `Auto` or `Embeddings`; other purposes require chat capability. |

Logical-model selection takes precedence over profile bindings.

Client model selection saves verified purpose bindings atomically and preserves them across restarts.
Explicit logical-purpose mappings take precedence. A conflicting selection returns 409 and preserves the
saved bindings. See [client model selection](../ai/credentials.md#client-model-selection).

### Per-model inputs

| Field | Contract |
|---|---|
| `remoteModelId` | The ID is required and case-insensitively unique within the request. |
| `displayName` | The name defaults to the remote ID. |
| `operationKinds` | Values are `chat`, `embedding`, or both. If omitted, embedding metadata or an ID containing `embedding` selects embedding; otherwise ProPR selects chat. |
| `supportedProtocolModes` | Use installed family declarations from `permitted-providers`. Omission infers compatible modes; incompatible explicit modes are rejected. |
| `tokenizerName`, `maxInputTokens`, `embeddingDimensions` | An embedding model can omit them, and ProPR fills in each missing value as described under [values of an embedding model](../ai/models-and-catalog.md#values-of-an-embedding-model). A stated tokenizer must be `cl100k_base`, `o200k_base`, `o200k_harmony`, `r50k_base`, `p50k_base` or `p50k_edit`; another returns 400 on `configuredModels[i].tokenizerName`. A stated input limit must be positive and a stated width from 64 through 4096. |
| `supportsStructuredOutput`, `supportsToolUse` | Both flags default to false. |
| `reasoningLevels` | The levels a chat model accepts, by the provider's names, for example `none`, `low` or `max`. ProPR trims and lowercases each name and sorts the shared names from the lowest to the highest effort. A name has 1 to 32 characters, lowercase letters, digits, hyphens and underscores; another returns 400 on `configuredModels[i].reasoningLevels`. An empty list means that the model accepts no level. Omitted, the stored levels of a saved model stay, and a new model gets the levels of the catalog and the provider family - see [reasoning levels of a model](../ai/models-and-catalog.md#reasoning-levels-of-a-model). |
| `reasoningLevelsSource` | Values are `provider`, `catalog`, `addIn` and `operator`. A stated list without a source counts as `operator`. |
| `detectReasoningLevels` | With true, ProPR replaces the stated and stored levels with the detected ones. |
| `defaultReasoningLevel` | The level ProPR sends to the model for a call that no other place chooses a level for, or null for the provider's default. It has to be one of the model's levels; another returns 400 on `configuredModels[i].defaultReasoningLevel` - see [reasoning level](../ai/purposes.md#reasoning-level). |
| `maxContextTokens` | ProPR uses the context window for budgeting. |
| `inputCostPer1MUsd`, `outputCostPer1MUsd`, `cachedInputCostPer1MUsd` | ProPR uses these prices for spend reporting. |
| `id`, `source`, `lastSeenAt` | Round-trip discovery metadata; hand-written models can omit it. Source values are `discovered`, `manual` and `knownCatalog`. |

### Logical models and purposes

A logical-model name selects one model on one connection. A purpose selects a logical-model name.

| Operation | Outcome |
|---|---|
| `GET /api/clients/{clientId}/logical-models` | ProPR returns client overrides and inherited tenant names not overridden by them. |
| `POST /api/clients/{clientId}/logical-models/overrides` | ProPR defines a client-owned name. |
| `PUT /api/clients/{clientId}/logical-models/purposes/{purpose}` | ProPR assigns a purpose to a name. |
| `GET /api/tenants/{tenantId}/logical-models` | ProPR returns the tenant catalog. |

The System tenant rejects tenant-catalog writes; its clients use overrides. Model catalog and pricing
overrides use `/api/tenants/{tenantId}/model-catalog/`; see [models and the catalog](../ai/models-and-catalog.md).

### Scripted setup

Create the profile, verify it, activate it, then define logical models and assign purposes.
Unmapped purposes cannot perform their workload.

| Input | Contract |
|---|---|
| `auth.mode` | Use the family-declared authentication key returned by `permitted-providers`. |
| `auth.apiKey` or `auth.fields` | Supply the single-string key or declared named credential fields. ProPR rejects missing required fields and undeclared names. Modes without credential fields can use host identity. |
| `defaultQueryParams` | Supply provider settings such as Bedrock `region` or Vertex AI `project`; see [provider setup notes](../ai/credentials.md#provider-specific-setup-notes). |
| `defaultHeaders` | Supply headers required by a gateway and probe the configuration. |
| Logical-model `capability` | Use `chat` or `embedding`. |
| Logical-model `reasoningLevel` | Use one of the levels of the referenced model, or null to leave it to the model's default level - see [reasoning level](../ai/purposes.md#reasoning-level). |
| Purpose `reasoningLevel` | `PUT .../logical-models/purposes/{purpose}` takes an optional `reasoningLevel` next to `logicalModelName`; a level the model behind the logical model does not list returns 400. |
| Client `baselineReasoningLevel` | `PATCH /api/clients/{clientId}` sets the level of the baseline review pass; an empty string clears it. A review pass entry takes an optional `reasoningLevel`. |

## Chat settings

The [chat](../concepts/chat.md) page describes the chat policy, the chat models, the chat scope and the codes of the
availability. Every operation answers `401` without credentials, `403` when the caller lacks the role, and `503` when
the installation runs without a database. A tenant machine credential has no access to these operations.

The changes of the chat settings need the capability `ai-chat`; see [editions and licensed features](editions.md).
Without it, `PUT .../chat/settings`, `PUT .../chat-use` and a `PATCH /api/admin/tenants/{tenantId}` that sets
`chatPolicy` or `chatRetentionDays` answer `409` with `error` set to `premium_feature_unavailable`, `feature` set to
`ai-chat`, `message` and `reason`, as every unavailable capability does. ProPR checks the capability after the role of
the caller and before it checks the content of the body, and a refused patch changes no field of the tenant. Without
the capability, `GET .../chat/availability` answers with the code `chat_unlicensed` and the message of the capability
before ProPR checks the other conditions. `GET .../chat/settings` and `GET /api/admin/tenants/{tenantId}` need no
capability, and a patch without chat fields needs no `ai-chat`.

| Operation | Role | Outcome |
|---|---|---|
| `GET /api/clients/{clientId}/chat/availability` | Client viewer | ProPR answers `available` and, when the chat is not available, the `code` and the `message` of the first failed condition. An available answer lists the chat `models` that the caller can choose, the default model first, each with `id`, `name`, `providerFamily`, `isDefault`, `connectionId` and `connectionName`, and `scope` with the number of `scmScopes`, `repositories` and `proCursorSources`. `definitions` holds the `instructions`, `skills` and `agents` that apply in the client, each with `id`, `owner` and `name`. An instruction has the paths of its `repositories`, a skill its `description`, and an agent its `description`, `configuredModelId`, `reasoningLevel` and `skillIds`, which is null when the agent offers every skill. The three lists are empty for a caller who fails one of the checks up to `chat_role`. Every answer contains `maxMessageCharacters` and `retentionDays`. An unknown client answers `404`. |
| `GET /api/clients/{clientId}/chat/settings` | Client administrator | ProPR answers `chatAllowed`, `tenantPolicy`, `installationDefaultAllowsChat`, `retentionDays`, the candidate `models`, the stored `scope`, the `scopeCandidates` with the repositories that the pull request list covers in each scope, `proCursorAvailable` and the enabled `proCursorSources`. Each model carries `selectable`, `reason`, `selected`, `isDefault`, `reasoningLevel`, the `reasoningLevels` of the model and `contextTokens`, the input tokens that a chat turn can send to it. While the tenant forbids chat, `models` is empty and `scope` is null. |
| `PUT /api/clients/{clientId}/chat/settings` | Client administrator | The body holds `models` and `scope`, and ProPR replaces the chat models and the chat scope of the client together and answers with the settings of `GET`. While the tenant forbids chat, ProPR answers `403` with the code `chat_disabled`. |
| `PUT /api/tenants/{tenantId}/ai-connections/{connectionId}/chat-use` | Tenant administrator | The body `{ "allowed": true }` allows chat on a connection of the tenant, and `false` forbids it. ProPR answers with `connectionId` and `allowed`, `400` without `allowed`, and `404` for a connection that does not belong to the tenant. |

A chat model in `models` is `{ "configuredModelId": "...", "isDefault": true, "reasoningLevel": null }`. An empty list
removes every chat model. A list with models needs exactly one default model. `scope` takes `scmScopeMode` (`all` or
`selected`), `scmScopes`, `proCursorSourceMode` (`all`, `selected` or `none`) and `proCursorSourceIds`. Both modes are
required. An entry of `scmScopes` is `{ "scopeId": "...", "repositories": [] }`. A repository of an organization scope
is `{ "providerScopePath": "...", "providerProjectKey": "...", "repositoryId": "..." }`, with the values of an entry of
`scopeCandidates`. ProPR answers `400` with `error` for a missing mode, for an empty entry in `models`, for a model that
cannot be a chat model, for a reasoning level that the model does not list, for a list in a mode other than `selected`,
for a scope, a repository or a ProCursor source that is not a candidate, and for a body that it cannot read. The
`error` of an unreadable body lists the fields to correct.

```bash
curl -k -X PUT "https://localhost:5443/api/clients/<client-id>/chat/settings" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"models": [{"configuredModelId": "<model-id>", "isDefault": true}],
       "scope": {"scmScopeMode": "all", "scmScopes": [], "proCursorSourceMode": "all", "proCursorSourceIds": []}}'
```

`PATCH /api/admin/tenants/{tenantId}` takes `chatPolicy` (`installationDefault`, `allowed` or `forbidden`) and
`chatRetentionDays` (1 to 365, or `0` for the installation value). The tenant answer contains both fields with
`installationDefaultAllowsChat` and `installationChatRetentionDays`. ProPR answers `400` for a value outside these
ranges and `409` for the System tenant.

ProPR records the changes in the audit history of the tenant as `client.chat_settings.updated`,
`ai.connection.chat_use_updated`, `tenant.chat_policy.updated` and `tenant.chat_retention.updated`.

## Instructions, skills and agents

The page [instructions, skills and agents](../concepts/chat-definitions.md) describes the three kinds, their owners and
their rules. The operations for the definitions of a client are below `/api/clients/{clientId}/ai-definitions` and need
the role client administrator. The same operations for the definitions of a tenant are below
`/api/tenants/{tenantId}/ai-definitions` and need the role tenant administrator. An operation answers `401` without
credentials, `403` without the role, `404` for an unknown tenant, client or definition, and `503` when the installation
runs without a database. A tenant machine credential has no access to these operations.

Every write needs the capability `ai-chat`, and `POST` and `PUT` of an agent need `ai-tasks` in addition. ProPR answers
`409` with `error` set to `premium_feature_unavailable` and `feature` set to the missing capability. ProPR checks
`ai-chat` before the body, and `ai-tasks` after it knows the kind of the definition and before it checks the content.

| Operation | Outcome |
|---|---|
| `GET .../ai-definitions` | ProPR answers `definitions` ordered by kind. Each entry has `id`, `owner` (`tenant`, `client` or `builtIn` for a skill that ProPR ships), `kind` (`instruction`, `skill` or `agent`), `name`, `description`, `enabled`, `available`, `version`, `estimatedTokens`, `fileCount`, `updatedAt` and `updatedByUserId`. The list of a client contains the definitions of its tenant, and `available` is `false` for a skill or an agent of the tenant and for a skill of ProPR that is switched off for the client. `updatedAt` is null for a skill of ProPR. |
| `POST .../ai-definitions` | The body holds `kind`, `content` and optionally `enabled`. ProPR stores the definition as the last of its kind and answers with `definition` and `content`. |
| `GET .../ai-definitions/{definitionId}` | ProPR answers with `definition` and the `content` of the newest version. |
| `PUT .../ai-definitions/{definitionId}` | The body holds `version`, `content` and optionally `enabled`, where `version` is the version that the caller read. Without `enabled`, the stored value stays. A changed content becomes a new version. When a newer version exists, ProPR answers `409` with the code `definition_changed`. For a definition of the tenant, a client administrator gets `403`, and for a skill of ProPR, every caller gets `403`. |
| `DELETE .../ai-definitions/{definitionId}` | ProPR deletes the definition with its versions and answers `204`. It answers `403` as for `PUT`. |
| `GET .../ai-definitions/{definitionId}/versions` | ProPR answers `versions`, the newest first, each with `version`, `name`, `estimatedTokens`, `savedAt`, `savedByUserId` and `savedByName`. A skill of ProPR has no stored versions, so ProPR answers `404`. |
| `GET .../ai-definitions/{definitionId}/versions/{version}` | ProPR answers with the content of the version, and with `404` for a skill of ProPR. |
| `PUT .../ai-definitions/order` | The body holds `kind` and `definitionIds` with every definition of the kind that the tenant or the client owns. ProPR answers `409` with the code `definition_changed` for any other list. |
| `PUT /api/clients/{clientId}/ai-definitions/{definitionId}/availability` | The body `{ "available": false }` switches a skill or an agent of the tenant or a skill of ProPR off for the client, and `true` switches it on. ProPR answers `400` for an instruction and for a definition of the client. |

`content` holds `name`, `description`, `text`, `repositories` with entries as in `scope` of the
[chat settings](#chat-settings), `files` with `path` and `text`, and `agent`. The settings in `agent` are `toolGroups`
(`pullRequests`, `repositories`, `proCursor`, `comments`), `skillMode` (`all` or `selected`), `skillIds`, `configuredModelId` and
`reasoningLevel`. ProPR answers `400` with `error` for a content that breaks a rule, and with the code
`definition_name_taken` for a name that another definition of the same kind and owner has.

```bash
curl -k -X POST "https://localhost:5443/api/clients/<client-id>/ai-definitions" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"kind": "agent",
       "content": {"name": "Reader", "text": "Explain changes to new team members.",
                   "agent": {"toolGroups": ["pullRequests", "repositories"], "skillMode": "all"}}}'
```

ProPR records the changes in the audit history of the tenant as `ai.definition.created`, `ai.definition.updated`,
`ai.definition.deleted`, `ai.definition.order_updated` and `ai.definition.availability_updated`.

## Chat conversations

The [chat](../concepts/chat.md#conversations) page describes the kinds of conversation, the owner and the retention.
Every operation needs the role client user or client administrator through a membership of the caller in the client.
An operation answers `401` without credentials, `403` without a role in the client, `404` for an unknown client, and
`503` with `error` when the installation runs without a database. A tenant machine credential has no access to these
operations.

ProPR checks a request in this order and answers `403` with `error` and `code` for the first check that fails:
`chat_unlicensed` without the capability `ai-chat`, `chat_disabled` when the tenant forbids chat,
`membership_required` without a membership of the caller, and `chat_role` for a client viewer. A platform
administrator passes these checks through an own membership like every other caller, and an elevation changes none of
them. ProPR then checks the body or the query and answers `400` with `error` for an invalid one. A request for the
conversation of another user answers `404` with the code `conversation_not_found`, and a request for a turn that the
conversation does not hold answers `404` with the code `turn_not_found`.

| Operation | Outcome |
|---|---|
| `GET /api/clients/{clientId}/chat/definitions/{definitionId}` | ProPR answers with `definition` and `content` of an instruction, a skill or an agent that applies in the client, as described under [instructions, skills and agents](#instructions-skills-and-agents). For any other definition, ProPR answers `404`. |
| `GET /api/clients/{clientId}/chat/conversations` | ProPR answers the conversations of the caller in the client, the newest last message first. `kind` (`general` or `pullRequest`) filters by kind, and `provider`, `host`, `repository` and `number` together filter by the pull request of a PR chat. A page holds `limit` conversations, from 1 to 100 and 50 by default. For the next page, `before` takes the `lastMessageAt` and `beforeId` the `id` of the last conversation of the page, so the next page also continues among conversations whose last messages have the same time. Without `beforeId`, the page starts with the conversations whose last message lies before `before`. `running=true` lists only the conversations with a queued or running turn, and `running=false` only those without one. |
| `POST /api/clients/{clientId}/chat/conversations` | The body `{ "kind": "general" }` creates a general chat, and `{ "kind": "pullRequest", "pullRequest": { "provider": "forgejo", "host": "...", "repository": "...", "number": 1 } }` creates a PR chat. ProPR answers `201` with the new conversation and its address in the `Location` header. Without a usable chat model, ProPR answers `409` with `no_chat_model`, with an empty chat scope `409` with `scope_empty`, and for a pull request that the pull request list does not list in a repository of the chat scope `409` with `pull_request_not_in_scope`. |
| `GET /api/clients/{clientId}/chat/conversations/{conversationId}` | ProPR answers `conversation` and its `messages` in their order. A message holds `role`, `status`, `text`, the `viewContext`, the `agent` and the `skill` of a message of the user, the `toolName`, `toolSummary`, `toolOutcome` (`ok`, `refused` or `failed`), `toolDurationMs` and `toolCharacters` of a tool step, and the `usage` of an answer of the model. A tool step that [prepared a comment](../concepts/chat.md#prepared-comments) also holds `comment` with the pull request, the `repositoryPath`, the `kind`, the `text`, the `anchor` or the `threadKey` with the beginning of the thread as `threadText`, the `status` and the `state` (`open`, `inReview`, `posted` or `discarded`). The arguments of the tool calls and the results of the tools are not part of the answer. |
| `PATCH /api/clients/{clientId}/chat/conversations/{conversationId}` | The body `{ "title": "..." }` holds 1 to 200 characters and at most 1,024 UTF-16 code units. ProPR replaces each run of white space with one space and answers with the conversation. |
| `DELETE /api/clients/{clientId}/chat/conversations/{conversationId}` | ProPR deletes the conversation with its messages and answers `204`. During a turn, ProPR deletes the turn as well, and the turn ends without an answer. |
| `DELETE /api/clients/{clientId}/chat/conversations/{conversationId}/comments/{messageId}` | ProPR marks the comment that the chat prepared in this message as discarded and answers `{ "state": "discarded" }`. A comment that is in the review or posted already stays as it is, and the answer holds its state `inReview` or `posted`. Without such a comment in a conversation of the caller, ProPR answers `404` with `conversation_not_found`. |
| `POST /api/clients/{clientId}/chat/conversations/{conversationId}/messages` | The body `{ "text": "...", "modelId": "...", "viewContext": { "tab": "changes", "path": "src/app.ts", "startLine": 3, "endLine": 9 } }` sends a message and starts a turn. ProPR stores the message, queues the turn and answers `202` with `turnId`, `userMessageId` and `eventsUrl` before the model answers. `eventsUrl` holds the path of the event stream of the turn, such as `/clients/<client-id>/chat/conversations/<conversation-id>/turns/<turn-id>/events`. A client appends it to the base address of the API, such as `https://localhost:5443/api`. Without `modelId`, the default chat model of the client answers. The optional `agentId` and `skillId` select an agent and a skill for this message. |
| `GET /api/clients/{clientId}/chat/conversations/{conversationId}/turns/{turnId}/events` | ProPR answers `200` with the events of the turn as server-sent events (`text/event-stream`), first the stored events after the number in the header `Last-Event-ID` or, without the header, after the query parameter `after`, then each new event. The answer ends after the final event. A client with an `EventSource` closes it after the final event. When the turn has ended and the client already received its final event, ProPR answers `204`, and a browser stops reconnecting. With `Accept: application/json` and without `text/event-stream`, ProPR answers the stored events after that number as `{ "events": [...], "ended": true }` at once, where `ended` is `false` while the turn is queued or running. ProPR answers `400` when `after` or `Last-Event-ID` is not a whole number of 0 or more. |
| `POST /api/clients/{clientId}/chat/conversations/{conversationId}/stop` | ProPR stops the queued or running turn of the conversation and answers `202` with `turnId`. Without a queued or running turn, ProPR answers `204`. |

A conversation holds `id`, `kind`, `pullRequest` with `provider`, `hostBaseUrl`, `repositoryId` and `number` for a PR
chat, `title`, `createdAt`, `lastMessageAt`, `messageCount`, `inputTokens`, `outputTokens`, `estimatedCostUsd`,
`lastModel` and `lastAgentId`, which is null when the last message has no agent, and `runningTurn` with `id`, `status` (`queued` or `running`), `createdAt`, `startedAt` and
`lastEventSequence` while the conversation has a queued or running turn, otherwise null. `title` is null until the
first message of the user or a rename. `pullRequest.host` and `pullRequest.repository` take the `hostBaseUrl` and the
`repositoryId` of an entry of the [pull request list](#pull-request-list). ProPR answers `400` without `kind`, for a PR chat without a complete pull
request or with a host that is not an absolute address, for a general chat with a pull request, for a title outside 1
to 200 characters or longer than 1,024 UTF-16 code units, for a `limit` outside 1 to 100, for an incomplete filter by
pull request, for `beforeId` without `before`, and for a body or a query that it cannot read.

A message holds `text` with 1 to 16,000 characters, of which at least one is no white space. `viewContext` is
optional or null, and holds `tab` with 1 to 32 characters and an optional `path` with 1 to 1,024 characters without
control characters. `startLine` and `endLine` start at 1, need `path`, and `endLine` lies at or after `startLine`. ProPR answers an
invalid message, and a body that it cannot read, with `400` and the code `message_invalid`. The checks of the message
then answer `409` with these codes:

| Code | Condition |
|---|---|
| `no_chat_model`, `scope_empty` | A condition of the [availability](../concepts/chat.md#availability-of-the-chat) of the chat fails. |
| `model_not_allowed` | `modelId` names a model that the availability does not list. |
| `agent_not_available`, `skill_not_available` | `agentId` or `skillId` names a definition that the availability does not list, or the selected agent does not offer the skill. |
| `budget_exhausted` | The client or the tenant reached its monthly hard cap. |
| `turn_running` | The conversation has a queued or running turn. |
| `conversation_full` | The conversation holds the most text that a conversation can hold. |
| `execution_refused` | The [execution authority](../concepts/chat.md#execution-authority) of the installation refused the turn. `error` holds the text of the authority. |

When the execution authority holds the turn, ProPR answers `503` with the code `admission_held` and the header
`Retry-After`, which holds the seconds until the caller sends the message again.

A turn that ends without an answer of the model stores a failed answer with the code of the failure, as described under
[execution of turns](../concepts/chat.md#execution-of-turns). A stopped turn stores a stopped answer without a failure
code, as described under [stop of a turn](../concepts/chat.md#stop-of-a-turn). A deleted conversation keeps no answer.

An event of the stream consists of the line `id:` with the number of the event in the turn, the line `event:` with the
type and the line `data:` with the data as a JSON object, followed by an empty line. A browser sends the last `id` that
it received as `Last-Event-ID` when it reconnects. The stream sends the comment line `: keep-alive` after 15 seconds
without an event. In the JSON form, an event holds `sequence`, `type`, `data` and `createdAt`. The stream of a turn
holds these events:

| Event | Data | Meaning |
|---|---|---|
| `turn.queued` | `turnId`, `conversationId`, `userMessageId`, `model` with `id` and `name` | ProPR stored the message and queued the turn. |
| `turn.started` | `startedAt` | A worker started the turn. |
| `turn.resumed` | `discardedMessageId`, `resumeCount` | A worker started the turn again after the loss of an instance. A client removes the text and the tool calls of the message `discardedMessageId`. The field is null when no earlier start reached the model call. |
| `text.delta` | `messageId`, `text` | The model wrote the next part of the message `messageId`, at most 4,000 characters. The text before a tool call and the answer belong to different messages. |
| `tool.started` | `messageId`, `callId`, `tool`, `summary` | A tool call of the message `messageId` started. `callId` is the identifier of the tool message that the conversation holds after the step. |
| `tool.completed` | `messageId`, `callId`, `tool`, `outcome`, `summary`, `durationMs`, `characters` | The tool call ended. `outcome` is `ok`, `refused` or `failed`, and `characters` is the length of the result. |
| `notice` | `code`, `message` | ProPR reports a condition that does not end the turn. With `context_cut`, ProPR left out older tool results or messages, because the conversation exceeds the context of the model. With `budget_soft_cap`, the spend of the month reached a soft cap of the client or the tenant. |
| `usage` | `inputTokens`, `outputTokens`, `cachedInputTokens`, `reasoningTokens`, `costUsd`, `costIsApproximate` | A model call ended. The tokens and the cost are the totals of the turn. `costIsApproximate` is `true` when a model call of the turn had no price, reported no tokens, or was a streamed answer that ended before the provider reported its tokens, so that ProPR estimated them. |
| `turn.completed` | `messageId`, `limit`, `usage` | The turn ended with the answer `messageId`. `limit` is `output` when the answer reached 32,000 characters, `tool_calls`, `model_calls` or `input_tokens` when the turn reached this [limit](../concepts/chat.md#limits-of-a-turn) and the model answered without further tools, otherwise null. |
| `turn.stopped` | `messageId`, `reason` | The user stopped the turn (`user`), or the turn reached its longest duration (`time`). The message `messageId` holds the text that the model wrote before the stop. |
| `turn.failed` | `code`, `message` | The turn ended without an answer, with a code such as `model_unavailable`. A client removes the text that the turn wrote, because the stored answer of a failed turn holds no text. The tokens of the failed model call count towards the usage of the client, and the turn sends no event `usage` for it. |

For a turn whose events the purge of the chat deleted after the end of the turn, the stream holds one final event with
the number of the deleted final event. In this event, `turn.completed` holds `usage` null and `turn.failed` holds the
standard message of its code.

```bash
curl -k -X POST "https://localhost:5443/api/clients/<client-id>/chat/conversations" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"kind": "pullRequest",
       "pullRequest": {"provider": "forgejo", "host": "https://forgejo.example.com", "repository": "<repository-id>", "number": 1}}'

curl -k -X POST "https://localhost:5443/api/clients/<client-id>/chat/conversations/<conversation-id>/messages" \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{"text": "Which files does this pull request change?"}'

curl -k -N "https://localhost:5443/api/clients/<client-id>/chat/conversations/<conversation-id>/turns/<turn-id>/events" \
  -H "Accept: text/event-stream" \
  -H "X-User-Pat: <token>"
```

## Guided discovery endpoints

Guided configuration uses `/admin/clients/{clientId}/connections/{connectionId}/discovery`.
Every request requires an explicit `purpose`: `crawl`, `webhook`, `mention` or `procursor`.
Crawl discovery requires `ClientViewer` and the `crawl-configs` capability. Mention discovery requires
`ClientAdmin`, the `mention-answering` capability and native mention capabilities. Webhook and
ProCursor discovery require `ClientViewer`. These read permissions do not grant configuration writes.

Read `descriptor` for the native scope label, optional project stage, source kinds and supported
operations. Read `scopes`, then `projects` when the descriptor declares a project stage.
`sources` returns native repository identifiers, canonical references and persistent coordinates.
`selection` resolves persistent coordinates even when a repository listing is empty. Use
`filters` for crawl and webhook repository choices, and `branches` when supported.

```bash
curl -k "https://localhost:5443/api/admin/clients/<client-id>/connections/<connection-id>/discovery/descriptor?purpose=webhook" \
  -H "Authorization: Bearer <accessToken>"

curl -k "https://localhost:5443/api/admin/clients/<client-id>/connections/<connection-id>/discovery/scopes?purpose=webhook" \
  -H "Authorization: Bearer <accessToken>"

curl -k "https://localhost:5443/api/admin/clients/<client-id>/connections/<connection-id>/discovery/sources?purpose=webhook&scopeKey=<scope-key>&projectId=<project-id>&sourceKind=repository" \
  -H "Authorization: Bearer <accessToken>"
```

Unknown or missing purposes return HTTP 400. Empty lists return HTTP 200. Unsupported native
operations return HTTP 501. Unavailable resources return HTTP 404; invalid connection selections
or native discovery failures return HTTP 400 with sanitized guidance. Entitlement refusals return
HTTP 409. A supplied connection must belong to the client and be active before native discovery runs.

Guided creates include `connectionId` and `scopeKey`. The server validates supplied provider and
scope coordinates against the native selection. Manual configuration APIs require an explicit
provider. Saved legacy configurations remain readable, and unrelated patches do not replace filters.
Source discovery rejects scopes unavailable through the selected connection before repository queries.
Saved native project names and ID casing resolve through native project metadata; patches retain
stored coordinates. Repository-filter replacement preserves unchanged legacy targets with null
canonical references. Retained mention repositories preserve omitted source metadata and claim times;
explicit conflicting source coordinates are refused.
Native project IDs take precedence over name fallback. Guided mention patches refuse changed
canonical/provider coordinates for retained repository IDs even when they match live discovery.

## ProCursor source management

Create a guided ProCursor source:

```bash
curl -k -X POST https://localhost:5443/api/admin/clients/<client-id>/procursor/sources \
  -H "Authorization: Bearer <accessToken>" \
  -H "Content-Type: application/json" \
  -d '{
    "displayName": "Platform Docs",
    "sourceKind": "repository",
    "connectionId": "<connection-id>",
    "scopeKey": "<scope-key>",
    "organizationScopeId": "<scope-id>",
    "providerProjectKey": "my-project",
    "canonicalSourceRef": {
      "provider": "azureDevOps",
      "value": "repo-1"
    },
    "sourceDisplayName": "platform-docs",
    "defaultBranch": "main",
    "rootPath": "/docs",
    "symbolMode": "auto",
    "trackedBranches": [
      {
        "branchName": "main",
        "refreshTriggerMode": "branchUpdate",
        "miniIndexEnabled": true
      }
    ]
  }'
```

`sourceKind` must be declared by the selected connection descriptor. Knowledge-source creation requires
its knowledge-source capability. Azure DevOps supports `repository` and `adoWiki`; other native adapters
do not register knowledge-source materializers. `refreshTriggerMode` is `manual` or `branchUpdate`.

While the installation runs [without ProCursor](../operate/deploy.md#running-without-procursor), the
endpoints below `/api/admin/clients/{clientId}/procursor` answer a caller with the required role on the
client with `404` and `procursor_not_configured` in `code`. This covers the knowledge sources, the
ProCursor token usage and the rebuild of its rollups. When ProCursor is configured and ProPR cannot
reach the service, the knowledge source endpoints answer `503`.

## Crawl configurations

Crawl configurations require the `crawl-configs` capability; see [editions](editions.md). Resolve
repository filters, then create one:

```bash
curl -k "https://localhost:5443/api/admin/clients/<client-id>/connections/<connection-id>/discovery/filters?purpose=crawl&scopeKey=<scope-key>&projectId=my-project" \
  -H "Authorization: Bearer <accessToken>"

curl -k -X POST https://localhost:5443/api/admin/crawl-configurations \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <accessToken>" \
  -d '{
    "clientId": "<client-id>",
    "connectionId": "<connection-id>",
    "scopeKey": "<scope-key>",
    "organizationScopeId": "<scope-id>",
    "providerProjectKey": "my-project",
    "crawlIntervalSeconds": 60,
    "reviewTemperature": 0.2,
    "repoFilters": [
      {
        "displayName": "platform-docs",
        "canonicalSourceRef": {
          "provider": "azureDevOps",
          "value": "repo-1"
        },
        "targetBranchPatterns": ["main"]
      }
    ],
    "proCursorSourceScopeMode": "selectedSources",
    "proCursorSourceIds": ["<source-id>"]
  }'
```

`clientId` is required. When `selectedSources` is used the chosen source IDs are snapshotted onto
queued review jobs. `reviewTemperature` is optional; what it does and what it accepts is under
[what you can tune](../concepts/reviews.md#what-you-can-tune).

## Webhook configurations

Webhook configurations are managed per client and can coexist with crawl configurations for the same
repositories. [Webhooks](../platforms/webhooks.md) explains what one is, what to do with the secret it
returns, and how to read its deliveries.

```bash
# List webhook configurations visible to the caller
curl -k https://localhost:5443/api/admin/webhook-configurations \
  -H "Authorization: Bearer <accessToken>"

# Create a webhook configuration
curl -k -X POST https://localhost:5443/api/admin/webhook-configurations \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <accessToken>" \
  -d '{
    "clientId": "<client-id>",
    "provider": "azureDevOps",
    "organizationScopeId": "<scope-id>",
    "providerProjectKey": "my-project",
    "reviewTemperature": 0.15,
    "enabledEvents": [
      "pullRequestCreated",
      "pullRequestUpdated",
      "pullRequestCommented"
    ],
    "repoFilters": [
      {
        "repositoryName": "platform-docs",
        "displayName": "platform-docs",
        "canonicalSourceRef": {
          "provider": "azureDevOps",
          "value": "repo-1"
        },
        "targetBranchPatterns": ["main", "release/*"]
      }
    ]
  }'
```

`clientId` is required, `provider` is one of `azureDevOps`, `github`, `gitLab` or `forgejo`, and
`enabledEvents` accepts only the three names above. `reviewTemperature` is optional here too.

The create response carries:

- `listenerUrl`: the public HTTPS path your provider posts to
- `generatedSecret`: returned once at creation time
- `repoFilters`: the stored repository and branch scope, enforced on every delivery regardless of what
  the payload claims

Inspect recent delivery history for one webhook configuration:

```bash
curl -k "https://localhost:5443/api/admin/webhook-configurations/<config-id>/deliveries?take=20" \
  -H "Authorization: Bearer <accessToken>"
```

Each delivery-history entry records the sanitized incoming event summary, final outcome, response
status, and the downstream actions that were invoked. What each outcome and status means, and what to
change, is in [webhook troubleshooting](../platforms/webhooks.md#troubleshooting).

Update or delete an existing webhook configuration:

```bash
curl -k -X PATCH https://localhost:5443/api/admin/webhook-configurations/<config-id> \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <accessToken>" \
  -d '{
    "isActive": false,
    "reviewTemperature": 0.0,
    "enabledEvents": ["pullRequestUpdated"],
    "repoFilters": []
  }'

curl -k -X DELETE https://localhost:5443/api/admin/webhook-configurations/<config-id> \
  -H "Authorization: Bearer <accessToken>"
```

## Public webhook receiver

Point Azure DevOps webhooks at the one-time `listenerUrl` returned when the webhook configuration is
created, and use Basic auth with the generated secret as the password.

```bash
curl -k -X POST https://localhost:5443/webhooks/v1/providers/ado/<path-key> \
  -H "Authorization: Basic <base64(username:generated-secret)>" \
  -H "Content-Type: application/json" \
  -d '{
    "eventType": "git.pullrequest.updated",
    "resource": {
      "pullRequestId": 42,
      "repository": { "id": "repo-1" },
      "sourceRefName": "refs/heads/feature/webhooks",
      "targetRefName": "refs/heads/main",
      "status": "active"
    }
  }'
```

The receiver acknowledges every delivery that passes validation, including events it ignores:

```json
{ "status": "accepted" }
```

```json
{ "status": "ignored" }
```

The trigger decides when a review starts, not what it produces - see
[how a review gets triggered](../concepts/how-it-works.md#how-a-review-gets-triggered).

## Trigger a review

Submit a pull request for review. Requires the `ClientAdministrator` role for the client.

```bash
curl -k -X POST https://localhost:5443/api/clients/<client-id>/reviewing/jobs \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{
    "provider": "azureDevOps",
    "hostBaseUrl": "https://dev.azure.com",
    "repository": {
      "externalRepositoryId": "repo-1",
      "ownerOrNamespace": "my-org",
      "projectPath": "my-project"
    },
    "codeReview": {
      "platform": "pullRequest",
      "externalReviewId": "42",
      "number": 42
    },
    "reviewRevision": {
      "headSha": "<head-sha>",
      "baseSha": "<base-sha>",
      "providerRevisionId": "3"
    }
  }'
```

`provider`, `hostBaseUrl`, `repository` and `codeReview` are required; `number` must be at least 1 and
`platform` is `pullRequest` or `mergeRequest`. `reviewRevision` is optional, but if you send it,
`headSha` and `baseSha` are required within it.

Send `reviewRevision`. ProPR treats a submission as a duplicate of an in-flight job only when the whole
revision matches. Omit it and every submission for the same pull request collapses onto one revision, so
a second push cannot be reviewed while the first review is still running.

A successful submission returns `202 Accepted` with `jobId` and `status`. A `409 Conflict` means an
active job already exists for that revision, or the pull request is blocked. A review running on another
pull request, or on this one at an earlier revision, is not a conflict. The submission is queued and
starts once the installation's concurrency ceiling allows it - see [editions](editions.md).

### Trigger a review from coordinates alone

Submit configured repository coordinates to have ProPR read the current revision from the SCM host.

```bash
curl -k -X POST https://localhost:5443/api/clients/<client-id>/reviewing/jobs/by-coordinates \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{
    "providerScopePath": "https://dev.azure.com/my-org",
    "providerProjectKey": "my-project",
    "repositoryId": "<repository-id>",
    "pullRequestId": 42
  }'
```

| Input constraint | Contract |
|---|---|
| Required coordinates | Supply `providerScopePath`, `providerProjectKey`, `repositoryId` and a positive native `pullRequestId`. |
| Saved coverage | Scope and project must exactly match the client's crawl or webhook configuration. Repository filters must cover the supplied repository. |
| Enabled scopes | Without a covering configuration, a repository that the pull request list found in an enabled scope of an active connection of the client covers the coordinates. ProPR checks at request time that one of the scopes that listed the repository is still enabled and that its connection is active, so disabling the scope or the connection ends the coverage at once. Scope, project and repository must match the coordinates that the list shows for that client. A request with a tenant machine credential gets no such coverage, because the repository limit of the hosted platform counts enabled review targets only. |
| Current policy | Canonical repository lifecycle and destination policy apply even through an overlapping generic configuration. Disabled or removed targets cannot admit customer reviews. |
| Manual-only setup | Inactive generic configurations still permit manual submission. This does not override canonical target lifecycle. |
| Execution settings | ProPR applies the current configured source scope and review temperature. A review that an enabled scope covers reads every code-knowledge source of the client and uses the default temperature of the model. |

The same request serves the first review and every re-review after new commits, because the revision is
read fresh each time. An earlier job at an older revision is retired as superseded. Unlike the automatic
triggers, this request reviews a revision that has already been reviewed, or that a previous review
failed at. A review already running at this exact revision is not started twice.

Duplicate jobs and superseded jobs belong to the submitting client. Other clients reviewing the same
pull request retain their jobs and results. Resumption and incremental result reuse also select only
the submitting client's history.

`ClientUser` is enough here, as it is for restart; a `ClientViewer` is refused. Every response to a complete request carries a named
`outcome`:

| `outcome` | Status | Means |
|---|---|---|
| `submitted` | 202 | A job was queued. `jobId` is the one to poll |
| `duplicateActiveJob` | 409 | A review of this revision is already running. `jobId` is that job |
| `notSubmittable` | 409 | The pull request is closed, merged, blocked, or its configured source scope no longer resolves. `reason` says which |
| `notAuthorized` | 403 | Neither a configuration nor an enabled scope of this client covers the coordinates, or you lack the role |
| `pullRequestNotFound` | 404 | The provider reports no such pull request |
| `submissionFailed` | 500 | The review could not be admitted or submitted inside ProPR. The server logs carry the detail |
| `revisionUnresolvable` | 502 | The provider could not be asked, or answered without commits. Check the connection and retry |

A request missing one of the four fields carries no `outcome`. It is refused with `400` and a plain
`{"error": "..."}`, the shape the other endpoints on this page use. The same answer refuses a body that
is not a JSON object with string coordinates and a numeric `pullRequestId`, a `repositoryId` longer than
256 characters, and a `providerScopePath` or `providerProjectKey` longer than 512 characters.

Coverage or admission failures return `submissionFailed` without internal diagnostics.
ProPR reads the revision fresh and rechecks current authorization, lifecycle and branch policy before
queueing with the current source scope and temperature. Provider revision failures return
`revisionUnresolvable`. Caller cancellation propagates before acceptance. A `submitted` or
`duplicateActiveJob` outcome ends a pause of automatic reviews that a stop recorded for the pull request,
under the coordinates of the request and under the coordinates of every review job of the pull request in
the client.

### Stop the reviews of a pull request

Stop the queued and running reviews of a pull request in a client. Until the next push, the crawl and the
webhooks of that client start no automatic review of the pull request.

```bash
curl -k -X POST https://localhost:5443/api/clients/<client-id>/reviewing/jobs/by-coordinates/stop \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{
    "providerScopePath": "https://dev.azure.com/my-org",
    "providerProjectKey": "my-project",
    "repositoryId": "<repository-id>",
    "pullRequestId": 42
  }'
```

The request takes the four coordinates of `by-coordinates` and requires `ClientUser`. ProPR stops every
queued and running review job of the pull request in the client, including jobs held for budget or
admission, and records the head commit of the pull request. The recorded head commit is the head of the
newest active job. When the pull request list read another head and first saw it after that job was
queued, ProPR records the head from the list. Without an active job, ProPR records the head from the
list. The crawl and the webhooks of the client
queue no review of the pull request while its head commit stays the recorded one. A new head commit ends
the pause, and so does an accepted request to `by-coordinates`, a submission to
`/api/clients/{clientId}/reviewing/jobs` and a restart. ProPR removes the pause of a merged or closed pull
request when the crawl, a webhook or the next refresh of the pull request list reads the pull request
in that state.

The response `200` contains `stoppedJobIds`, which is empty when no review was running, and `headSha`,
the head commit of the pause. A job that completes or fails before ProPR stores the stop keeps its result
and is not listed in `stoppedJobIds`. When ProPR knew no head commit at the time of the stop, `headSha` is null,
and the next automatic pass records the head commit it reads. A request that `by-coordinates` refuses with `400`,
such as one without the four coordinates, is refused here with the same plain `{"error": "..."}`.

| Job operation | Access and outcome |
|---|---|
| `GET /api/reviewing/jobs/{jobId}/status` | ClientViewer and the higher roles read status and result. |
| `POST /api/reviewing/jobs/{jobId}/restart` | ClientUser can explicitly restart a failed review; failed jobs do not resume automatically. A ClientViewer is refused. |
| `POST /api/reviewing/jobs/{jobId}/stop` | ClientAdministrator can stop a job. Stopping is terminal and does not requeue it. |
| `POST /api/clients/{clientId}/reviewing/jobs/by-coordinates/stop` | ClientUser stops the queued, running and held jobs of a pull request. Until the next push, the crawl and the webhooks of the client start no automatic review of it. |

## Blocking and dismissing

Block a pull request so no further review jobs are created for it. This does not stop a job that is
already running - stop that job separately.

```bash
curl -k -X POST https://localhost:5443/api/clients/<client-id>/reviewing/blocked-prs \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{
    "providerScopePath": "https://dev.azure.com",
    "providerProjectKey": "my-project",
    "repositoryId": "repo-1",
    "pullRequestId": 42,
    "reason": "Generated code, not worth reviewing"
  }'
```

`GET` the same path to list current blocks, and `POST` the same body without `reason` to
`.../blocked-prs/unblock` to lift one. Listing needs `ClientViewer`; blocking and unblocking need
`ClientAdministrator`.

Dismiss a finding so later reviews suppress similar ones:

```bash
curl -k -X POST https://localhost:5443/api/clients/<client-id>/reviewing/dismiss-finding \
  -H "Content-Type: application/json" \
  -H "X-User-Pat: <token>" \
  -d '{
    "findingMessage": "Prefer a guard clause here",
    "filePath": "src/Program.cs",
    "label": "style-preference"
  }'
```

`findingMessage` is required; `filePath` and `label` are optional. The call returns `201` with the
stored memory record and requires `ClientAdministrator`.

## Review diagnostics

`GET /api/jobs/{id}/protocol` returns one review's protocol passes and events. Each event carries an
`eventCategory` you can filter on. Pass `includeEvents=false` for an overview that keeps the event
rows and metadata but omits their bodies, which is much cheaper on large reviews.

`GET /api/jobs/{id}` returns the detail of one review job. Its `completionReason` is `timeLimitReached` for a
completed review that ended at the maximum review duration of its tenant, and `none` otherwise - see
[tenant review limits](#tenant-review-limits).

Diagnostics are scoped to a single review; there is no cross-review trace query.

Reading a protocol to answer a specific symptom starts at
[troubleshooting](../operate/troubleshooting.md).

## Reviewer performance

These Code Insights endpoints require tenant administration, the licensed capability and access to the
selected clients. `POST /api/reviewer-performance/ranges/query` reads retained joint counts for one or two
views under a consistent database snapshot:

```json
{
  "bucket": "day",
  "aggregation": "cumulative",
  "grouping": "none",
  "views": [
    {
      "from": "2026-09-01",
      "to": "2026-09-30",
      "clientIds": null,
      "repositories": null,
      "models": null,
      "types": null,
      "qualifiers": null,
      "impacts": null,
      "likelihoods": null,
      "riskSeverities": null,
      "confidences": null
    }
  ],
  "breakdown": { "rows": "type", "columns": "qualifier", "date": "2026-09-30", "viewIndex": 0 }
}
```

`bucket` accepts `day`, `week` or `month`; `aggregation` accepts `cumulative` or `period`. Grouping accepts
`none`, `client`, `repository`, `model`, `type`, `qualifier`, `impact`, `likelihood`, `confidence` or `riskSeverity`. Matrix axes use two distinct dimensions from
that list, excluding `none`. Matrix date selects a bucket in its zero-based `viewIndex`; the response
displays the clipped measurement window.

Null selections include all authorized values; empty arrays include none. Use returned facet IDs for
repository and model selections because they include retained identity scope. The query permits 1–366 days
per view, years 1900–9998, at most 128 selections per dimension, 100,000 retained joint cells per view, 24
series, 2,000 timeline points and 12 values per matrix axis. Source identity remains attached to cells.
Each view permits 100,000 distinct retained source coordinates for optional link resolution, 100,000
exclusion catalog entries and 1,000,000 exclusion references across timeline and matrix points. Exceeded
limits return 400 without truncating counts or exclusions. Unauthorized selected clients return 403.

Assessment selections use returned facet IDs, such as `Critical`, `Certain`, `Unknown` and `NotApplicable`. These IDs use
the retained enum names; they differ from the lower-camel-case enum values in nested `riskAssessment`.
Null or absent assessment selections include every value; empty arrays select no observations. Assessment dimensions
use the same union-within-dimension and intersection-across-dimensions semantics as the other selections.
`view.evidence.riskRubricVersions` captures versions observed in the retained source population.
Risk restrictions, grouping and matrix axes make recall/F1 unavailable with
`miss-risk-assessment-unavailable` until independently assessed human concerns are available. Supported
overall precision remains available. Legacy risk-filtered whole-PR correctness returns
`sealed-risk-filter-unavailable` instead of reusing an unfiltered score.

Each response includes calculation version, capture time, database evidence revision, authorized display
facets, counts, all premise tuples, summaries, measurement windows and evidence limits. Projection timestamps
describe source freshness separately from capture time. Cumulative measurements retain earlier evidence
through the selected window; per-period measurements require activity in their own bucket. Scenario
`falseNegatives` is null when its compatible FN population is unavailable. Model-specific recall/F1 requires
complete compatible model opportunities and independent original human-concern evidence. Selected models
use union detection and canonical misses, without summing singleton misses or PR coverage. [Reviewer performance](../concepts/reviewer-performance.md)
defines these scores and their evidence requirements.

Calculation version `reviewer-performance-v2` captures the following populations and diagnostics:

| Field | Meaning |
|---|---|
| `point.score` | Covered counts and coherent scenarios using covered TP, FP and FN for recall and F1. Its precision describes that covered population. |
| `point.overallPrecision` | All selected raw counts and independent publication precision. `summary` is the precision range directly; compact scenarios contain precision and its inputs. |
| `coveragePolicy` | Advisory coverage percentage and covered source pull-request minimums, defaulting to 80 and 1. |
| `point.coverage` | Distinct candidate, covered and excluded source PR counts, percentage on a 0–100 scale, minimum/support flags, overlapping reason counts and exclusion IDs. |
| `view.exclusionCatalog` | Captured source identities, evidence reasons, attempt/completion/retry timestamps, last refresh reason, collection policy, recovery disposition, action, nullable source connection and URL. |
| `view.evidence.modelEvidenceSchema` | Optional `model-opportunity-v1` for measurements that loaded model execution/concern proof. |

Catalog IDs are zero-based and local to a view. A point's `exclusionIds` selects its exact membership;
the catalog can contain entries used only by other dates or intersections. Recovery dispositions are
`repair-required`, `retryable`, `collection-disabled`, `queued`, `in-progress`, `complete`, `ready`,
`cooldown` or `unreconstructable-history`. Optional `recoveryAction` is `recollect-source`,
`retry-model-evidence` or `none`; an absent field retains the saved legacy collection interpretation.
`sourceConnectionId`, `lastModelRetryAt` and `modelRetryNotBefore` capture the exact model source and local
classification retry policy. No command runs when opening a saved report.
For `queued`, `notBefore` records when the request becomes eligible for a sweep. For `in-progress`, it
records the observation lease expiry. `lastAttemptAt` records the observation start, and `lastCompletedAt`
records the latest successful completion. A retry timestamp does not schedule automatic work for a
repair-required source. Optional source URLs use validated captured
coordinates without provider requests. Successful open-thread judgments remain informational. Exclusion
reasons and advisory minimums do not suppress supported recall/F1. At least one covered source is
required; missing compatible model attribution still prevents those metrics. Empty denominators remain
unavailable. Saved v1 and v2 responses preserve their captured values and availability policy.

`POST /api/reviewer-performance/evidence/{aggregateId}/retry` has no body and queues an authorized retained
aggregate for a subsequent background sweep. It clears the old attempt token without changing evidence,
scores or retention timestamps. It requires tenant administration and the licensed capability.

| Status | Meaning |
|---|---|
| `202` | Queued; collection does not run in the request. |
| `401` / `403` | Authentication, tenant administration or the licensed capability is missing. |
| `404` | Aggregate absent or outside the administered client scope. |
| `409` | Collection disabled or an active lease; `ProblemDetails.detail` states the next action. |
| `503` | Database analytics services unavailable. |

`POST /api/reviewer-performance/evidence/{aggregateId}/retry-model` takes
`{"providerScope":"<captured namespace>","connectionId":"<captured connection guid>"}`. It retries bounded
retained classification for that authorized source only, under the discussion lease and captured cooldown.
It performs no provider reads or review execution and preserves original source cutoffs. `200` means the
bounded attempt completed; refresh to inspect its result. `404` protects missing or foreign aggregates.
`409` describes disabled collection, an active observation, cooldown, or unreconstructable retained proof;
`503` indicates unavailable analytics services. Authentication and capability requirements match collection
requeue. Wrong or ambiguous source identities cannot reset or replay another source's concerns.

Model proof loading permits 4,096 jobs, 100,000 checkpoints and concern/decision rows, and 32 MiB each for
execution proof and concern metadata. Before evaluating any series or matrix, model queries permit at
most 8,192 concern/model evaluations, 1,000,000 candidate references and 1,000,000 pass references. An
oversized evaluation returns `400` consistently across grouping and matrix traversal.

`POST /api/reviewer-performance/reports` takes `{"id":"<guid>","name":"<name>","query":{...}}` and
captures the complete server response. Reuse the same ID and identical body for an idempotent retry; a
different request with that ID returns 409. Report names permit 1–160 characters, and capture requires at
least one authorized client. `GET /api/reviewer-performance/reports` lists up to 100 unexpired reports.
`GET /api/reviewer-performance/reports/{id}` opens the stored response without live recalculation;
`DELETE` on that path removes the complete report. Every report operation requires access to all contained
clients, including idempotent capture retries. Missing, expired or unauthorized reports return 404.
Capture refuses payloads above 32 MiB without truncation. Stored v1 reports keep their original scores;
absent overall-precision or coverage fields are not reconstructed. Stored v2 reports retain their captured
coverage policy and exclusion catalog even after source repair or configuration changes.

The misses browse response includes `judgementFailed`. When true, its three judgement flags are
unavailable decisions, and the thread does not supply an eligible FN verdict.
`excludedAsOwnFinding` identifies a current match to a retained reviewer finding. Its original human
judgements remain present, but `countsAsMiss` is false.

## Usage statistics

These operations require platform administration. [Usage statistics](usage-statistics.md) describes the
daily snapshot fields. Paths start with `/api/admin/usage-statistics`.

| Operation | Input | Outcome |
|---|---|---|
| `GET /` | No body is required. | ProPR returns sending state, license constraints, last attempt and receiver advisories. |
| `PATCH /` | Supply `{"enabled": false}` to disable sending. | A commercial license prevents disabling and returns 409. |
| `GET /preview` | No body is required. | ProPR returns the next snapshot payload without sending it. |
| `POST /send` | No body is required. | ProPR runs a send cycle under the daily rules and returns `sent`, `disabled`, `awaitingConsent` or `notDue`. |
| `POST /notice/shown` | No body is required. | ProPR records that an administrator saw the consent notice; the operation is idempotent. |
| `POST /notice/dismiss` | No body is required. | ProPR hides the notice without changing sending policy. |

## Health endpoints behind the proxy

Through the bundled reverse proxy, the API is reached under `/api/` - that prefix is stripped before
the request arrives, so the API's own `/healthz` is `/api/healthz` from outside:

```bash
curl -k https://localhost:5443/api/healthz
```

`https://localhost:5443/healthz` without the prefix is answered by the frontend container's own static
health string and reports nothing about the API. What each check reports, and which endpoint to point a
probe at, is in [observability](../operate/observability.md).

The same prefix rule applies to `/metrics`, which becomes `/api/metrics` - a path to
[block at your edge](security.md#what-to-block-at-your-edge).

## More

For every other endpoint - prompt overrides, dismissal search, token reporting, ProCursor token usage,
tenant administration - read the OpenAPI specification.

In Development the API serves it at its own address: Swagger UI at `/swagger`, the document at
`/swagger/v1/swagger.json`. Behind a reverse proxy that strips a leading `/api`, as the bundled one does, those
become `/api/swagger` and `/api/swagger/v1/swagger.json`. Other environments serve neither, and the bundled stack
runs in Production, so a stock deployment has no Swagger UI and no served document at any path.
`https://localhost:5443/swagger` without the prefix is answered by the frontend container.

Script against `openapi.json` at the repository root instead. It is committed, and it covers every endpoint on
this page except `/healthz`, `/livez` and `/metrics`, which [observability](../operate/observability.md)
describes. Its paths carry no `/api` prefix: `/clients/{clientId}/ai-connections`, not
`/api/clients/{clientId}/ai-connections`. Through the bundled proxy, prepend `https://localhost:5443/api` as
every example above does. The public webhook receiver is forwarded at its own path.

## Browser extension authorization

| Method | Endpoint | Purpose |
|---|---|---|
| GET | `/auth/extension/options` | Versioned metadata, enabled reason, canonical issuer, endpoints and S256 support. |
| GET | `/auth/extension/authorize` | Browser navigation for interactive authorization or `prompt=none` renewal. |
| GET | `/auth/extension/consent` | Consent details for a protected pending request and the current website session. |
| POST | `/auth/extension/consent` | Explicitly approve or deny that request. |
| POST | `/auth/extension/token` | Exchange a single-use code and verifier for 900-second extension access; no renewal token. |
| GET | `/auth/extension/grants` | Current user's active application consents. |
| DELETE | `/auth/extension/grants/{id}` | Revoke that user's application consent. |

Authorization uses OAuth parameter names `client_id`, `redirect_uri`, `response_type=code`,
`code_challenge`, `code_challenge_method=S256`, `state` and optional `prompt=none`. Optional `ui_origin`
selects the consent frontend when it has a separate origin: it must be an exact canonical HTTPS
origin trusted by the installation's website sign-in policy, without a path, trailing slash,
credentials, query or fragment. Invalid origins receive `400` before authorization starts. Without
`ui_origin`, consent uses the configured public application origin or the issuer origin. The token exchange
uses the typed JSON contract `clientId`, `redirectUri`, `code`, `codeVerifier`,
`grantType=authorization_code`. The response contains `accessToken`, `tokenType=Bearer`, `expiresIn`,
`subject` and `issuer`. Authorization errors return only to an already validated callback; invalid
client/callback requests receive a local error. These endpoints set no-cache response policy.

Consent and grant management require website authentication. Extension tokens cannot approve consent,
create PATs, administer the installation or call website refresh/logout. Existing review permissions
and licensing apply to all permitted extension operations.
