# Pull requests

The **Pull Requests** tab lists the pull requests of every client you can access. ProPR lists all pull
requests of the repositories that a client administrator selected for each client, in every state, with the
build status, the votes of the reviewers and the latest ProPR review. A platform administrator sees the
pull requests of the clients of the System tenant and of the clients that an active elevation covers.
From the list you start and stop reviews, and merge or close several pull requests in one batch with a license that
includes [pull request actions](#license-of-comments-and-pull-request-actions).

## Repositories of a client

A client administrator selects the repositories of the list on the **Pull Request List** page of a
source control connection of the client. The page offers the repositories of an enabled scope of the
connection. For Azure DevOps, a scope names an organization, and you choose a project first. For GitHub,
GitLab and Forgejo, a scope names an owner, and the page offers the repositories of that owner; a scope
of the type `repository` offers its one repository. A repository of an Azure DevOps scope of the type
`repository` cannot be selected.

The list contains the pull requests of the selected repositories, including pull requests that no crawl
configuration or webhook configuration reviews. A connection without a selection adds no pull request
to the list, and when no repository of a client is selected, the tab says so and links to the
connection settings. When you remove a repository from the selection, disable its scope or deactivate
its connection, the repository leaves the list at the next refresh. A personal source control token
adds no repository to the list.

## Refresh of the list

ProPR keeps the pull requests in an index and answers the list from the index. When you open the tab,
ProPR refreshes every repository whose last refresh is more than two minutes old. The tab shows
**Reading pull requests…** while a refresh of a client runs on any ProPR instance and updates the list
when the refresh has completed. ProPR reads the selection of a client again at most every ten minutes
and right after a change of the selection.

**Refresh** makes every repository of the shown clients due at once. ProPR accepts a forced refresh of
a client once every 30 seconds. For each client that ProPR refused, the tab names the time when the
next forced refresh is possible. When you force a refresh while a refresh of the same client runs, ProPR
refreshes the client again after the running refresh has completed.

When a source control host limits the rate of requests, for example with HTTP 429 or the Azure DevOps
error TF400733, ProPR stops the refresh and reads no repository of that connection until the time that the
host names in its `Retry-After` header, at most one hour later. Without such a header, ProPR waits five
minutes. **Refresh** does not shorten this wait, and the failure of the repository names the time.

The list contains the pull requests that changed in the last 30 days, in every state. An open pull
request that nobody changed for longer stays out of the list, and ProPR reads neither its build status nor
its votes. The first refresh of a repository reads the pull requests of the last 30 days, and each later
refresh reads the pull requests that changed since the previous refresh. A pull request becomes due for
removal from the index 30 days after its last change. So do all pull requests of a repository whose last refresh without a failure, or its first
listing when no refresh succeeded, lies more than 30 days back, for example because nobody opened the tab;
the next refresh then reads the repository like a first refresh. Each ProPR instance removes the pull
requests that are due when it starts and then every hour, also when nobody opens the tab, and a refresh
removes those of its repository. A run skips a repository while a refresh of it runs, and a failed run
leaves the pull requests for the next one, so removal can come later than the hour after they became due.
`PULL_REQUEST_INDEX_HISTORY_DAYS` sets all these periods, see the
[configuration reference](../operate/configuration.md#pull-requests).

A refresh of a repository reads no further page once it has read 2,000 pull requests. GitHub, GitLab and
Forgejo list the pull requests newest change first. When more than 2,000 pull requests of a repository
changed since the previous refresh, ProPR reads the pull requests with the oldest of these changes only
when they change again. A first refresh that finds more than 2,000 open pull requests reads the open
pull requests with the oldest changes only when they change again. Azure DevOps lists every active pull
request before the completed and abandoned ones, so ProPR reads no completed or abandoned pull request
of a repository with more than 2,000 active pull requests.

## Build status and votes

ProPR reads the build status and the votes of an open pull request when its head commit or its update
time changes. The pull request stays due until a read for this head commit and update time has
succeeded. After a push, the list shows no build for the pull request until the read for the new head
commit has succeeded. While a build runs, ProPR reads the build status again on every refresh,
including a forced one. A pull request that changed in the last 30 minutes and shows no build is read
again on every refresh as well, because CI reports a new build a while after the push. Azure DevOps reports no update time for an active
pull request, so the time when ProPR first listed the current head commit counts as a change too.

CI can run a build again for the same head commit. ProPR therefore reads a succeeded or failed build of
an open pull request again every 30 minutes, until seven days after the last change of the pull request. A
forced refresh does not shorten these 30 minutes.

One refresh reads the build status and the votes of at most 50 pull requests of a repository. Changed
pull requests come first, then running builds and recent pushes without a build, then the succeeded and
failed builds that ProPR reads again. Within each of these groups, the pull request whose details ProPR
requested longest ago comes first, and the remaining pull requests follow in the next refreshes.

Azure DevOps lists the votes together with the pull request, so ProPR updates the votes of an Azure
DevOps pull request on every refresh.

| Provider | Build status | Votes |
|---|---|---|
| Azure DevOps | ProPR combines the build policies and the statuses of the pull request. | ProPR shows the vote of each reviewer, including approvals with suggestions and waiting for the author. |
| GitHub | ProPR combines the commit statuses and the check runs of the head commit. A GitHub App installation without permission to read checks shows the commit statuses alone. | The latest approval or change request of each reviewer counts. A requested reviewer without a review has not voted. |
| GitLab | ProPR shows the state of the head pipeline. | Approvals and requested changes count. |
| Forgejo | ProPR combines the commit statuses of the head commit. A status with the state `warning` counts as failed. | The latest approval or change request of each reviewer counts. A dismissed review does not count. |

A failed, cancelled or timed-out check makes the build status **Build failed**. A queued or running
check makes it **Build running**, unless another check failed. The **Votes** column combines the votes:
a change request outweighs waiting for the author, and waiting for the author outweighs an approval.
The tooltip of the column lists every reviewer with the vote.

For merged and closed pull requests on GitHub, GitLab and Forgejo, the list shows the votes that ProPR
read while the pull request was open.

## Pull requests of several clients

When several of your clients reach the same pull request, the list shows the pull request once, and the
row names the number of clients. The state, the build status and the votes come from the client whose
refresh read the most recent change of the pull request. **ProPR review** shows the latest review job of
the pull request in any of these clients. **PR View** opens the pull request in the first of these
clients in which you can read reviews. The view offers the other clients in a selector, and its
**Reviews** tab lists the review jobs of the pull request in every client that you can read, each with
its client.

## PR view

The PR view shows one pull request through one of your clients. Reviewers read the discussion of the pull
request there next to the findings of ProPR, without switching to the provider. The **Conversation** tab
shows the description with its linked work items or issues, followed by the general comments, the review
summaries and the comment threads on files, ordered by the time each thread started. ProPR shows the
classification and the risk of its own comments as labels. On Azure DevOps and GitLab, votes, pushes and
other events of the pull request appear in a collapsed activity group. Filters narrow the conversation to
open or resolved threads, to the comments of ProPR, of people or of one person, and to the threads of one
file or folder. The location of a file thread opens the file at the commented line in the **Changes** tab.

The **Changes** tab shows the changed files of the pull request with their diffs and the comment threads at
their lines. It shows every change of the pull request, the changes since the last completed ProPR review, the
changes since the commit at which you last marked files as reviewed, or the changes since an earlier commit or
Azure DevOps iteration. It offers to load new commits that arrive while the view is open.

The Changes tab colours the code of the diffs in the language of each file. It shows a changed Markdown file,
such as a README, as rendered text with the added and removed words marked, because a change of a text is easier
to judge in its rendered form. ProPR renders each changed part of the file on its own, so Markdown that starts
before a part, such as a long list, can look different in the whole file. The header of the file switches to the
rendered text after the change or to the diff of the Markdown source, and the comment threads of the file stand
below the rendered text.

A suggested change in a comment stands in a box of its own. A person writes it as a `suggestion` code block on
the provider, and ProPR appends one to a finding when it has a fix. The box shows the change as a diff against the
commented lines when the Changes tab shows those lines in the diff of the file. In the Conversation tab, for lines
outside the shown diff and for a fix of ProPR in the language of the file, the box shows the suggested code.

You mark a file as reviewed with its checkbox in the file tree or in the file header. ProPR keeps the marks of
each person per client and pull request, and the Changes tab shows a reviewed file as its header alone. When a
later commit changes a reviewed file, ProPR labels the file as changed since your review, and the marks of the
other files stay valid.

The **Commits** tab lists the commits of the pull request in the order of the provider, each with its message, its
author, its date and a link to the commit on the provider. When you select a commit, the tab shows the files that the
commit changes against its first parent, with their diffs, in the same file tree and diff view as the Changes tab. The
address of the view keeps the selected commit, so a link opens the same commit. You comment on lines in the Changes
tab, because the providers anchor a comment on a line of the diff of the pull request.

The **Reviews** tab lists the review jobs and the thread passes of the pull request with their tokens and their cost.
**Protocol ↗** on a row opens the job protocol. A review records its protocol when it reaches its first file. A queued,
running or held review keeps the link, and the job protocol shows the protocol once the review has written it. A review
that ended before its first file, for example a review that a user stopped while it was queued, recorded no protocol.
Its row shows **No protocol** and **Details ↗**. **Details ↗** opens the job page, which shows the status of the review,
the reason for a refusal and the error message of a failed review, and offers **Restart review** for a failed or refused
review. A thread pass records its
protocol when it evaluates its first thread, and its row shows **No protocol** when the pass ended before that.

ProPR reads the conversation, the changes and the commits from the provider with the source control connection of the
client, when a crawl configuration or a webhook configuration of the client covers the repository, or when the
repository is selected for the list. ProPR keeps each read as a temporary copy, so several people who view the same pull request
cause one read of the provider. While the view is open, ProPR checks the pull request for changes and shows
new comments without a reload. **Refresh** reads the provider at once. When ProPR cannot read the provider,
the Conversation tab shows the threads that ProPR retained from its reviews of the pull request, and the
Changes tab shows the retained diffs, each together with the reason. Retained threads can lack the comments
that were written after the last review. ProPR retains no commits, so the Commits tab then shows the reason
alone.

Images in comments load from the provider with your own access to it. An image that you cannot open on the
provider shows its alternative text.

The list shows what the index holds about many pull requests. The PR view reads the content of one pull
request in one client. A pull request that was opened after the last refresh of the list is not yet known
to ProPR in that client, and the view offers to refresh the list.

## Comments of users

In the Conversation tab of the PR view, a user writes a general comment with **Add comment**, answers a thread
with **Reply**, and resolves, reopens or sets the status of a thread. ProPR sends each of these writes with the user's
[personal source control token](personal-tokens.md), so the comment appears under the user's own account at the
provider. ProPR sends the text unchanged and does not mark it as a comment of ProPR. The row below the title of the
pull request shows the account that ProPR writes with. A click on the account shows the token and what limits the user
on this pull request. When the user cannot comment, it shows the reason, with a link to the source control accounts of
the user's settings when a token is missing or refused.

The token must belong to another account than the one with which ProPR posts in the client. Otherwise the comments and
votes of the user could not be told apart from those of ProPR, so ProPR refuses to write with the token.

In the Changes tab, a user comments on a line of a diff with the button at its line number, or on selected code with
the button that appears after the selection or with the context menu of the selection. ProPR posts the comment as a
new thread on that line at the newest commit of the pull request, with the same token. A comment on selected code quotes the selection. Azure DevOps and GitHub anchor
a comment on several lines on all of them, and GitLab and Forgejo anchor it on the last selected line. The Changes tab
takes comments on lines when it shows all changes, not a comparison with an earlier commit.

In both tabs, **Edit** and **Delete** appear on the comments of the account of the user's token, and ProPR edits or
deletes such a comment at the provider with the same token. ProPR deletes no review summary, and it edits no review
summary on Forgejo, because Forgejo offers no API to change the text of a submitted review.

A user can comment when the user holds the `ClientUser` role or a higher role in the client of the request, when
ProPR can read the pull request with the source control connection of that client, when the tenant of the client
permits personal tokens, and when the user stored a token for the organization of the pull request that covers its
repository. On GitLab, a token for a group also covers the projects of its subgroups. ProPR refuses a token of the
account that the source control connection of the client uses, because the PR view shows the comments of that account
as comments of ProPR.

ProPR takes the thread of a reply or a status change from the conversation that it reads with the connection of the
client, so a request reaches only the threads of the pull request that the PR view shows. The providers differ in
what a reply and a status are:

| Provider | Reply | Status of a thread |
|---|---|---|
| Azure DevOps | A comment in the thread. | Every status of Azure DevOps. |
| GitHub | A reply in the review thread. The reply to a general comment or to a review summary is a new comment that quotes the answered one. | Resolved or open, for a review thread. |
| GitLab | A note in the discussion. | Resolved or open, for a resolvable discussion. |
| Forgejo | A review comment on the same line, for a thread on a line. The reply to a comment without a line is an issue comment that opens with a quote of the answered comment. | None. Forgejo offers no API to resolve a conversation. |

A reply that quotes the answered comment appears as a thread of its own in the conversation.
After a write, ProPR reads the conversation from the provider again, so the PR view of every user shows the comment
at the next check for changes. ProPR records each write and each refused write in the application log, without the
text and without the token; see [auditing](../reference/security.md#auditing).

### Drafts of a review

A user posts a comment at once or collects several comments in a review, as on GitHub and GitLab. **Start a review**
stores the first general comment, reply or comment on a line as a draft. While the review holds a draft, further
comments join the review, and **Post now** still posts a single comment at once. The drafts appear at the place of
their comment, and a bar in the header of the PR view gives their number. ProPR stores the drafts, so the review
continues in another browser. Other users, administrators and the provider do not see the drafts.

**Submit review** lists the drafts and posts them one after the other with the personal token of the user. The provider
notifies the other participants for each comment, because ProPR sends each draft as a comment of its own. The user can
choose a vote in the same dialog. ProPR casts the vote after it has posted every draft, and it casts no vote when a
draft stays in the review. A vote that needs a text, such as a change request on GitHub, opens its own dialog after the
drafts are posted. ProPR posts the drafts that the dialog lists. A draft that the user added in another window meanwhile
stays in the review. A posted comment stays when ProPR cannot post a later one.

A draft stays in the review with the reason when ProPR or the provider refuses it. Two reasons need a decision of the
user:

- **The lines changed.** After new commits, ProPR posts a comment on lines when the commits left its lines unchanged,
  also when the lines moved. For changed lines, the user posts the text as a general comment, or deletes the draft and
  comments on the new lines.
- **The provider did not confirm the comment.** The comment can exist at the provider, so **Submit review** leaves the
  draft out. The user checks the conversation, and then posts the draft again or deletes it.

A review ends when its last draft is posted or deleted. **Discard** deletes all drafts of the review. The retention of
drafts is in [security](../reference/security.md#what-propr-stores).

## Votes on pull requests

A user votes on a pull request through ProPR with the user's [personal source control token](personal-tokens.md), so
the vote appears under the user's own account at the provider. The conditions are those of comments: the `ClientUser`
role or a higher role in the client, a pull request that ProPR can read with the connection of the client, a tenant that
permits personal tokens, and a token that covers the repository and does not belong to the account of the connection.

ProPR offers the votes that the provider has:

| Provider | Votes |
|---|---|
| Azure DevOps | Approve, Approve with suggestions, Wait for author, Reject and Reset feedback. |
| GitHub | Approve and Request changes, with a text for a change request. |
| GitLab | Approve, Request changes, Revoke approval and Remove change request. |
| Forgejo | Approve and Request changes, with a text for a change request. |

GitHub and Forgejo do not let the author of a pull request review it, so ProPR offers the author no vote there. On
GitLab, a project setting decides whether the author can approve, and on Azure DevOps the author can vote.

In the PR view, the header shows the user's current vote with a menu of the votes of the provider. The row below the
title states whether the provider can merge the pull request now and what blocks the merge, such as missing approvals,
failed checks or conflicts. A user who cannot vote finds the reason at the account in the same row.

Every vote except Reset feedback, Revoke approval and Remove change request applies to the head commit that the user
saw. ProPR refuses such a vote when the pull request received a new commit since then, so that an approval covers the
code that the user reviewed. GitHub and Forgejo bind the vote to that commit, and so does GitLab for an approval.
Azure DevOps votes and GitLab change requests carry no commit, so ProPR checks the head right before the write, and a
commit that arrives between the check and the write can still be covered by the vote.

After a vote, the pull request list shows the new vote without waiting for the next refresh. ProPR records each vote
and each refused vote in the application log, without the text of a change request and without the token; see
[auditing](../reference/security.md#auditing).

## Merge of pull requests

ProPR merges an open pull request with the user's [personal source control token](personal-tokens.md), so the merge
appears under the user's own account at the provider. On Azure DevOps, the merge completes the pull request. ProPR
offers the merge through the [merge endpoint](../reference/api.md#pull-request-view) of the PR view. The conditions are
those of votes.

In the PR view, a user who passes the checks of the write access sees a button after the vote menu, labelled Complete
on Azure DevOps and Merge on the other providers. When such a user cannot merge the pull request, such as a draft, the
button is disabled and its tooltip states the reason. A user who fails the checks, such as a Client viewer or a user
without a personal token for the host, sees no button and finds the reason at the account. The button opens a
dialog that shows the branches, the head commit and the blockers of the pull request, and offers the options that the
repository allows. When the pull request has new commits that the PR view does not show yet, or receives them while the
dialog is open, the dialog offers to load them. The user can merge again after loading the new commits and opening the
dialog again.

A merge request names the head commit that the user saw, and can name a merge strategy, the deletion of the source
branch and the message of the merge commit. An option that the request leaves out takes the default of the repository.
ProPR refuses a strategy that the repository does not allow, before it sends the merge. The providers offer these
strategies:

| Provider | Merge strategies |
|---|---|
| Azure DevOps | Merge (no fast-forward), squash commit, rebase and fast-forward, and semi-linear merge. The completion can also complete the linked work items. |
| GitHub | Merge commit, squash and rebase. |
| GitLab | The merge method of the project, with squashing as the project allows it. GitLab takes no strategy at the merge, so a request can name only that method. |
| Forgejo | Merge commit, rebase, rebase with a merge commit, squash and fast-forward only. |

ProPR keeps the source branch of a pull request from a fork, because the fork lies outside the repositories of the
client. On GitHub, ProPR deletes the source branch with a second request after the merge, and only while the branch
still points at the merged head commit. When the branch received a new commit or the deletion fails, the pull request
stays merged, and ProPR reports the branch that remains. On GitLab, a merge request can carry its own option to delete
the source branch. A merge that keeps the branch clears that option first, and ProPR does not merge when GitLab refuses
to clear it.

A merge applies to the head commit that the user saw. ProPR refuses the merge when the pull request received a new
commit since then, and the provider refuses it when a commit arrives between the check of ProPR and the merge. When
branch policies, required approvals, failed checks or conflicts block the merge, the provider refuses it, and ProPR
returns the reason of the provider with the reasons that block the merge after a new read of the readiness.

After a merge, the pull request list shows the pull request as merged without waiting for the next refresh. Azure
DevOps can keep a completion in its queue for a while; ProPR then reports the completion as requested, and a later
refresh of the list shows the result. The PR view shows Completion requested and reads the state of the pull request
again until Azure DevOps has completed the pull request or the completion has ended.

On Azure DevOps, a user who holds the `ClientAdministrator` role through a membership of the client can complete a
pull request despite blocking branch policies. A tenant administrator needs such a membership for it. The bypass needs
a reason of up to 500 characters, and the account of the token needs the Azure DevOps permission Bypass policies when
completing pull requests. The merge dialog offers the bypass to such a user and asks for the reason. ProPR records the bypass with the user, the pull request and the reason in the audit history
of the tenant before it sends the completion. A platform administrator cannot bypass branch policies, also not with a
membership or under an elevation.

ProPR records each merge and each refused merge in the application log, without the message, the reason of a bypass
and the token; see [auditing](../reference/security.md#auditing).

## Close and reopening of pull requests

ProPR closes an open pull request without a merge, and reopens a closed pull request, with the user's
[personal source control token](personal-tokens.md), so the change appears under the user's own account at the
provider. On Azure DevOps, a close abandons the pull request and a reopening reactivates it. The conditions are those
of votes. A close and a reopening do not depend on the code, so they name no head commit.

ProPR reads the state of the pull request from the provider before the change. It refuses to close a merged or closed
pull request, and to reopen an open or merged pull request, because no provider reopens a merged pull request. After
the change, the pull request list shows the new state without waiting for the next refresh, and a reopened draft
appears as a draft.

In the PR view, the More actions menu of the header holds the close and the reopening under the labels of the
provider. An action that the user cannot take is disabled, with the reason below it. A close asks for a confirmation.

ProPR records each close, each reopening and each refusal in the application log, without the token; see
[auditing](../reference/security.md#auditing).

## Draft state of pull requests

ProPR publishes a draft and converts an open pull request to a draft with the user's
[personal source control token](personal-tokens.md). The conditions are those of votes. ProPR reads the state of the
pull request from the provider before the change. It refuses to publish a pull request that is not a draft, and to
convert a draft, a closed or a merged pull request.

| Provider | Publishing | Conversion to a draft |
|---|---|---|
| Azure DevOps | ProPR clears the draft flag of the pull request. | ProPR sets the draft flag. Azure DevOps removes all votes of the pull request. |
| GitHub | ProPR marks the pull request as ready for review. | ProPR converts the pull request to a draft. In a repository without drafts, ProPR answers with the code `action_unsupported`. |
| GitLab | ProPR marks the merge request as ready, and GitLab removes the prefix `Draft:` from the title. | ProPR marks the merge request as a draft, and GitLab puts `Draft: ` before the title. |
| Forgejo | ProPR removes the prefix `WIP:` or `[WIP]` from the start of the title, in upper or lower case. ProPR refuses a draft whose title starts with another prefix that the instance configured with the code `action_unsupported`, and the user publishes that draft in Forgejo. | ProPR puts `WIP: ` before the title. When the instance does not treat that prefix as a draft, ProPR refuses the conversion with the code `action_unsupported` and changes the title back; when that change fails, the message asks the user to change the title in Forgejo. |

The More actions menu of the PR view holds the publishing and the conversion. On Azure DevOps, a conversion asks for a
confirmation, because Azure DevOps removes all votes of the pull request.

After the change, the pull request list shows the new state and the title that the provider returned without waiting
for the next refresh, so a Forgejo or GitLab pull request appears with the prefix added or removed. ProPR records each
publishing, each conversion and each refusal in the application log, without the token; see
[auditing](../reference/security.md#auditing).

## Batch actions in the list

In the Pull Requests tab, the checkbox of a row selects an open pull request or a draft that you can change, and the
checkbox of the table header selects every such row of the list. You merge or close up to 50 selected pull requests in
one batch. ProPR changes the pull requests one after another in the order of the list, each through the first of its
clients in which you hold the `ClientUser` role, with your personal source control token. A merge carries the head
commit that the list shows and takes the default merge strategy and branch deletion of the repository, so ProPR refuses
a pull request that received commits after the list was read. The merge is not available while a draft is selected. When
every selected pull request is on Azure DevOps and you hold the `ClientAdministrator` role through a membership of a
client of each one, the toolbar also offers the completion with a bypass of branch policies, with one reason for all
pull requests of the batch. Each pull request of such a batch runs through the first of its clients in which you hold
the `ClientAdministrator` role, and the completion also takes the default merge strategy and branch deletion of the
repository.

Before the batch starts, a confirmation lists each pull request with its repository, branches and head commit, and with
its client when the batch spans several clients. Stop ends the batch after the current pull request. When the provider
limits the changes through your token, ProPR ends the batch at that pull request and shows how long to wait before you
start the batch again.

Besides the merged, completed, closed and abandoned pull requests, the summary counts these categories:

- Completion requested: Azure DevOps queued the completion and completes the pull request later.
- Not changed: ProPR or the provider refused the change. The summary shows the reason, with its code when the refusal
  has one.
- Not confirmed: ProPR sent the change, and the provider did not confirm the outcome. The pull request may have changed
  at the provider, so check it there before you start it again.
- Not started: the batch ended before this pull request, after a stop or after the provider limited the changes.

After the batch, ProPR reads the list again. The changed pull requests leave the selection, and the pull requests that
were not changed, not confirmed or not started stay selected.

## Availability of pull request actions

The [action access](../reference/api.md#pull-request-view) of the PR view lists the actions on a pull request under
the labels of the provider, each with whether the user can take it now and the reason when not:

| Provider | Merge, close, reopen, publish, conversion to a draft |
|---|---|
| Azure DevOps | Complete, Abandon, Reactivate, Publish, Mark as draft |
| GitHub | Merge, Close, Reopen, Ready for review, Convert to draft |
| GitLab | Merge, Close, Reopen, Mark as ready, Mark as draft |
| Forgejo | Merge, Close, Reopen, Mark as ready, Mark as draft |

The state of the pull request decides which actions are available. A merge needs an open pull request that is not a
draft, without a queued completion, without conflicts and without blockers. A close needs an open pull request or a
draft, a reopening a closed pull request, publishing a draft, and the conversion to a draft an open pull request that
is not a draft. An available conversion to a draft on Azure DevOps carries the note that Azure DevOps removes all votes,
and an available publishing or conversion on Forgejo carries the note that ProPR changes the title.

On Azure DevOps, the action access also reports whether ProPR offers the user a completion despite blocking branch
policies. ProPR offers it when a blocking branch policy keeps the completion back and the user holds the
`ClientAdministrator` role through a membership of the client. For such a user, the completion stays available when
only blocking branch policies keep it back. Conflicts and a failed merge do not come from a branch policy, so the
completion stays unavailable for them.

## License of comments and pull request actions

Comments of users, votes, merges, closes and reopenings, changes of the draft state and the batch actions of the list
need the capability `pull-request-actions` of a commercial license; see
[editions and licensed features](../reference/editions.md). Without it, ProPR does not show the controls for them: the
Pull Requests tab has no checkboxes, the header of the PR view has no vote, no merge and no account, the
**More actions** menu keeps the block of automatic reviews for a client administrator, and the Conversation and Changes
tabs are for reading. A user can still read and delete the drafts of a review that the user started under an earlier
license.

The list with its filters and filter sets, the Conversation, Changes, Commits and Reviews tabs of the PR view, the
readiness of a pull request, the reviewed marks of files, and the start and stop of reviews need no license for pull
request actions. The **Code Quality** tab of the PR view needs the capability `code-insights`; without it, the PR view
has no Code Quality tab.

## Start of a review

**Start** queues a review of an open or draft pull request. You need the `ClientUser` role or a higher
role in a client that reaches the pull request. When several of your clients reach it, you choose the
client, and the review uses the settings, the AI connection and the budget of that client.

You can start a review of every pull request in the list, also in repositories that no crawl
configuration or webhook configuration covers, as long as a scope that lists the repository is enabled.
Such a review uses the settings of the client. When a crawl configuration or a webhook configuration
covers the repository, its settings apply as well, for example its temperature and the destination
branches that it allows. ProPR queues no review when the pull request is blocked or when a review of its
head commit already runs.

## Stop of a review

**Stop** appears while a review of the pull request runs or waits in a client in which you hold the
`ClientUser` role or a higher role. **ProPR review** shows the latest review job, and a newer review can complete
while an older one still runs. Stop then appears next to the completed review. A stop ends the review jobs of the
pull request in that client and pauses its automatic reviews: until the pull request receives a new commit, the crawl and the webhooks
of that client start no review of it, and the row shows **Paused**. The pause also ends when a user
starts a review of the pull request in that client, and when the pull request is merged or closed.

A pause differs from a block. A block lasts until a client administrator lifts it, and it refuses every
review of the pull request, also a review that a user starts. A pause ends with the next push, and users
can start reviews while it lasts.

## Filters

The list shows open and draft pull requests until you select other states. The sidebar selects one
client. The filter row selects the provider, the organization, one or several repositories, one or several
authors and the combined votes. The search matches the title, the repository, the author, the source branch and the
number of a pull request, written with or without `#`.

The organization, repository and author filters offer the values of the pull requests that the list can
show for the selected states, providers and clients. A value that you selected stays selected when
another state or provider no longer offers it. The list shows at most 200 pull requests, newest change
first, and the number below the list counts every pull request that matches the filters.

For Azure DevOps pull requests, the filter row also selects an area path and a team. ProPR reads the work
items linked to a pull request and their area paths. An area path selects the pull requests whose work
items lie in that path or below it. A team selects the pull requests whose area paths the team owns in its
team settings. A project that uses another field than the area path as its team field offers no team.
When several of your clients reach a pull request, the area paths and teams of every client
count. ProPR reads the linked work items of an open pull request again when its head commit or its update
time changes, and otherwise every ten minutes, and it reads those of a merged or closed pull request once.
`PULL_REQUEST_INDEX_WORK_ITEM_MINUTES` sets the ten minutes, see the
[configuration reference](../operate/configuration.md#pull-requests). The source control connection needs
read access to work items and to the teams of the project.

## Filter sets

**Filter sets** saves the current filters, including the client, under a name, and applying a set restores
its filters. When the filters differ from the applied set, the menu marks the set as changed and offers to
save the changes to it. You can rename and delete your sets. A filter set belongs to you, and no other user
sees it. A set can name only a client whose pull requests you can list. When you lose the access to that
client later, the list shows no pull request for the set, and the tab offers to change the set.

## Failures

When ProPR cannot list the repositories of a scope or the pull requests of a repository, the tab shows
the failure above the list, and the sidebar marks the client. The list keeps the pull requests of the
last successful refresh. When the repositories of one Azure DevOps project cannot be listed, ProPR still
lists the repositories of the other projects of the scope and keeps the repositories of that project
that an earlier refresh found. The most common cause is a connection whose token cannot read the
repository, see [connecting to an SCM host](../operate/troubleshooting.md#connecting-to-an-scm-host).

When ProPR cannot read the build status and the votes of some pull requests of a repository, the tab
names the repository, the number of these pull requests and the first error. The refresh of the
repository still counts as complete, and ProPR reads these pull requests again on the next refresh.
When ProPR cannot read the linked work items, their area paths or the teams, the tab names the
repository in the same way. The pull requests keep the area paths and teams of the last successful read,
and ProPR reads them again after ten minutes.
