# Personal source control tokens

A user stores a personal access token so that ProPR can act with the user's own account at a source control host.
Each token belongs to one user and covers one organization on one host. A user can store several tokens, for
example one for each organization in which the user works.

## Hosts and organizations

ProPR offers a host and an organization for a personal token when one of the user's clients has an active source
control connection to that host and an enabled organization scope for that organization. The tenant of the client
must permit personal tokens; see [the tenant setting](#tenant-setting). A platform administrator can store a token
for every organization of every active client.

ProPR sends a token only to the host of the organization that the token covers.

## Storing a token

1. Open **Settings → Source control accounts** and select **Add token**.
2. Select the host and the organization.
3. Enter a label and the personal access token.
4. Select **Check token**. ProPR signs in to the host with the token, shows the account that the token belongs to,
   and lists the repositories of the organization that the token reaches.
5. Choose **Every repository of the organization**, or choose **Selected repositories** and select them.
6. Select **Save**.

ProPR checks the token with the host again when it saves the token. ProPR refuses the token if the host rejects it
or if the token cannot list the repositories of the organization, and the dialog shows the reason that the host
gave. If ProPR cannot reach the host, the dialog says so, and ProPR does not store the token.

On GitHub, GitLab and Forgejo, a client can cover a user account as its organization. For such an organization, the
check lists the repositories of that user that the token reaches: on GitHub the public repositories of the user and
the private ones on which the account of the token collaborates, on GitLab and Forgejo the repositories of the user
that the account of the token can see.

The token needs read access to the account and to the repositories of the organization:

| Provider | Token access |
|---|---|
| Azure DevOps | A personal access token of the organization with **Code (Read)** and **Project and Team (Read)**. |
| GitHub | A fine-grained token whose resource owner is the organization, with read access to repository metadata, or a classic token with the `repo` scope. |
| GitLab | A personal access token with the `read_api` scope. |
| Forgejo | An access token with the `read:user`, `read:organization` and `read:repository` scopes. |

ProPR uses a stored token to post, edit and delete the user's
[comments on pull requests](pull-requests.md#comments-of-users), to cast the user's
[votes](pull-requests.md#votes-on-pull-requests), and to [merge](pull-requests.md#merge-of-pull-requests),
[close and reopen](pull-requests.md#close-and-reopening-of-pull-requests) pull requests, to
[publish them and convert them to drafts](pull-requests.md#draft-state-of-pull-requests).
For comments, the token and the account need write access:

| Provider | Token access for comments |
|---|---|
| Azure DevOps | The scope **Code (Read & write)**, and the permission **Contribute to pull requests** on the repository for the account. |
| GitHub | A fine-grained token with **Pull requests** read and write, and **Contents** read and write to resolve and reopen review threads, or a classic token with the `repo` scope. |
| GitLab | The `api` scope. Resolving a discussion needs the Developer role or a higher role on the project, or authorship of the merge request. |
| Forgejo | The `write:issue` scope for general comments, for replies to a comment without a line, for edits and for the deletion of a comment without a line, and the `write:repository` scope for comments on lines, for replies on a line and for the deletion of a comment on a line. |

For votes, the token and the account need the following access:

| Provider | Token access for votes |
|---|---|
| Azure DevOps | The scope **Code (Read & write)**, and the permission **Contribute to pull requests** on the repository for the account. |
| GitHub | A fine-grained token with **Pull requests** read and write, or a classic token with the `repo` scope. |
| GitLab | The `api` scope. Approving and requesting changes need an account that may approve the merge request, which is the Developer role or a higher role on GitLab Free. |
| Forgejo | The `write:repository` scope, and an account that can review in the repository. |

For merges, the token and the account need the following access:

| Provider | Token access for merges |
|---|---|
| Azure DevOps | The scope **Code (Read & write)**, and the permission **Contribute** on the repository for the account. A completion despite blocking branch policies also needs the permission **Bypass policies when completing pull requests**. |
| GitHub | A fine-grained token with **Contents** read and write, which also covers the deletion of the source branch, or a classic token with the `repo` scope. The account must be allowed to merge into the target branch. |
| GitLab | The `api` scope, and an account that the setting **Allowed to merge** of the target branch admits. A merge that keeps the source branch can first clear the option **Delete source branch** of the merge request, which needs an account that may edit the merge request. |
| Forgejo | The `write:repository` scope, and an account with write access to the code or a place on the merge whitelist of a protected target branch. |

For closing, reopening, publishing and the conversion to a draft, the token and the account need the following access:

| Provider | Token access for closing, reopening and the draft state |
|---|---|
| Azure DevOps | The scope **Code (Read & write)**, and an account that may edit the pull request, such as its creator or an account with the permission **Contribute** on the repository. |
| GitHub | A fine-grained token with **Pull requests** read and write, or a classic token with the `repo` scope. |
| GitLab | The `api` scope, and an account that may edit the merge request: its author or an account with the Developer role or a higher role. |
| Forgejo | The `write:repository` scope, and an account that wrote the pull request or may write pull requests of the repository. Publishing and the conversion to a draft change the title of the pull request. |

When the provider refuses a stored token, ProPR records the refusal on the token, as a failed verification does. The
next comment, vote or action uses another token of the user that covers the pull request, when the user stored one.
GitLab answers a refused approval, merge, close, reopening or change of the draft state with the same status as a refused token, so ProPR reports a missing
permission of the account there and keeps the token usable.

## Changing, verifying and deleting a token

**Change** opens the token with its host and organization fixed. A user can change the label and the repository
selection, and can enter a replacement token. ProPR keeps the stored token when the replacement field stays empty.
**Load repositories** lists the repositories that the stored token reaches. ProPR saves a change only if the stored
token is still the token that ProPR checked for the change. If the token was replaced in another window in the
meantime, ProPR refuses the change, and the user checks the token again before saving.

**Verify** asks the host again whether it accepts the token. If the host refuses the token, ProPR keeps the token
and shows the answer of the host below it, until a later verification succeeds or the user replaces the token. If
ProPR cannot reach the host, the page shows this above the list, and the token keeps its earlier verification result.
A verification changes only its result, so a label or repository selection saved while the host answered stays as
saved.

**Delete** removes the token. A user can delete a token at any time, also after the tenant has turned personal
tokens off.

## Storage of the tokens

ProPR encrypts each token with the [encryption key ring](../reference/security.md#the-encryption-key-ring) of the
installation, under a purpose that is bound to the user who stored the token. The API never returns a token. The
settings page shows the label, the host, the organization, the account and the repositories of each token.

When a user account is deleted, ProPR deletes the tokens of that account.

ProPR writes an `AuditEvent` to the application log for each stored, replaced and deleted token; see
[auditing](../reference/security.md#auditing).

## Tenant setting

A tenant administrator turns personal tokens on or off for the clients of a tenant under
**Tenant → Compliance → Personal source control tokens**. Personal tokens are on for every tenant until an
administrator turns them off.

While the setting is off, ProPR does not offer the hosts and organizations of the clients of this tenant for new
tokens, and it does not send tokens that users already stored for them to the host. Users can still delete these
tokens. The same holds for a token whose organization no client of the user covers any more, for example after the
user lost access to the client or an administrator removed the organization scope.

A client of another tenant can cover the same host and organization. If that tenant permits personal tokens, a user
who can access that client can still store a token for the organization, and ProPR keeps sending a stored token for
it to the host.
