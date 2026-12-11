# Security

This page covers what ProPR does with your credentials and your code, and how sign-in works. To report a
vulnerability, see
[SECURITY.md](../../SECURITY.md).

## Container dependencies

ProPR's Dockerfiles pin official base images by release tag and immutable digest. Dependabot checks
these references weekly. The API, runner and ProCursor use the same .NET runtime base, and the frontend
updates its TLS, regular-expression and compression libraries during its image build.

CI scans the API, frontend and runner images with Grype and publishes the findings to GitHub code
scanning. Release builds scan ProCursor as well. Package findings without a vendor fix remain visible.
Install patched images by rebuilding or upgrading the affected services; see
[running published images](../operate/deploy.md#running-published-images).

## Where your code goes

ProPR reads pull requests from your SCM host and sends the relevant content to the AI provider **you**
configured. No ProPR-operated service sits in that path: nothing is mirrored or proxied through us, and no
telemetry contains your code.

A tenant can constrain this further by restricting which AI provider families and which endpoint hosts
its clients may use. See [tenant compliance](../ai/compliance.md).

ProPR makes one other outbound request: a daily snapshot of the installation itself, carrying a random
installation identifier, the version, the edition and counters reported as ranges. An installation running a
commercial license also sends that license's identifier and what it holds against the limits the license
states, so its snapshot is not anonymous. Every field is listed in [usage statistics](usage-statistics.md).
An administrator can read the request body before it is sent, and a Community installation can switch the
report off.

## What ProPR stores

Reviews, findings and protocol traces are always persisted. They are the product's history and the basis for
thread memory.

Raw pull-request content is not. Archiving a connection's comment threads or its diffs is opt-in per
SCM provider connection, under **Data retention** on the connection form:

| Setting | Default | Effect |
|---|---|---|
| Store comment threads | Off | Archives the pull request's comment threads |
| Store diffs | Off | Archives the fetched diffs |
| Retention (days) | 30 when left blank | Age at which archived data for that connection is deleted |

A purge worker sweeps on the interval set by `REVIEW_ARCHIVE_PURGE_INTERVAL_SECONDS`; see
[the environment variable reference](../operate/configuration.md#background-intervals). Retention is
evaluated per pull request against its last activity - open pull requests are not exempt. If both
toggles are off, that connection's archived data is deleted wholesale on the next sweep.

The PR view reads the description, the linked items, the conversation, the changed files and the diffs of a pull
request from the source-control host with the connection of the client. ProPR keeps a temporary copy of each read,
encrypted with the [encryption key ring](#the-encryption-key-ring), and reads the description, the linked items and the
conversation again when the copy is older than one minute. The changed files and the diffs stay in the copy until the
pull request has a new head or base commit, and ProPR then deletes them. The **Data retention** settings of the connection do not apply to this copy. ProPR records the time of the last view
of a copy, at most once a minute and at most every half idle time. A purge runs every minute and deletes a copy whose
recorded view lies further back than the idle time and that recording interval together, so ProPR deletes a copy some
time after the idle time has passed, not at a fixed moment. The idle time is 15 minutes by default;
`PULL_REQUEST_VIEW_COPY_IDLE_MINUTES` sets it, and with `0` ProPR keeps no copy; see
[the environment variable reference](../operate/configuration.md#pull-requests). The purge also deletes the copies of
a deactivated connection, a deleted connection takes its copies with it, and ProPR deletes every copy of a tenant when
an identity of the tenant is erased. A copy holds at most 32 MiB and a diff at most 2 MiB, and ProPR reads a larger
conversation, file list or diff from the host on every request.

The pull request list stores, for each pull request of the covered repositories, its title, author, branches, state,
build status and reviewers with their votes. A merged or closed pull request becomes due for removal 30 days after its
last change, and so does every pull request of a repository that no refresh read without a failure for 30 days, for
example because nobody opened the list. Each instance removes the pull requests that are due when it starts and then
every hour, independent of the use of the list; a repository whose refresh runs, or a failed run, defers the removal to
a later run. `PULL_REQUEST_INDEX_HISTORY_DAYS` sets the 30 days; see
[the environment variable reference](../operate/configuration.md#pull-requests). A deleted connection or client takes its
pull requests with it. The list shows the pull requests as the host shows them, so the erasure of an identity does not
remove an author or reviewer while the host still names them.

When a user marks a file of a pull request as reviewed in the PR view, ProPR stores the path of the file, the head
commit, a hash of the diff of the file and the time of the mark, per user and client, and no content of the file.
ProPR deletes the marks of a pull request 30 days after it was merged or closed, and a mark older than 30 days on a pull
request that the pull request list of the client no longer lists. A deleted user, client or tenant takes its marks with
it.

When a user saves a filter set in the Pull Requests tab, ProPR stores its name and its filters, such as the client, the
repository, the author or the search text, for that user. A deleted user takes its filter sets with it, and a deleted
client or tenant takes the sets that name the client. For an Azure DevOps pull request, the pull request list stores the
area paths of the linked work items and the names of the teams that own them, and deletes them with the pull request.

The drafts of a review of a pull request store their text, their thread, their lines and the reason of the last refusal,
encrypted with the [encryption key ring](#the-encryption-key-ring) under a purpose of the user who wrote them. The pull
request, the state and the times are stored without encryption. Only the user who wrote a draft reads it, and no
administrator does. ProPR deletes a draft when the provider confirmed its comment, when the user deletes it, and 30 days
after the pull request was merged or closed. ProPR also deletes a draft that nobody changed for 30 days on a pull request
that the pull request list of the client no longer lists. A deleted user, client or tenant takes its drafts with it.

The [chat conversations](../concepts/chat.md#conversations) of a user store the title and every message, encrypted with
the [encryption key ring](#the-encryption-key-ring) under a purpose of that user. The kind, the pull request of a PR
chat, the times, the number of messages, the tokens and the costs are stored without encryption. Only the user who
created a conversation lists, reads, renames or deletes it, and an elevation of a platform administrator opens no
conversation of another user. ProPR deletes a conversation when its last message is older than the chat retention
period of the tenant, or older than `CHAT_RETENTION_DAYS` for a tenant that sets none, also while the license lacks the
chat; see [retention of the conversations](../concepts/chat.md#retention-of-the-conversations). A deleted user, client
or tenant takes its conversations with it, and the tenant export leaves them out. The messages include the arguments
and the results of the tools with which the chat reads pull requests, repository files and ProCursor sources. The API
host keeps the mirrors and the checkouts of these repositories in the [review
workspace](../operate/deploy.md#review-workspace) without encryption, and deletes a checkout after
`CHAT_CHECKOUT_RETENTION_MINUTES` without a use. The events of a chat turn store the text of the answer, the
descriptions of the tool calls and the failure messages encrypted under the same purpose. The events become eligible
for deletion 15 minutes after the turn ends, and the purge of the chat, which runs every 5 minutes, deletes them.

The sweep touches archived raw content only. Review jobs, file results, findings and thread-memory records are
kept for the life of the tenant. A tenant can limit how long its protocol events are kept, and a platform
administrator can delete or export a tenant and erase a developer's identity; see
[tenant data](../operate/tenant-data.md).

Model reasoning is captured into the protocol by default and can contain verbatim source excerpts. Set
`AI_CAPTURE_REASONING_IN_PROTOCOL=false` where policy forbids storing that. Assistant text and tool calls
are recorded in both cases.

A tenant can state its own reasoning-capture policy under **Tenant → Compliance**: capture, do not capture,
or follow the installation switch. Where a tenant states one of the first two, it decides that tenant's
reviews. A tenant that withholds reasoning also stops the review asking the provider for a reasoning
summary, and reasoning token counts are still recorded, because spend and budgets are computed from them. A
review already running inside ProPR keeps the decision it started with, while a review running on an
enrolled runner picks up a saved policy for the rest of its completions and trace batches. See
[model reasoning in the job trace](../ai/compliance.md#model-reasoning-in-the-job-trace).

## Outbound request protection

An AI endpoint URL and a source-control `hostBaseUrl` are both operator-supplied, so either could point at an
address inside your own network. One installation posture covers both. Outside local development, every AI
endpoint must be reachable over `https`.

Outbound AI traffic goes through a guarded transport. It checks the connection at connect time against the
**resolved IP address**, not the hostname alone, so a name that resolves to an internal address, or is rebound
to one between check and connect, is refused. The transport never follows redirects. Private, loopback and
link-local addresses, including cloud metadata endpoints, are refused by default. That guard covers every
provider family, Azure OpenAI included.

A provider add-in reaches the network through the same transport. The host builds the client and places its
own connect-time check innermost; an add-in supplies handlers that run outside that check, so it can see and
change what it sends and what comes back, and it cannot remove the check or ask for an exemption. Everything
an add-in sends goes through it, model calls and credential exchanges alike.

Azure OpenAI carries a second restriction on top of it. The family declares the hosts it reaches —
`*.openai.azure.com`, `*.services.ai.azure.com` and `*.cognitiveservices.azure.com` — and rejects a base URL
that does not use `https` or whose host is none of them. Those hostnames are Microsoft-controlled, including
for private endpoints. An Azure connection authenticates with a resource key or a Microsoft Entra token, so
the restriction keeps that credential going to a host Microsoft controls. The declared hosts are shown beside
the family on the plugin inventory, and a tenant's endpoint allow-list is checked against them. An
Azure-hosted endpoint configured under the plain OpenAI family is refused, with a message naming the family
to use.

A source-control connection is held to the same address rule. Without the opt-in, a `hostBaseUrl` naming a
private, loopback or link-local address as a literal, or naming a loopback name, is refused when the
connection is created, when it is patched and when it is verified, and the refusal names the variable to set.
A host name is left unclassified at that point, because classifying it needs DNS: a name such as
`scm.internal.example` that resolves to a private address is accepted when the connection is saved, and
refused when it is verified and on every request it makes. A stored connection on an address the installation
no longer permits fails verification.

Source-control traffic goes through the same guarded transport, so every request is checked at connect time
against the resolved address and a host name rebound to an internal address after the connection was saved
is refused. These clients do follow redirects, because GitHub and GitLab answer some routes with one; a hop
to another host opens another connection, and that connection is checked the same way. Azure DevOps traffic
takes that transport too, through the connection the Microsoft SDK is built with.

The git binary opens its own sockets, so the remote a repository mirror is fetched from is resolved and
classified before git starts. A remote on a private address fails the review job with the reason, and no
fetch runs.

ProPR builds every remote from the source-control host address an operator entered, so a remote is an
`https` address, or an `http` address on a private host where the installation permits one. A remote on any
other transport, `ssh` among them, is refused before git starts, and the guarantees in this section cover
those two schemes.

Git resolves that host again when it connects, and a name server can answer the second question
differently. Three operations reach the remote, and each runs with the classified addresses pinned to the
remote's host and port, so git connects to an address this host approved: the fetch into the mirror, the
fetch that removes an earlier shallow boundary, and the blob fetches a checkout makes where the mirror is a
partial clone. Those three commands refuse redirects whether or not an address is pinned, so a server
answering with a 3xx to another host fails the command instead of sending git to an address nothing
classified. Submodules and Git LFS reach their own remotes and are not covered; a review reads neither. A
remote that already names a literal address carries no pin: git resolves nothing for it.

With `MEISTER_ALLOW_PRIVATE_EGRESS` set, no address is classified and none is pinned. That is deliberate:
the opt-in permits every destination the installation can reach, subject to the transport rules that stay in
force, so pinning a remote to the address it resolved to at check time would protect nothing. Two rules stay
in force. Plain `http` to a public host is refused. The git commands that reach a remote refuse redirects,
in this posture as in the default one. What the opt-in changes for a redirect is the connect-time check:
source-control clients follow redirects in both postures, and with the opt-in set the hop is no longer
checked against the address it reaches. AI clients follow no redirect in either posture.

To reach a self-hosted provider or a self-hosted source-control server on a private network, set
`MEISTER_ALLOW_PRIVATE_EGRESS=true`. It permits private addresses. For an AI endpoint, plain `http` stays
refused outside local development. For a source-control host, plain `http` is permitted to a private or
loopback address and refused for every public host. The redirect block on AI traffic stays in force.

ProPR decides the scheme from the address in the URL, before any name is resolved. A name server answers
again when the connection is made and can answer differently, so a host name carries no permission to use
plain `http`. Configure a self-hosted source-control server reached over plain `http` by its literal address,
as in `http://10.4.1.9`, or serve it over `https` and configure it by name. The remote a repository mirror is
fetched from is held to the same rule.

## What to block at your edge

The API maps an anonymous Prometheus scraping endpoint at `/metrics`, for scrapers inside your environment
reaching the API directly. A reverse proxy that forwards all of `/api/` to the API republishes it as
`/api/metrics` to the internet. Block that path at the edge on any public deployment; the nginx
configuration under `example/azure/.azure/` shows the rule.

## Secrets at rest

Provider connection secrets, AI credentials, webhook secrets, the
[personal source control tokens](../concepts/personal-tokens.md) of users, and the activated license document are
encrypted at rest with a key ring you control. They are never returned by the API, never shown again in the
UI after saving, and never written to logs, audit records or error messages. A connection rendered into a log
line shows its field names and an elided credential, never the value.

For GitHub App connections, the stored secret is the private key. Short-lived installation access
tokens are minted on demand and never written to disk or to the database.

Audit and webhook delivery history record status, failure category, and summaries - never raw secrets
or authorization headers.

### The encryption key ring

The key ring is where `MEISTER_DATA_PROTECTION_KEYS_PATH` points; see
[the environment variable reference](../operate/configuration.md#encryption-key-ring). Put it on a
durable, backed-up volume.
A key ring that lives only inside a container is gone the next time that container is replaced, and
everything it protected becomes unreadable.

**A database backup alone is not a restorable install.** Without the matching key ring, every stored
provider connection secret, AI credential, and webhook secret is undecryptable and has to be entered
again from scratch, the titles and messages of the chat conversations can no longer be read, and the license file
has to be activated again; see
[activating a license](editions.md#activating-a-license). Back up the key ring with the database and restore
the two together. The full list is under
[what to back up](../operate/upgrades-and-backups.md#what-to-back-up).

With no selected protector, ProPR uses the framework's key protection behavior. In the Linux images,
filesystem keys are stored without encryption by default. Restrict access to the key directory because its
keys decrypt stored connection credentials. `MEISTER_DATA_PROTECTION_PROTECTOR` encrypts the key files themselves, with a
certificate you hold or with a key service an add-in reaches. A restore then takes the key files and that
certificate or key: either one alone reads nothing. The variables are under
[the certificate protector](../operate/configuration.md#the-certificate-protector).

The Azure Key Vault protector with `MEISTER_DATA_PROTECTION_AZURE_BLOB_URI` set stores the ring in the blob,
and there is no key directory to copy. A restore then takes the blob and an identity that can unwrap the
vault key and read and write that blob; see
[protecting the key ring with Azure Key Vault](../operate/deploy.md#protecting-the-key-ring-with-azure-key-vault).

The certificate protector is compiled into the shared data-protection assembly and is available in both
service images. It requires no add-in publication. An unset, empty, or `none` protector selection and the
built-in certificate protector do not scan the add-in directory.

An explicitly selected external protector scans candidate assemblies and constructs compatible types to
read their protector names. Discovery executes candidate code, so restrict the add-in directory to trusted
executable deployment content. There is no separate approval or signature registry. ProPR applies the selected
protector and fails startup for unsupported selections or missing required settings.

When ProPR and ProCursor both run, point both at the same key ring. They share one protection identity,
so each can read what the other protected.

## Sign-in and sessions

ProPR has three sign-ins.

- **Platform administrators** sign in at `/login`. The local form on this page stays available even if a
  tenant disables local login or misconfigures its identity providers, so you cannot lock yourself out. The
  endpoint behind it is `POST /api/auth/login`. An installation can add an identity provider for platform
  administrators to the same page; see
  [platform administrators and the identity provider of the installation](#platform-administrators-and-the-identity-provider-of-the-installation).
  An installation can also turn the local form off; see
  [installation sign-in policy](#installation-sign-in-policy).
- **Tenant users** sign in at `/tenants/<tenant-slug>/login` through the identity providers that the tenant
  enables. The tenant also sets the allowed email domains of each provider and whether local login is permitted;
  see [tenant users and the identity providers of a tenant](#tenant-users-and-the-identity-providers-of-a-tenant).
  An installation can turn the identity providers of tenants off; see
  [installation sign-in policy](#installation-sign-in-policy).
- **Provisioned users** sign in at `/login` through the identity provider of a hosting platform that runs ProPR for
  its customers. The platform creates their accounts and memberships through the administration API; see
  [provisioned users and the identity provider of a hosting platform](#provisioned-users-and-the-identity-provider-of-a-hosting-platform).

The login page presents the hosting platform's customer provider first, or tenant sign-in when no customer provider
is configured. **Staff access** reveals the platform administrator provider when customer or tenant sign-in is
available. An installation with no customer or tenant sign-in shows its administrator provider directly. The
password form follows the installation sign-in policy.

Passwords are stored as BCrypt hashes. A session issues a short-lived access token plus an httpOnly
refresh cookie, and the browser refreshes silently. `MEISTER_JWT_SECRET` signs the access tokens and
has a minimum length; rotating it invalidates every token already issued.

A session ends when **either** of two limits is crossed: an idle timeout, renewed by activity, and an
absolute lifetime, fixed at sign-in. Activity never extends the absolute lifetime, so a continuously-used
session is forced to re-authenticate eventually.

Two controls sit in front of sign-in. A per-account lockout locks an account after consecutive failed
passwords and backs off exponentially to a cap. A per-IP rate limit caps auth requests per client IP over
a rolling window. The IP limit is set loose because colleagues behind one office egress share an address.
The sign-in requests of ProPR Lens count against a window of their own, so the renewals of the extension do not use
up the window of the website sign-in.

The variables that set these four limits, with their defaults and accepted ranges, are under
[sessions and sign-in protection](../operate/configuration.md#sessions-and-sign-in-protection).

If nobody can sign in, or sessions end sooner than you expect, start at
[troubleshooting](../operate/troubleshooting.md).

### Platform administrators and the identity provider of the installation

Platform administrators can sign in through one OpenID Connect identity provider that the installation
configures, for example the Keycloak realm of its staff. The `MEISTER_PLATFORM_ADMIN_SSO_*` variables under
[single sign-on for platform administrators](../operate/configuration.md#single-sign-on-for-platform-administrators)
configure it, and the license key `sso-authentication` unlocks it. Without that key, ProPR ignores the provider,
the sign-in page shows the local form only, and the API writes a warning to its log when it starts.

ProPR links an account to the identity at the provider, the pair of issuer and subject. The role in the ID token
decides at every sign-in:

| Sign-in through the provider | What ProPR does |
|---|---|
| The role claim contains the required role, and no account is linked to the identity | ProPR creates an account with platform administrator rights and links it to the identity. |
| The role claim contains the required role, and an account is linked | ProPR signs the account in. An account that lost its rights earlier receives them again. |
| The role claim does not contain the required role | ProPR refuses the sign-in with `platform_role_missing`. A linked account loses its platform administrator rights, and ProPR revokes its refresh tokens and personal access tokens. An access token the account already holds expires within 15 minutes. |
| The linked account is disabled | ProPR refuses the sign-in. |

ProPR reads the role only when someone signs in through the provider. A session that started before the role
was removed at the provider keeps its rights until it ends. To end it at once, disable the account under
**Administration → Users**.

The sign-in through the provider never links an existing account. If an account with the same email address
has a local password, the first sign-in is refused with `external_link_requires_confirmation`. If the address
belongs to an account without a password, for example one that a tenant identity provider created, ProPR creates
a separate account. The account that the sign-in creates carries no email address.

The sign-in uses the authorization code flow with PKCE and a nonce. The state of a sign-in stays in an httpOnly
cookie of the browser that started it. ProPR refuses a callback that arrives without that cookie, and accepts each
state once. The page the sign-in returns to follows
[the return address of a sign-in](#the-return-address-of-a-sign-in).

Keep at least one local platform administrator account. The local sign-in still works when the provider is
unreachable, when the license no longer grants `sso-authentication`, and when no account holds the role any
more. If the last active platform administrator loses the role, ProPR writes a warning to its log. Its next start
then creates the bootstrap administrator from `MEISTER_BOOTSTRAP_ADMIN_USER` and
`MEISTER_BOOTSTRAP_ADMIN_PASSWORD`, and fails without these variables. An installation that turns off the password
sign-in has no such fallback, and its administrators sign in through the provider only; see
[installation sign-in policy](#installation-sign-in-policy).

### Tenant users and the identity providers of a tenant

A tenant administrator configures the identity providers of the tenant: Microsoft Entra ID and Google over OpenID
Connect, and GitHub over OAuth 2.0. A sign-in through one of them uses the authorization code flow with PKCE
(`S256`), and a sign-in through an OpenID Connect provider also sends a nonce. ProPR keeps the state of the sign-in
in an httpOnly cookie of the browser that started it, refuses a callback without that cookie, and accepts each state
once.

ProPR finds the account of a sign-in through the identity at the provider, the pair of issuer and subject. The
email address that the provider states never selects an account, because the administrator of a tenant configures
the provider and can make it state any address. The provider still has to state a verified address in one of its
allowed email domains before ProPR links the identity to an account or creates one.

| Sign-in through a provider of a tenant | What ProPR does |
|---|---|
| The identity is linked to an account through this provider. | ProPR signs the account in when the account is active and a member of the tenant. |
| The identity is linked to an account through another provider with the same issuer. | ProPR links the identity to that account and signs it in. If the account is not a member of the tenant, it becomes one when **Auto-create users on first sign-in** is on, and ProPR refuses the sign-in otherwise. |
| No link applies, and an account with the email address of the identity exists. | ProPR signs nobody in and offers the person the two choices described below. |
| No link applies, and no account has the email address. | ProPR creates an account that is a member of the tenant when **Auto-create users on first sign-in** is on, and refuses the sign-in otherwise. |

The issuer of an OpenID Connect provider must be the authority that the provider is configured with, and ProPR
refuses an ID token of any other issuer. The keys that sign the token are then the keys of that authority, so the
administrator of another tenant cannot state the subject of a person at that authority. The issuer in a token of
Microsoft Entra ID contains the ID of the directory, also when the configured authority contains its domain, and ProPR
accepts that issuer on the same Microsoft sign-in host. The issuer of a GitHub provider is the address of its host, so a GitHub provider
reaches the account of another GitHub provider only on the same host. A link counts for a sign-in through another
provider only after a sign-in through its own provider has proved the issuer and subject.

When an account with the email address exists, also one with a local password, ProPR offers two choices on the
callback page:

- **Sign in to the existing account.** The person signs in to that account with its usual method, for example its
  password or the provider of another tenant, and confirms the link on the page that follows. ProPR links the
  sign-in to the account that is signed in at that moment. That account becomes a member of the tenant when
  **Auto-create users on first sign-in** is on; otherwise a tenant administrator makes it a member first.
- **Continue with a new account.** ProPR creates a separate account with a membership in the tenant, and the
  existing account stays as it is. ProPR offers this choice when **Auto-create users on first sign-in** is on.

ProPR keeps the waiting sign-in for 15 minutes in an httpOnly cookie of the browser and uses it once. ProPR does not
link a sign-in of a tenant to the account of a platform administrator. Confirm a link only for a sign-in that you
started yourself, because the identity provider of that tenant signs in to your account afterwards.

A person who belongs to several tenants, for example a guest in several Azure DevOps organizations, keeps one
account. ProPR links a sign-in through a provider of a further tenant with the same issuer, such as Google, to that
account without asking. When a provider with another issuer states the address of the account, ProPR ends the first
sign-in with the choices above, and the person confirms the link from the account they already use. When the
provider states another address, the first sign-in creates a new account if **Auto-create users on first sign-in** is
on, and ProPR refuses it otherwise. To keep one account in that case, a signed-in person links the sign-in of the
tenant under **Settings → Single sign-on** before the first sign-in through it: they enter the slug of the tenant,
choose its identity provider, sign in there, and confirm the link when ProPR shows it.

Deleting a provider deletes the links made through it. The first sign-in of a member through a provider that
replaces it is a sign-in without a link, and ProPR handles it as the table above describes. A member whose account
has no other way to sign in then continues with a new account, which a tenant administrator gives its roles again.
Edit a provider to change its settings.

When a provider refuses a sign-in, ProPR writes the error code and the description of the provider to its log. The
person reads a fixed message for the error code.

### Provisioned users and the identity provider of a hosting platform

A hosting platform that runs ProPR for its customers keeps their accounts on the installation. The platform calls the
[provisioning endpoints](api.md#provisioned-users) as a platform administrator. It creates the user of a person who
has an account at its identity provider, and it sets the membership of that user in the tenant of each organization of
the person. The `MEISTER_PROVISIONED_USER_SSO_*` variables under
[single sign-on for provisioned users](../operate/configuration.md#single-sign-on-for-provisioned-users) configure the
identity provider, and the license key `sso-authentication` unlocks the sign-in through it.

ProPR knows a provisioned user by the issuer of the provider and the subject of the person at the provider. A sign-in
through the provider reaches the account of that pair. It creates no account, links no account and never looks up an
account by its email address. ProPR refuses the sign-in with the message that the account has no access to this
installation in these cases: the platform provisioned no user for the subject, the user holds no membership, the
account is disabled, or the account holds platform administrator rights.

A membership makes the user a tenant user with the client role that the platform names, `ClientViewer` or
`ClientUser`, on the clients that the platform names. Both roles read the reviews, the results and the execution traces
of these clients and create personal access tokens under **Settings**; a `ClientUser` also starts and restarts reviews.
The account has no password.

| What the platform does | What ProPR does |
|---|---|
| The platform creates the user. | ProPR creates an account without a password and keeps it disabled until the user holds a membership. |
| The platform sets a membership. | ProPR sets the role `TenantUser` in the tenant and the requested client role on exactly the listed clients (`ClientUser` when the platform names no role), and removes the roles of the user on the other clients of the tenant. It enables the account, unless a platform administrator disabled the account under **Administration → Users**. |
| The platform removes a membership. | ProPR removes the membership and the roles on the clients of the tenant. From the next request on, the access tokens and personal access tokens of the user reach none of these clients. |
| The platform removes the last membership. | ProPR also disables the account and revokes its refresh tokens and personal access tokens. ProPR refuses every request of a disabled account, also with an access token that is still valid. |

The sign-in uses the same flow as the sign-in of platform administrators: the authorization code flow with PKCE and a
nonce, and a state that stays in an httpOnly cookie of the browser and that ProPR accepts once. The page the sign-in
returns to follows [the return address of a sign-in](#the-return-address-of-a-sign-in).

### Installation sign-in policy

An installation that signs people in only through its own identity providers turns off the password sign-in with
`MEISTER_LOCAL_SIGN_IN_ENABLED=false` and the identity providers of tenants with `MEISTER_TENANT_SSO_ENABLED=false`.
The variables and the order of the switch are described under
[installation sign-in policy](../operate/configuration.md#installation-sign-in-policy).

| Setting | What ProPR refuses | What keeps working |
|---|---|---|
| `MEISTER_LOCAL_SIGN_IN_ENABLED=false` | ProPR refuses the password sign-in at `/login` and the local sign-in of every tenant, also of a tenant that allows local login, and checks no password. It changes no password and creates no account with a password. | Personal access tokens keep working. The bootstrap administrator keeps its password, which works again once the password sign-in is on. |
| `MEISTER_TENANT_SSO_ENABLED=false` | ProPR offers no identity provider of a tenant and refuses the sign-ins through these providers, also a sign-in that waits for the confirmation of its link. It refuses to create a provider or to save one as enabled. | ProPR keeps the providers, and tenant administrators can disable and delete them. The enabled providers sign people in again once the setting is on. |

A session that started before the change runs until it ends.

Without the password sign-in, platform administrators sign in through the identity provider for platform
administrators only. ProPR refuses to start without that provider and without a license that grants
`sso-authentication`, because no administrator could sign in. Personal access tokens continue to authenticate API
calls. Administrators can create them under **Settings → Personal Access Tokens** after signing in through SSO.

### The return address of a sign-in

A sign-in through an identity provider returns the access token in the URL fragment of a page of the user
interface. ProPR sends the browser only to a page on one of these origins: the origin of `MEISTER_PUBLIC_BASE_URL`, an
origin listed in `CORS_ORIGINS`, or, when `MEISTER_PUBLIC_BASE_URL` is not set, the origin the browser reached the API
at. In Development the local frontend origins on ports 3000 and 5173 qualify as well. The origins that the API accepts
for the Azure DevOps extension do not qualify. ProPR checks the page when the sign-in starts, where it answers `400`
with `return_url_not_allowed` for a page on another origin, and again at the callback.

## Automation credentials

Scripts and CI authenticate with a personal access token in the `X-User-Pat` header instead of a JWT.
A PAT carries exactly the permissions of the user it belongs to. Tokens are stored hashed. Administrators can create
PATs under Settings after signing in through SSO.

`MEISTER_PROVISIONED_USER_PAT_MAX_DAYS` can limit the lifetime of customer tokens from their creation time.
Authentication applies the limit to existing tokens as well as new ones. Platform administrator tokens and tokens
of accounts that were not provisioned are exempt. See
[personal access tokens of provisioned users](../operate/configuration.md#personal-access-tokens-of-provisioned-users).

An external application can use a tenant machine credential in the `X-Tenant-Machine-Token` header for client
lookup, review listing and result retrieval, review submission by coordinates, and client-scoped SCM and
AI connection operations. It can also list repository review targets, discover repositories through a
verified client connection, and create an inactive target for one repository. Target creation requires the
crawl configuration capability. The target's repository identity is stored as a canonical filter; an
identical request returns the existing target, while a different target for the same scope and project
returns a conflict. A platform administrator issues the credential with
`POST /admin/tenants/{tenantId}/machine-credentials`, lists metadata with `GET` on the same path, and
revokes it with `DELETE /admin/tenants/{tenantId}/machine-credentials/{id}`. Issuance returns the secret
once. ProPR stores only verification hashes and records issue and revoke events in tenant audit history.
These are direct API routes. The bundled frontend proxy exposes them with an `/api` prefix, as shown in
the [API reference](api.md#tenant-machine-credentials).
The credential has no user identity or administrator role. Each request checks its action against an
explicit allowlist and resolves current client ownership from the database. Revoked, expired, malformed,
and inactive-tenant credentials cannot authenticate.
Tenant machine callers can read a client's effective logical models and purpose routes after the current
ownership check. Logical-model override and purpose-route writes remain outside the machine allowlist.

## Access control

Access is scoped by tenant and by client.

- A **tenant administrator** manages their own tenant only: its memberships, client access, login
  policy, and identity providers. They hold administrator rights over every client in that tenant.
- A **tenant member** gets access to a client only through an explicit assignment. Membership alone
  grants nothing.
- A **platform administrator** is separate from tenant-local policy.

A platform administrator can create a tenant membership for an existing user with
`POST /admin/tenants/{tenantId}/memberships` and a JSON body containing `userId` and `role`.
The role is `TenantUser` or `TenantAdministrator`. An existing membership returns `409 Conflict`
without changing its role; update an existing role through the membership's `PATCH` endpoint.
Creating a local user account does not grant tenant access until a membership is assigned.

Every client-scoped operation is authorized against the specific client in the request, so access to
one client never confers access to another.

An assignment gives a user one of three roles on a client. Each role includes the rights of the roles
listed before it.

| Client role | Rights on the client |
|---|---|
| `ClientViewer` | The user reads the reviews, results, execution traces and pull-request views of the client, also through ProPR Lens and personal access tokens. A viewer starts, restarts and stops no review and changes nothing. |
| `ClientUser` | The user also starts and restarts reviews of the client. |
| `ClientAdministrator` | The user also manages the configuration of the client, stops running reviews, dismisses findings and blocks pull requests. A user who holds this role through a membership of the client can also complete an Azure DevOps pull request despite blocking branch policies with the merge endpoint of the PR view; a tenant administrator needs such a membership for it. |

## Platform administrator access to tenant content

A platform administrator reads the content of a tenant only during an elevation that covers the tenant or the
client the content belongs to. The content of a tenant is the text from its repositories and pull request
conversations and the answers of the AI about them. Without an elevation, a platform administrator reads the
metadata of every tenant: its clients and their configuration without secrets, the review jobs with their status,
times, sizes, finding counts, token and cost figures, the usage and budget figures, and the audit history of the
tenant.

The System tenant belongs to the installation, and its clients need no elevation. Every other client needs an
elevation, also when the platform administrator holds a role on it through a tenant membership or a client
assignment. The own [chat conversations](../concepts/chat.md#conversations) of a platform administrator need no
elevation: a platform administrator with a membership in the client uses them like every other member, and an
elevation opens no conversation of another user. Tenant administrators and tenant members read the content of their
clients through their roles, without an elevation. A tenant machine credential belongs to its tenant and holds no
platform administrator role. It reads the reviews of its tenant without an elevation, and ProPR writes no elevation
records for these reads.

Elevations are part of [multi-tenancy](editions.md#what-requires-a-commercial-license). An installation without
multi-tenancy uses the System tenant only.

### Elevations

A platform administrator starts an elevation for themselves on the page of a tenant or of one of its clients, or
with `POST /admin/elevations`. An elevation has a scope, a reason and a duration. The scope is the tenant or one of
its clients, and the reason is a text such as a ticket number. `MEISTER_PLATFORM_ADMIN_ELEVATION_MAX_MINUTES` sets
the longest duration, four hours by default; see
[the environment variable reference](../operate/configuration.md#platform-administrator-elevations).

An elevation ends at its expiry, and any platform administrator can end it earlier. While an elevation is active,
the management UI shows a banner with the remaining time on every page.

An elevation grants read access to the content of its scope. It also admits the comments that a platform
administrator writes on a pull request of its scope with an own personal source control token; see
[endpoints that write content](#endpoints-that-write-content). A platform administrator changes the other data of a
tenant under the same rules with and without an elevation.

ProPR records the start, the end or the expiry, and every content read of an elevation in the audit history of the
tenant, with the platform administrator, the scope and the reason. The record of a read also contains the request,
the client and the review job. ProPR writes the record before it sends the content. If ProPR cannot write the
record, it answers the request with `503` and sends no content.

Tenant administrators learn of an elevation in the **Audit history** section of their tenant, not by email.
Platform administrators read every elevation with its records on the **Elevations** page under **Administration**.
The endpoints behind both pages are described under
[platform administrator elevations](api.md#platform-administrator-elevations) and
[tenant audit history](api.md#tenant-audit-history) in the API reference.

### Endpoints that return content

If no elevation covers the client, ProPR answers a content request of a platform administrator with `403` and the
code `elevation_required`. The answer contains the identifiers of the tenant and the client. In place of the
refused content, the management UI offers to start an elevation for that client. ProPR answers `400` when a
content request of a platform administrator carries no readable client identifier or names `clientId` more than
once. It answers `404` when the client or the review job does not exist.

The routes below are the routes of the API; the bundled frontend proxy serves them under `/api`. The routes under
`/jobs` are aliases of the routes under `/reviewing/jobs`.

| Endpoint | Content |
|---|---|
| `GET /reviewing/jobs/{id}/result` | ProPR returns the summary and the findings of a review job. |
| `GET /reviewing/jobs/{id}/protocol` and `GET /reviewing/jobs/{id}/protocol/{protocolId}` | ProPR returns the protocol traces of a review job or a thread pass, with their events. |
| `GET /reviewing/jobs/{jobId}/files/{fileResultId}/diff` | ProPR returns the diff of a reviewed file. |
| `GET /reviewing/jobs/{id}/code-insights/findings` | ProPR returns the classification of the findings of a review job, with the reasons of their risk assessment. |
| `GET /reviewing/jobs/{jobId}/status`, `GET /reviews/{jobId}` and `GET /clients/{clientId}/reviewing/jobs/{jobId}/status` | ProPR returns the status of a review job with its result. |
| `GET /clients/{clientId}/reviewing/pr-view` | ProPR returns the reviews, summaries and thread memory of one pull request. |
| `GET /clients/{clientId}/review-archive/pull-requests/threads`, `.../files` and `.../file-diff` | ProPR returns the retained comment threads, files and diffs of a pull request. |
| `GET /clients/{clientId}/pull-requests/view` and `.../view/threads` | ProPR returns the overview with the description and the linked items and the conversation of a pull request, read from the source-control host or from the temporary copy. |
| `GET /clients/{clientId}/pull-requests/view/files` and `.../view/file-diff` | ProPR returns the changed files and the diff of a file of a pull request, read from the source-control host or from the temporary copy. |
| `GET /clients/{clientId}/pull-requests/view/revisions` | ProPR returns the commits or iterations of a pull request with their titles and authors, read from the source-control host or from the temporary copy. |
| `GET /admin/reviewing/thread-memory` and `GET /admin/thread-memory` | ProPR returns the thread memory of the client named in `clientId`. |
| `POST /clients/{clientId}/review-targets/overview` and `GET /clients/{clientId}/review-targets/{targetId}/open-reviews` | ProPR returns the open pull requests with their titles and authors, read from the source-control host. |
| `GET /admin/clients/{clientId}/procursor/sources/{sourceId}/token-usage/events` and `GET /admin/clients/{clientId}/procursor/token-usage/export` | ProPR returns the ProCursor usage events with the paths of the indexed sources. |

`GET /clients/{clientId}/pull-requests/view/state` returns the revision of a pull request and the number of its
threads and comments, without content. For a platform administrator without an elevation, ProPR takes the state from
the temporary copy and does not read the source-control host. `POST /clients/{clientId}/pull-requests/view/refresh`
reads the host again, so ProPR refuses it to a platform administrator without an elevation with `403` and the code
`elevation_required`. Both endpoints return no content, and ProPR records no read for them. `GET` and
`PUT /clients/{clientId}/pull-requests/view/review-marks` read and change the reviewed marks of the caller and return no
content of the pull request. The status of a mark tells whether a file changed since the head commit of the mark, so
ProPR reads no source-control host for the marks of a platform administrator, also during an elevation, and records no
read for them. The marks of a platform administrator at earlier head commits are outdated, and a change of the marks
accepts only the head commit of the temporary copy.

### Endpoints that write content

The comment endpoints and the vote, merge, close, reopen, ready and draft endpoints of the PR view write to the source-control host of
a client with the [personal source control token](../concepts/personal-tokens.md) of the caller. ProPR refuses them to a platform
administrator without an elevation that covers the client with `403` and the code `elevation_required`. Under an
elevation, ProPR records the request in the audit history of the tenant with the event type `elevation.content_write`
before it sends the write to the host. The record contains the request, the client and the pull request with its
provider, host, repository and number, not the text of a comment, of a change request or of a merge message. If ProPR cannot write the
record, it answers `503` and sends nothing to the host. The record stands for the request, so it also exists when the
host refuses the write; the outcome is in the application log.

| Endpoint | Write |
|---|---|
| `POST /clients/{clientId}/pull-requests/view/comments` | ProPR posts a general comment on a pull request. |
| `POST /clients/{clientId}/pull-requests/view/comments/replies` | ProPR posts a reply to a thread of a pull request. |
| `PUT /clients/{clientId}/pull-requests/view/comments/status` | ProPR changes the status of a thread of a pull request. |
| `PUT /clients/{clientId}/pull-requests/view/comments/own` | ProPR changes the text of a comment of the caller on a pull request. |
| `DELETE /clients/{clientId}/pull-requests/view/comments/own` | ProPR deletes a comment of the caller on a pull request. |
| `POST /clients/{clientId}/pull-requests/view/review-drafts` and `PUT /clients/{clientId}/pull-requests/view/review-drafts/{draftId}` | ProPR stores a draft of the review of the caller and sends nothing to the host. |
| `POST /clients/{clientId}/pull-requests/view/review-drafts/{draftId}/post` | ProPR posts one draft of the caller. |
| `POST /clients/{clientId}/pull-requests/view/review-drafts/submit` | ProPR posts the drafts of the caller on a pull request. One record covers all of them. |
| `PUT /clients/{clientId}/pull-requests/view/vote` | ProPR casts a vote of the caller on a pull request. The answer holds the readiness after the vote, which ProPR records as a content read like the answer of `action-access`. The answer holds no readiness when the read after the vote fails or when the elevation ended during the vote. When ProPR cannot write the record of the read, it answers `503`, although the provider recorded the vote. |
| `POST /clients/{clientId}/pull-requests/view/merge` | ProPR merges a pull request with the token of the caller. ProPR records the readiness of the answer and the reasons that block a refused merge as a content read, as for a vote. When the elevation ended during the merge, or ProPR cannot write the record of the read, the refusal holds no such reasons. A platform administrator cannot bypass Azure DevOps branch policies, also not with a membership of the client or under an elevation, and receives the code `bypass_role`. |
| `POST /clients/{clientId}/pull-requests/view/close` | ProPR closes a pull request, or abandons it on Azure DevOps, with the token of the caller. ProPR records the readiness of the answer as a content read, as for a vote. |
| `POST /clients/{clientId}/pull-requests/view/reopen` | ProPR reopens a pull request, or reactivates it on Azure DevOps, with the token of the caller. ProPR records the readiness of the answer as a content read, as for a vote. |
| `POST /clients/{clientId}/pull-requests/view/ready` | ProPR publishes a draft with the token of the caller. ProPR records the readiness of the answer as a content read, as for a vote. |
| `POST /clients/{clientId}/pull-requests/view/draft` | ProPR converts a pull request to a draft with the token of the caller. ProPR records the readiness of the answer as a content read, as for a vote. |

`GET /clients/{clientId}/pull-requests/view/review-drafts` returns the drafts of the caller, which can quote code, so ProPR treats them as content. Both `DELETE`
endpoints of the drafts return no content, and ProPR records nothing for them.

`GET /clients/{clientId}/pull-requests/view/comment-access` returns whether the caller can comment and the label and
account of the token, without content. A platform administrator without an elevation for the client receives the code
`elevation_required` in the answer.

`GET /clients/{clientId}/pull-requests/view/action-access` returns the votes and the actions that are available to the
caller, and the readiness of the pull request: the reviewers and their votes, the reasons that block the merge, and the merge options. ProPR
reads the readiness with the source control connection of the client, never with the personal token of the caller.
The readiness holds no title, description, comment or code, but it can hold text of the provider, such as the message
of a failed Azure DevOps merge, so ProPR treats it as content. A platform administrator without an elevation for the
client receives the code `elevation_required` and no readiness, and ProPR reads no source-control host for the answer.
Under an elevation, ProPR records the read in the audit history of the tenant like the other content reads of the PR
view, and answers `503` without the readiness when it cannot write the record.

### Endpoints that span several clients

ProPR answers a platform administrator at these endpoints with the metadata of every client and limits the content to
the clients whose content the administrator may read:

| Endpoint | Answer to a platform administrator |
|---|---|
| `GET /reviewing/jobs` and `GET /reviewing/jobs/pull-requests` | ProPR lists every review job. For a client that needs an elevation, it withholds the title of the pull request, the excerpt of the summary and the error message, and marks the item with `contentWithheld`. |
| `GET /reviewing/jobs/{id}` | ProPR returns the details of the review job with its token breakdown and its cost. For a client that needs an elevation, it withholds the summary and the error message. |
| `GET /admin/runners` and `GET /admin/runners/{tenantId}` | ProPR lists the runners with the reviews each one runs. For a client that needs an elevation, it withholds the title of the pull request and marks the review with `contentWithheld`. |
| `GET /code-quality/findings`, `GET /code-quality/hotspots`, `GET /reviewer-performance/findings` and `GET /reviewer-performance/misses` | ProPR answers with the findings and files of the clients whose content the administrator may read. A request that names another client in `clientId` is refused with `elevation_required`. |
| `GET /code-quality/concentration` | ProPR limits the ranking by file to the clients whose content the administrator may read. The rankings by client, repository, pull request and job cover every client. |

ProPR records a read through these endpoints under an elevation like every other content read. The endpoints
outside the tables of this section return metadata or no data of a tenant.

### Data requests of a customer

A platform administrator carries out the data requests of a customer without an elevation: the export of a tenant
with `GET /admin/tenants/{tenantId}/export`, the deletion of a tenant with `DELETE /admin/tenants/{tenantId}` and
the erasure of an identity with `POST /admin/tenants/{tenantId}/identity-erasures`. ProPR records these requests as
described on [tenant data](../operate/tenant-data.md).

## Tenant isolation of AI credentials

An AI connection belongs either to a tenant or to one of that tenant's clients. Logical models
reference a connection by id, and a tenant-level entry resolves for every client in that tenant, so a
connection can be shared inside a tenant.

A reference that crosses tenants is always refused, and it is checked twice: when the reference is saved,
and again at review time before the credential is handed to a provider. One tenant's credentials, quota,
and egress path can never be used by another. If either side's owning tenant cannot be established, the
reference is refused, not treated as unrestricted.

## Auditing

Changes to a tenant's AI provider configuration are recorded with who made them. Provider connection
operations, webhook deliveries, and review decisions are all stored and inspectable from the management
UI.

Changes to user accounts go to the application log as events with an `AuditEvent` property. A platform
administrator's changes are written as `user.disabled`, `user.reenabled` and `user.deleted`. A sign-in through
the identity provider for platform administrators is written as `user.signed_in`, and a refused one as a
blocked `user.signed_in` with its reason. Every grant and every removal of platform administrator rights by
that sign-in is written as `user.platform_admin_granted` or `user.platform_admin_revoked`.

A sign-in through the identity provider for provisioned users is written as `user.signed_in` with the method
`provisioned_identity_provider`, and a refused one as a blocked `user.signed_in` with its reason. The provisioning of a
user is written as `user.provisioned` with the acting user ID, the internal account ID and the configured issuer.
This provisioning event excludes the email-derived username and the external identity subject. When ProPR disables
or enables a provisioned account for its memberships, it writes `user.disabled` with the reason `no_membership` or
`user.reenabled` with the reason `membership`. The changes of memberships and client access are in the audit history
of the tenant.

When a user stores or replaces a [personal source control token](../concepts/personal-tokens.md), ProPR writes
`user.scm_token_stored` with the user ID, the token ID, the provider, the host, the organization and whether the
token replaced a stored one. A deleted token is written as `user.scm_token_deleted`. Neither event contains the
token.

A [comment of a user](../concepts/pull-requests.md#comments-of-users) on a pull request is written as
`user.scm_comment_posted`, a reply as `user.scm_comment_replied`, a status change of a thread as
`user.scm_thread_status_changed`, an edit of an own comment as `user.scm_comment_edited` and the deletion of an own
comment as `user.scm_comment_deleted`, each with the user ID, the client ID, the token ID, the provider, the host, the
repository, the number of the pull request, the thread and the comment ID. A refused write is written as
`user.scm_comment_refused` with the action, the code of the refusal and, for an edit or a deletion, the comment ID.
None of these events contains the text of the comment or the token.

A [vote of a user](../concepts/pull-requests.md#votes-on-pull-requests) is written as `user.scm_pull_request_voted` with
the user ID, the client ID, the token ID, the provider, the host, the repository, the number of the pull request, the
vote and the head commit. A refused vote is written as `user.scm_pull_request_action_refused` with the action and the
code of the refusal. Neither event contains the text of a change request or the token.

A [merge of a user](../concepts/pull-requests.md#merge-of-pull-requests) is written as `user.scm_pull_request_merged`
with the same identifiers as a vote, the head commit, the merge strategy, the requested squash, deletion of the source
branch and completion of work items, whether the request bypassed branch policies, and the outcome `merged` or
`queued`. A refused
merge is written as `user.scm_pull_request_action_refused` with the action `merge`. Neither event contains the message
of the merge commit, the reason of a bypass or the token.

A [close or reopening of a user](../concepts/pull-requests.md#close-and-reopening-of-pull-requests) is written as
`user.scm_pull_request_closed` or `user.scm_pull_request_reopened` with the same identifiers as a vote and the outcome
`closed` or `reopened`. A refused close or reopening is written as `user.scm_pull_request_action_refused` with the action
`close` or `reopen`. None of these events contains the token.

A [publishing of a draft or a conversion to a draft](../concepts/pull-requests.md#draft-state-of-pull-requests) is
written as `user.scm_pull_request_ready` or `user.scm_pull_request_drafted` with the same identifiers as a vote and the
outcome `ready` or `drafted`. A refused publishing or conversion is written as `user.scm_pull_request_action_refused`
with the action `ready` or `draft`. None of these events contains the token or the title of the pull request.

A user's deletion of an own [chat conversation](../concepts/chat.md#conversations) is written as
`user.chat_conversation_deleted` with the user ID, the client ID and the conversation ID. The event contains neither
the title nor a message.

The end of a [chat turn](../concepts/chat.md#execution-of-turns) is written as `user.chat_turn_completed` with the user
ID, the client ID, the conversation ID, the turn ID, the ID of the AI connection, the ID of the configured model, the
outcome (`completed`, `stopped` or `failed`), the numbers of model calls, tool calls and refused tool calls, the tokens,
the estimated cost, and the host and the provider ID of each repository whose data the tool results of the conversation
hold. A ProCursor source is listed as `procursor:` with the ID of the source. An administrator can trace with it which
repository data went to which AI connection. When a user stops a turn that still waits in the queue, ProPR writes the
event with the outcome `stopped`. When a run called the model and lost the turn, for example because the user deleted
the conversation, ProPR writes the event with the outcome `lost`. If another instance continues the turn, it writes the
event again at the end. The event contains no message, no path, no tool result and no pull request number.

A bypass of Azure DevOps branch policies is also written to the audit history of the tenant as
`pull_request.policy_bypass`, with the user, the client, the pull request, the head commit and the reason. ProPR writes
the entry before it sends the completion to Azure DevOps. If ProPR cannot write the entry, it answers `503` with the code
`audit_unavailable` and sends nothing. The entry stands for the request, so it also exists when Azure DevOps refuses the
completion; the outcome is in the application log.

The audit history of a tenant also records the elevations of platform administrators, every content read and every
comment, vote, merge, close, reopen, ready and draft request under them; see [platform administrator access to tenant content](#platform-administrator-access-to-tenant-content).

## Browser extension sign-in

ProPR Lens signs in through the ProPR website. The extension opens the authorization endpoint of the installation in
a browser sign-in window. If the browser has no website session, the user signs in to the website first. Unless a
consent is already in place, the user then approves access on the consent page; while the consent is in place, ProPR
answers later sign-ins without showing the page. ProPR sends a one-time authorization code to the registered callback
of the extension, and the extension exchanges the code and its PKCE S256 verifier for an access token that is valid for
15 minutes. The extension receives no refresh token. A code expires after 60 seconds and a pending consent request after
ten minutes, and ProPR accepts each of them once.

ProPR sends codes and errors only to the callbacks configured in `MEISTER_EXTENSION_AUTH_REDIRECT_URIS`, compared
exactly. The callback URL contains the code, the state of the request and the issuer of the installation. During the
sign-in window, the browser sends the HttpOnly session cookie of the website to the authorization endpoint, and ProPR
finds the website session of a silent renewal through this cookie. The API calls of the extension carry no cookies, and
the CORS policy for extension origins does not allow credentials. ProPR redacts authorization codes, code verifiers,
access tokens and pending consent requests in its logs.

ProPR opens the consent page on the origin of `MEISTER_PUBLIC_BASE_URL`, or on the origin of the issuer when that
variable is not set. For a separately hosted frontend, the extension passes the origin of that frontend in the
`ui_origin` parameter. ProPR accepts that origin when it uses HTTPS and the website sign-in trusts it, for example
because it is listed in `CORS_ORIGINS`. Otherwise ProPR refuses the request before the sign-in starts.

An extension access token has the audience `propr-lens` and the configured issuer. On every request with such a token,
ProPR checks that the account is enabled and that the consent grant and the website session the token was issued for
are still active. ProPR accepts the token for a fixed set of review actions: reading the signed-in account, resolving a
pull request, reading the pull request view, review jobs, their results and code-quality findings and hotspots, requesting,
restarting and stopping reviews, and dismissing findings. ProPR answers any other request with such a token with `403`.
The client roles of the user, licensing and the elevation rules for platform administrators apply as they do on the
website. Website logout, the expiry of the website session, a disabled account and a revoked consent each end extension
access at the next request. A token exchange counts as website activity and renews the idle timeout of the website
session.

Under Settings → Connected applications, a user sees the applications that have access and can revoke that access.
Revoking it signs the application out of this account in every browser, and the website session stays signed in. A
consent covers one version of the permissions of the extension. When a ProPR release changes those permissions, ProPR
asks for consent again, and the new consent replaces the earlier one.
