# Chat

The chat settings decide whether a tenant allows chat for its clients, which models a chat in a client may use, which
data of the client a chat may read, and how long ProPR keeps a conversation. A tenant administrator allows or forbids
chat for a tenant and sets the retention period, and a client administrator selects the chat models and the chat scope
of each client. The endpoints are listed under [chat settings](../reference/api.md#chat-settings). A member of a client
keeps conversations with the chat in the client; see [conversations](#conversations), the
[execution of turns](#execution-of-turns) and the endpoints under
[chat conversations](../reference/api.md#chat-conversations). The chat needs a commercial license; see
[license of the chat](#license-of-the-chat). Administrators write rules and procedures for the chat as
[instructions, skills and agents](chat-definitions.md), and a user can select an agent and a skill for a message.

## Chat policy of a tenant

Each tenant has a chat policy with one of three values:

| Value | Effect |
|---|---|
| `installationDefault` | The installation variable [`CHAT_ALLOWED_BY_DEFAULT`](../operate/configuration.md#chat) decides. Unless the variable is `true`, the tenant forbids chat. |
| `allowed` | The tenant allows chat for every client of the tenant. |
| `forbidden` | The tenant forbids chat for every client of the tenant. |

A new tenant starts with `installationDefault`. The System tenant keeps this value, so `CHAT_ALLOWED_BY_DEFAULT`
decides for the clients of the System tenant. These are all clients of an installation without the capability
`multi-tenancy`. A tenant administrator or a platform administrator sets the policy with `chatPolicy` in
`PATCH /api/admin/tenants/{tenantId}`.

While the policy forbids chat, ProPR keeps the chat models and the chat scope of the clients. The client settings
show neither of them, and ProPR refuses every change of them. ProPR reads the policy again when it stores a change, so
it also refuses a change that a client administrator sends while a tenant administrator forbids chat. When the tenant
allows chat again, the stored settings apply again.

The retention period of a tenant decides how many days ProPR keeps a conversation after its last message. A tenant
administrator sets it with `chatRetentionDays`, from 1 to 365 days. The value `0` returns the tenant to the
installation value [`CHAT_RETENTION_DAYS`](../operate/configuration.md#chat), which is 30 days by default.

ProPR records each change in the [audit history of the tenant](../reference/api.md#tenant-audit-history), as
`tenant.chat_policy.updated` and `tenant.chat_retention.updated`.

## Chat models of a client

A client administrator selects the models that a chat in the client may use and marks one of them as the default.
A model can be a chat model when all of the following conditions hold:

- The model lists the operation kind `chat` and supports tool calls.
- The connection of the model is verified.
- The provider family of the connection is installed, and ProPR can resolve every stored value of the connection.
- The connection is an active connection of the client, or a connection of the tenant of the client on which a tenant
  administrator allows chat.
- The [compliance settings](../ai/compliance.md) of the tenant permit the provider family and the endpoints of the
  connection.

A client administrator can set a reasoning level for each chat model. The level has to be one of the
[reasoning levels of the model](../ai/models-and-catalog.md#reasoning-levels-of-a-model). Without a level, ProPR sends
the default level of the model.

The settings list every chat model of the client's connections and of the tenant connections. Next to a model that
cannot be a chat model, the list shows the reason, for example "The model does not support tool calls." The
conditions also apply to a stored selection. If the connection of a selected model loses its verification or its
permission, the availability no longer lists the model, and ProPR refuses the model for chat with the code
`model_not_allowed`. When a model or its connection is deleted, ProPR removes the model from the chat models of every
client.

How a client administrator sets the chat models is described under
[chat models of a client](../ai/credentials.md#chat-models-of-a-client).

## Roles

| Action | Role |
|---|---|
| Read whether the chat is available in a client | A client viewer reads the availability. |
| Chat in a client | The settings allow chat for a client user or a client administrator with a membership of the client. |
| Create, list, read, rename and delete conversations | A client user or a client administrator with a membership of the client works with the conversations that the user created. |
| Select the chat models and the chat scope of a client | A client administrator selects them. |
| Set the chat policy and the retention period of a tenant, and allow chat on a tenant connection | A tenant administrator sets them. |

A platform administrator and a tenant administrator can change the chat settings of every client that they manage.
For chat in a client, the availability counts only a membership of their own in that client.

## Chat scope of a client

The chat scope of a client contains the data that a chat in the client may read. It has two parts:

| Part | Setting |
|---|---|
| SCM scopes | With `all`, the chat scope covers every enabled scope of the active source control connections of the client. With `selected`, it covers the listed scopes. For an organization scope in the list, the administrator can list repositories, and the chat scope then covers only those repositories. An empty list of repositories covers every repository of the scope. |
| ProCursor sources | With `all`, the chat scope covers every enabled ProCursor source of the client. With `selected`, it covers the listed sources, and with `none`, it covers no source. The setting has no effect when the installation runs without ProCursor. |

A client whose administrator has not saved a chat scope uses `all` for both parts. The repositories that an
administrator can list are the repositories that the [pull request list](pull-requests.md) of the client covers in
that scope. A scope that an administrator disables or deletes, and a ProCursor source that an administrator disables
or deletes, leave the chat scope at once. The next save of the chat models or the chat scope removes them from the
stored chat scope, together with every listed repository that the pull request list no longer covers. If the pull
request list covers none of the repositories listed for a scope any more, the save removes the scope as well, because
without a list the scope would cover every repository. When the installation runs without ProCursor, the save removes
the selected ProCursor sources. The tab **Chat** names each of these entries before the save, and its save button
stores the removal without another change.

ProPR records each change of the chat models or the chat scope in the audit history of the tenant as
`client.chat_settings.updated`.

## Availability of the chat

ProPR checks the following conditions in this order and answers with the code of the first one that fails:

| Code | Condition |
|---|---|
| `chat_unlicensed` | The installation cannot use the capability `ai-chat`. |
| `chat_disabled` | The chat policy of the tenant forbids chat. |
| `membership_required` | The caller has no membership in the client. This applies to a platform administrator and a tenant administrator without a membership of their own. |
| `chat_role` | The membership of the caller has the role client viewer. |
| `no_chat_model` | The client has no chat model that the chat can use. |
| `scope_empty` | The chat scope of the client contains no SCM scope and no ProCursor source. |

When every condition holds, the answer lists the chat models that the caller can choose and the number of scopes,
repositories and ProCursor sources in the chat scope. A caller whose role allows chat also gets the names of the
[instructions, skills and agents](chat-definitions.md) that apply in the client.

## Chat settings in the console

| Page | Settings |
|---|---|
| **Tenant → Compliance**, section **Chat** | A tenant administrator chooses the chat policy and the retention period. The section shows the current value of `CHAT_ALLOWED_BY_DEFAULT` and the installation value of the retention period. |
| **Tenant → Compliance**, section **Chat on tenant connections** | A tenant administrator allows or forbids chat on each tenant connection. ProPR stores each change at once. |
| **Client → AI Providers → Chat models** | A client administrator selects the chat models, the default model and the reasoning level of each model. The list shows the reason next to a model that cannot be a chat model. |
| **Client → Chat** | A client administrator selects the SCM scopes, the repositories of each selected organization scope and the ProCursor sources. The tab hides the ProCursor sources when the installation runs without ProCursor, and it shows a warning when the chat scope contains no SCM scope and no ProCursor source. |

The chat models and the chat scope have a save button each. Each button stores its own part and sends the stored
value of the other part, so a change of the other part needs its own save. ProPR reads the chat settings again each
time an administrator opens one of the two parts, and both save buttons stay disabled until the read is complete. If
that read fails, the part shows the error and a button that reads the settings again above the values of the earlier
read. When ProPR refuses a save, the page shows the message of the API and keeps the change in the form.

If a save in the section **Chat** of the tenant fails without an answer from ProPR, or with a server error, the
section reads the tenant again and shows the stored values, because ProPR can have stored the change. If that read
fails as well, the section shows that the outcome of the save is not known and offers a button that reads the tenant
again.

Without a license that covers the AI chat, the console does not show the pages and sections of the chat settings.

## Conversations

A client user or a client administrator creates two kinds of conversation in a client:

| Kind | Subject |
|---|---|
| `general` | A general chat covers the pull requests and the repositories in the chat scope of the client. |
| `pullRequest` | A PR chat covers one pull request. |

Creating a conversation needs every condition of the [availability of the chat](#availability-of-the-chat). A PR chat
also needs a pull request that the [pull request list](pull-requests.md) of the client lists in a repository of the
chat scope. The request names the pull request with the provider, the host, the repository and the number, as the
pull request list returns them. ProPR compares the host and the repository without case and the host without a
trailing slash, and the conversation keeps the values of the pull request list. For a pull request that the list does
not list, and for a pull request in a repository outside the chat scope, ProPR answers `409` with the code
`pull_request_not_in_scope`. Both cases have the same answer, so the answer does not reveal whether a repository
outside the chat scope exists.

A conversation belongs to the user who created it. ProPR lists, returns, renames and deletes a conversation only for
that user and answers a request for the conversation of another user with `404` and the code `conversation_not_found`,
as for a conversation that does not exist. The other conditions of the availability apply to these requests as well,
except the chat model and the chat scope, so a user reads, renames and deletes own conversations while the client
has no chat model or an empty chat scope. If a user loses the role client user or client administrator in the client,
ProPR keeps the conversations of the user until their retention period ends and shows them again when the user holds
one of the roles again.

A conversation gets its title from the first message of its user: ProPR takes the first 60 characters and replaces each
run of white space with one space, without a model call. The user can give a conversation another title of 1 to 200
characters. ProPR counts characters as a reader sees them, so an emoji or a letter with an accent counts as one
character. A title also holds at most 1,024 UTF-16 code units, the length of a title in the pull request list, because
one character can carry any number of combining marks. A title from the first message keeps both limits and takes
fewer than 60 characters when 60 would exceed 1,024 code units, so it is always a valid title for a rename.

A platform administrator passes the role check of every request, and a conversation still needs a membership of the
platform administrator in the client, also during an elevation. A platform administrator with such a membership
creates, lists, reads, renames and deletes own conversations like every other member, without an elevation, and ProPR
records no content read for them. An elevation opens no conversation of another user.

## Execution of turns

A message of the user starts a turn, in which the chat model answers the message. ProPR stores the message, queues the
turn and answers the request with `202`, the identifier of the turn, the identifier of the stored message and the
address of the [event stream of the turn](#event-stream-of-a-turn), before the model answers. While the turn is queued
or running, ProPR returns it as `runningTurn` of the conversation. When the turn ends, the answer of the model is the
newest message of the conversation. A conversation has at most one queued or
running turn, so ProPR answers a further message with `409` and the code `turn_running` until the turn ends.

Before ProPR stores a message, it checks the conditions of the [availability of the chat](#availability-of-the-chat),
the request and the conversation, and answers with the code of the first check that fails:

| Code | Condition |
|---|---|
| `message_invalid` | The text is empty or holds more than 16,000 characters, or the view context breaks a rule listed under [chat conversations](../reference/api.md#chat-conversations). |
| `model_not_allowed` | The request names a model that the [availability](#availability-of-the-chat) does not list. |
| `agent_not_available` | The request names an agent that is deleted, disabled or switched off for the client, or the installation cannot use the capability `ai-tasks`. |
| `skill_not_available` | The request names a skill that is deleted, disabled or switched off for the client, or that the selected agent does not offer. |
| `budget_exhausted` | The client or the tenant reached its monthly hard cap. |
| `turn_running` | The conversation has a queued or running turn. |
| `conversation_full` | The conversation holds the most text that a conversation can hold. |
| `admission_held` | The [execution authority](#execution-authority) of the installation holds the turn. ProPR answers with `503` and the seconds until the next attempt in `Retry-After`. |
| `execution_refused` | The execution authority of the installation refused the turn. |

Without a model in the request, the default chat model of the client answers. ProPR sends the reasoning level that the
model had when ProPR accepted the message. A turn that waits in the queue keeps this level when a client administrator
changes the level of the model.

### Workers of the turns

Each instance of ProPR runs turns in a worker. An instance runs at most
[`CHAT_MAX_RUNNING_TURNS_PER_INSTANCE`](../operate/configuration.md#chat) turns at once, 50 by default. While every
instance runs this number of turns, a new turn stays queued without a time limit. When a turn ends, its instance
starts the turn that has waited longest. Every instance runs the turns of every conversation, so an installation with
several instances runs more turns at once.

A worker checks the conditions again when it starts a turn, because a setting can change while a turn waits in the
queue. If the installation lost the capability `ai-chat`, the tenant forbids chat, the user lost the role client
user or client administrator, the client or the tenant reached its monthly hard cap, or the client no longer allows
the model for chat, ProPR ends the turn without a model call. The turn then ends with a failed answer that holds the
code of the failed condition: `chat_unlicensed`, `chat_disabled`, `chat_role`, `budget_exhausted` or
`model_not_allowed`.

The worker gives the model the [instructions, the agent and the skills](chat-definitions.md#use-in-the-chat) in the
versions that applied when the user sent the message. If an administrator deletes the agent or the selected skill
before the turn starts, ProPR ends the turn with a failed answer and the code `agent_not_available` or
`skill_not_available`. If the instructions, the tools and the message together are longer than the context of the model
without the room for an answer, ProPR makes no model call, and the failed answer has the code `instructions_too_long`.

The worker sends the conversation to the model together with the [tools of the chat](#tools-of-the-chat). While the
model asks for tools, the worker runs them, stores the step and calls the model again. The text that the model writes
without a tool call is the answer, which the worker stores with its tokens and its cost. ProPR counts the cost of a turn in the [budget caps](reviews.md#what-you-can-tune) of the client and the tenant:
the monthly hard caps of the client and the tenant refuse a message and a turn, and the caps per pull request and per
increment do not apply to the chat. When the spend reaches a soft cap, ProPR answers the message and reports the cap with
the event `notice`. When the spend reaches a hard cap during a turn, ProPR makes no further model call and ends the turn
with a failed answer and the code `budget_exhausted`. The completed steps of the turn stay in the conversation. ProPR
counts a model call when the model answers, also when the user stops the
turn or deletes the conversation before ProPR stores the answer. An answer holds at most 32,000 characters, and ProPR
stores a longer answer cut to this length.

The worker receives the answer in pieces while the model writes it, and it writes each piece to the
[event stream of the turn](#event-stream-of-a-turn) within 250 milliseconds. For a provider add-in whose models do not
stream, the worker receives the whole answer at the end of the call and writes its text to the event stream then.

A provider reports the tokens of a streamed answer at the end of the answer. When the user stops the turn, the worker
loses its hold on the turn, the instance shuts down or the provider fails after the first text and before that point,
ProPR estimates the tokens of the call: the input tokens from the messages that the worker sent and the output tokens
from the text that the model wrote until then. The estimate uses the tokenizer of the model when ProPR supports it,
and 4 characters per token otherwise. ProPR counts the estimated tokens and their cost in the totals of the turn and
in the budget caps, and it marks the cost of the turn and the spend of the month in the Spend view of the client as
approximate. ProPR also estimates a call whose answer carries no usage of the provider. For a stopped turn, ProPR also
stores the estimate with the stopped answer. The event `usage` of a turn
with an estimated call has `costIsApproximate` set to `true`, also when a continued run of the turn ends with a
measured call.

When the provider refuses the call, the turn ends with a failed answer and the code `model_refused`. When the provider
cannot be reached or answers with a temporary error, the code is `model_unavailable`. The message of the failed answer
holds the HTTP status of the provider and the advice of ProPR for that status. It holds no text that the provider or
its token service wrote.

### Tools of the chat

The model reads the pull requests and the repositories of the client with these tools:

| Tool | Result |
|---|---|
| `list_pull_requests` | Up to 50 pull requests from the [pull request list](pull-requests.md) of the client, newest change first, filtered by state, repository, author or text. A further call reads the next ones. The result holds the time of the last refresh of the list. |
| `get_pull_request` | One pull request with its description, author, branches and linked work items or issues, which ProPR reads from the provider, and with the reviewers, the build status, the votes and the latest ProPR review from the pull request list. If ProPR cannot read from the provider, the result holds the values of the list and the reason. |
| `get_pull_request_conversation` | The threads, comments and review summaries of one pull request with author, time, file, line and status. The model can limit the result to threads with an open status or to threads with a comment of ProPR. If ProPR cannot read from the provider, the result holds the threads that ProPR retained and the reason. |
| `list_pull_request_files` | Up to 300 changed files of one pull request per call with the kind of the change and, where the provider lists them, the numbers of added and deleted lines. |
| `get_pull_request_file_diff` | The diff of one changed file at the current head commit of the pull request. |
| `get_propr_reviews` | The newest 10 ProPR reviews of one pull request in the client, with identifier, status, times, head commit and number of findings. |
| `get_propr_review_findings` | The findings that ProPR stored for one review of a pull request, by default for the newest completed review. Each finding has a key that stays the same for the review, its file and line, its text, classification, kinds, risk with impact and likelihood, confidence with its reason and the pass that found it. A published finding carries the key of its thread. A finding that verification or the final gate withheld carries the reason, and the result holds it for users whose role shows the trace of a review in the console. The model can limit the result to published, not posted or withheld findings. |
| `get_file_tree` | Up to 2,000 paths of the files of a repository, optionally below a path prefix. |
| `get_file_content` | The lines of a file with their numbers, optionally from a first to a last line. For a symbolic link, the result holds the path of its target. ProPR refuses a file with a binary format and a file above the file size limit of the tenant. For a tenant without a limit, `AI_MAX_FILE_SIZE_BYTES` applies. |
| `search_code` | Up to 50 lines that contain a text or an identifier or that match a regular expression, with path and line number. |
| `search_paths` | Up to 50 paths that contain a text, or the files with a given name. |
| `ask_procursor_knowledge` | Up to 5 excerpts from the [ProCursor](how-it-works.md#procursor) sources in the chat scope that answer a question. |
| `get_procursor_symbol_info` | The definition of a symbol in the ProCursor sources of the chat scope and up to 20 of its relations, such as references and calls. The result lists the sources that ProCursor could not search, because their index is not ready or does not support symbols. |
| `use_skill` | The text of a [skill](chat-definitions.md#use-in-the-chat) and the paths of its files. |
| `read_skill_file` | The text of a file of a skill. |
| `get_repository_instructions` | The instructions that the administrators bound to one repository of the chat scope. |
| `draft_pull_request_comment` | A [prepared comment](#prepared-comments) on a pull request, either a general comment or a comment on lines of the diff. The model gives the code of the lines, and ProPR finds their numbers in the diff. |
| `draft_thread_reply` | A prepared reply to a thread of a pull request. |
| `draft_thread_status` | A prepared change of the status of a thread, for example to resolved. |

ProPR offers the two ProCursor tools when the installation runs with ProCursor and the chat scope holds a source. It
offers the tools `use_skill`, `read_skill_file` and `get_repository_instructions` when the client has skills, skills with
files or bound instructions. A message with an agent has only the tools of the tool groups of the agent in addition to
these three. The tools that prepare comments need the capabilities `ai-tasks` and `pull-request-actions`.

ProPR returns a long conversation, a long list of findings, a long diff, a long file or a long text of a skill in parts, and the model calls the
tool again for the next part. The later parts of a conversation, a list of findings or a diff come from the text that ProPR read for the
first part, also when someone comments or pushes in between. The same applies to a long list of changed files, which
continues with a further call. The variable `CHAT_MAX_TOOL_RESULT_CHARACTERS` sets the length of a result.

No tool writes to the source control host. The tools use the source control connection of the client, also when the user stored a
personal token. Every call stays within the [chat scope of the client](#chat-scope-of-a-client) as it was when the
worker started the turn. ProPR refuses a repository outside the scope with the same text as a repository that does not
exist, so a call does not reveal which repositories exist outside the scope.

ProPR stores each tool call with its arguments and its result encrypted in the conversation, and later turns of the
conversation send them to the model again. The user sees the name of the tool, a short description, the outcome and the
duration. When an administrator removes a repository or a ProCursor source from the chat scope, the model no longer
receives the stored results that hold its data. The answers that the model gave before stay in the conversation, and
later turns send them to the model again.

When the conversation exceeds the context of the model, the worker replaces the oldest tool results by a short
description, then leaves out the oldest turns and at last cuts the newest results. The stored conversation stays complete, and the event stream reports
the cut with the event `notice`.

### Prepared comments

When the user asks the chat for a comment, a reply or a change of a thread status, the model prepares it with a tool.
ProPR checks the lines, the thread and the status, stores the comment encrypted in the conversation and shows it below
the step of the chat. The user then decides about it:

| Action of the user | Result |
|---|---|
| **Edit** | The user changes the text before one of the next two actions. |
| **Post now** | ProPR posts the comment with the [personal token](pull-requests.md) of the user, so the user is its author on the source control host. |
| **Add to review** | ProPR adds the comment to the [review of the user](pull-requests.md#drafts-of-a-review), and the user posts it together with the other drafts. |
| **Discard** | The comment stays in the conversation as discarded and can no longer be posted. |

ProPR posts nothing from the chat without one of these actions. **Post now** and **Add to review** need the same role and
license as a comment in the pull request view, and ProPR uses the personal token of the user when it posts the comment.
The conversation shows whether a comment is in the review, posted or discarded, and later turns tell the model this state.
When ProPR deletes an expired draft, its comment counts as discarded.

On Azure DevOps, GitHub and GitLab, a reply that the user posts in a thread of ProPR starts the same evaluation as a reply
that the user writes on the source control host, unless the setting **Resolving comment threads** of the client is
disabled. ProPR [checks the finding again with the reply and the code](how-it-works.md#how-a-review-gets-triggered) and
answers in the thread.

### Repository files in the chat

The tools for files and code search read a branch that the model names. Without a branch, they read the default branch
of the repository, and in a conversation about a pull request the head of that pull request. All calls of one turn read
the same commit of a branch, also when somebody pushes to the branch during the turn, and when one call names the branch
and another call reads it as the default branch.

Azure DevOps offers no git reference for the head of a pull request. ProPR therefore reads the source branch there, and
only when the branch is at the head commit of the pull request. The chat cannot read the head of a pull request from a
fork on Azure DevOps. The model then learns that it can read a branch of the repository.

ProPR reads the files with git and the source control connection of the client. The API host keeps a
[mirror of the repository](../operate/deploy.md#review-workspace), which the reviews use as well, and a checkout of the
commit, which all turns that read this commit share. Before each use, ProPR asks the source control host with the
connection of the client for the commit, so a client without access to the repository cannot read an existing checkout.
ProPR deletes a checkout after it was idle for the time in `CHAT_CHECKOUT_RETENTION_MINUTES`, or earlier when the
mirrors and checkouts exceed `REVIEW_WORKSPACE_MAX_CACHE_SIZE_MEGABYTES`.

A call waits for the first copy of a repository up to two minutes and up to half of the time that the turn has left.
When the copy takes longer, the model tells the user that ProPR still copies the repository, and the copy continues in
the background for the next message. ProPR does not read a repository above the
[repository size limit](reviews.md#what-you-can-tune) of the client.

### View context of a message

A message can hold the tab of the pull request view that the user has open, and in the Changes tab the path of the file
and the selected lines. ProPR adds these values to the text of the message as one sentence, so the model knows which
place the user means. The sentence holds no content of the file, and the model reads the diff with a tool.

### Limits of a turn

An installation limits the tool calls, the model calls, the input tokens and the duration of a turn with the
[variables of the chat](../operate/configuration.md#chat). When a turn reaches the limit of tool calls, model calls or
input tokens, the worker runs no further tool, and the model answers from the results that it has. The end of the turn
holds the limit. The duration counts from the first start of the turn. When it ends, ProPR stops the turn and stores a
stopped answer with the text that the model wrote until then.

### Execution authority

A custom host can register an execution authority, which decides whether ProPR runs an execution. ProPR asks the
authority when a message arrives and stores the message after the authority admitted the turn. The request names the
tenant, the client, the turn and, for a PR chat, the pull request. It holds neither the text nor the user. ProPR reports
the tokens of each model call to the authority. When the authority stops the turn, ProPR makes no further model call and
ends the turn with a failed answer, the code `execution_stopped` and the text of the authority. A turn that continues
after the loss of an instance keeps its admission. An installation without an authority skips these steps.

### Stop of a turn

The user stops the queued or running turn of a conversation with `POST .../stop`, which answers `202` with the
identifier of the turn, or `204` when the conversation has no queued or running turn. A queued turn ends at once with a
stopped answer without text. A running turn ends within a few seconds, also when another instance runs it. For a model
that streams its answer, ProPR stores the stopped answer with the text that the model wrote before the stop. A model
that answers at the end of its call returns no text before its answer, so a stop during that call stores a stopped
answer without text. If the stop arrives after the answer and before ProPR stores it, ProPR stores the answer as a
stopped answer. A stopped answer has no failure code, and the conversation accepts the next message.

### Continuation after the loss of an instance

A worker holds each running turn for 30 seconds and renews the hold every 3 seconds. When an instance shuts down, its
worker returns the running turns to the queue, and a running instance starts them again within a few seconds, also
the same instance after a restart. A returned turn does not count as a loss of an instance. When an instance ends
without a shutdown, a running instance starts its turns again after the hold expires, within about 35 seconds. A turn
that starts again continues after its last stored step and repeats the interrupted model call or tool calls. The limits
of the turn count the calls of every start. After the third loss of an instance, ProPR ends the turn with a failed answer and the code
`instance_lost`. If the user stopped the turn before the third loss, ProPR ends the turn with a stopped answer.

### Event stream of a turn

ProPR records the steps of a turn as events, from `turn.queued` to one of the final events `turn.completed`,
`turn.stopped` and `turn.failed`, and numbers the events of a turn from 1. A browser follows a turn with
`GET .../turns/{turnId}/events`, which answers with server-sent events. The answer starts with the stored events after
the number in the header `Last-Event-ID`, or after the query parameter `after` when the header is missing, continues
with each new event of the turn and ends after the final event. A browser that loses the connection reconnects with
the number of the last event that it received and receives every later event once and in order. The events and their
data are listed under [chat conversations](../reference/api.md#chat-conversations).

Every instance of ProPR answers the event stream of every turn. The instance that runs the turn sends each event when
the worker writes it, and another instance reads the new events every 500 milliseconds. After 15 seconds without an
event, the stream sends the comment line `: keep-alive`, so a proxy with an idle timeout keeps the connection open.
ProPR sends the stream uncompressed and with the header `X-Accel-Buffering: no`, so nginx passes each event on without
buffering it. A proxy of another kind in front of ProPR needs response buffering turned off for `text/event-stream`, or
the browser receives the events late. When an instance shuts down, it ends its open streams, and the browsers reconnect
to another instance.

The events of a turn become eligible for deletion 15 minutes after the turn ends, and the purge of the chat, which runs
every 5 minutes, deletes them. For a turn whose events are deleted, ProPR sends one final event with the number of the
deleted final event, and the stored conversation holds the answer. The events that hold text and the events of the tools
are encrypted like the messages.

## Chat panel in the console

A client user or a client administrator opens the chat with the **Chat** button in the header of the pull request list
and of the pull request view. The panel keeps its conversation while the user moves between the two pages. Without a
license that covers the AI chat, the header has no **Chat** button.

| Page | Subject of a new conversation |
|---|---|
| Pull request list | The user selects a client, and the chat covers the pull requests and repositories in the chat scope of the client. |
| Pull request view | The chat covers the shown pull request. The switch **General** changes to a general chat in the same client. |

ProPR creates a conversation with its first message. The panel lists the conversations of the user in the client, and
the user opens, renames and deletes them there. While an answer runs, the panel shows each read of the chat as a step,
for example the pull request that it reads, and a button that stops the answer. A text that the user has not sent stays
with its conversation while the page is open.

The user selects the model of a message in the panel and, when the client has agents, the agent. The choice of an agent
also selects its preferred model if that model is a chat model of the client. The user can select a skill for the next
message, and the panel shows the agent and the skill above each message that has one. A list in the panel shows the
[instructions, skills and agents](chat-definitions.md) that apply to the chat, with their texts.

The panel shows an answer as formatted text. An image in an answer becomes a link to its address, and HTML stays
visible as text, so an answer loads nothing from another server.

An answer continues on the server when the user closes the panel, reloads the page or opens the conversation in
another tab or on another device. Each of them shows the steps and the text of the answer so far and offers the stop.
The list of the conversations marks every conversation with a running answer. If an answer that the tab follows ends
while the panel does not show its conversation, the console shows a notice that opens it. The console shows no notice
for an answer that the user stopped. ProPR sends no e-mail and no browser notification about an answer.

If the chat is not available in the client, the panel shows the reason from the
[availability of the chat](#availability-of-the-chat).

## Encryption of the conversations

ProPR encrypts the title and each message of a conversation with the
[encryption key ring](../reference/security.md#the-encryption-key-ring), under a purpose of the user who owns the
conversation. The kind, the pull request, the times, the number of messages, the tokens and the costs stay readable, so
ProPR filters, orders and deletes conversations without decrypting them. To answer the list, ProPR decrypts the title
of each listed conversation. A restore of the database needs the key ring, as for
every other encrypted value. The [tenant export](../operate/tenant-data.md) leaves the conversations out, because they
are personal data of their users.

## Retention of the conversations

ProPR deletes a conversation with its messages when its last message is older than the retention period of the tenant,
or older than [`CHAT_RETENTION_DAYS`](../operate/configuration.md#chat) for a tenant that sets none. A conversation
without a message counts from its creation. ProPR keeps a conversation past its retention period while a turn of the
conversation is queued or running. Each instance runs the deletion when it starts and then every five minutes, so a
change of the retention period applies at the next run. The deletion also runs while the installation cannot use
the capability `ai-chat`, because the retention period limits how long ProPR keeps the personal data in the
conversations.

A user deletes an own conversation at once, also during a turn, which then ends without an answer. ProPR writes the deletion to the application log as
`user.chat_conversation_deleted` with the user, the client and the conversation, without the title or a message. When
a user, a client or a tenant is deleted, ProPR deletes its conversations.

## License of the chat

The chat needs the capability `ai-chat` of a commercial license; see
[editions and licensed features](../reference/editions.md). The capability is unavailable when the license of the
installation does not include it or when a platform administrator disabled it. Without the capability, ProPR answers
every caller with a role in the client with the availability code `chat_unlicensed` and the message of the license,
and lists no chat models and no chat scope.

Without the capability, every conversation endpoint answers an authenticated caller with a role in the client with
`403` and the code `chat_unlicensed`. ProPR checks the capability after the authentication and the role in the client,
and before the chat policy of the tenant, the membership and the content of the request. ProPR keeps the conversations and deletes them when their retention period ends.

ProPR also refuses each change of the chat settings with `409` and the code `premium_feature_unavailable` while the
capability is unavailable. This applies to the chat models and the chat scope of a client, to the chat permission
of a tenant connection, and to the chat policy and the retention period of a tenant. A change of the other settings of
a tenant does not need `ai-chat`. ProPR keeps the stored chat settings, and a client administrator can still read the
chat settings of a client. When the capability becomes available again, the stored settings apply again.
