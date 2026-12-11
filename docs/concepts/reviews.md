# Reviews

This page covers what happens inside one review, and every setting that changes what it publishes. What a
deployment is made of and how a review gets started is on [how ProPR works](how-it-works.md). The two settings that
live in the repository, not in ProPR, are on
[configuring ProPR from your repository](repository-configuration.md).

## PR review screen

Open a pull request from **Reviews** or from **Pull Requests**. The toolbar contains a link back to the list
that opened the pull request, the title and number of the pull request, and the **Conversation**, **Changes**,
**Reviews**, and licensed **Code Quality** tabs. Below the toolbar, ProPR shows the branches and the author, and
for a pull request of the pull request list also the build status, the votes and a link to the pull request on
the provider. When several of your clients reach the pull request, a selector in the toolbar chooses the client
whose data the view shows. Reviews shows the review jobs of every client that you can read, thread passes,
tokens, costs, and the memory records of the selected client.

Reviews reads paged review summaries and up to 50 thread passes. Token totals use stored job usage, with
protocol totals supplying missing values. Memory details are limited to 50 originating and 50 contributing
records. The originating count includes all matching records. Full result and protocol bodies are available
through their detail views.

The Changes tab uses the available content height. A row above the file tree and the diff pane holds the
file search and the filters. Search matches file names and paths without regard to case. Finding filters
select files with findings, without findings, or with comments. Code Insights adds filters for finding
kind, classification, risk severity, impact, likelihood, confidence and outcome. Combined filters require
recorded details and must match the same finding. **Clear filters** restores the file list.

The file tree and the diff pane scroll independently. Dragging the border between them changes the width
of the file tree, and the button at the start of the filter row hides or shows the file tree. The tab keeps
the width, the hidden file tree, the chosen diff layout and the line wrapping for later visits.

The diff pane shows the diffs of all files that match the filters, in the order of the file tree, and adds
the diffs of further files when it is scrolled near its end. Selecting a folder limits the diff pane to the
files in that folder and its subfolders. Selecting a file shows only the diff of that file. **All files**
above the diffs returns to every file that matches the filters, and the diff pane also returns to all files
when the filters exclude the selected folder or file. **Split**, **Unified** and **Wrap lines** apply to
every diff in the pane. On narrow screens, **Files** opens the file tree, **Filters** opens the filters, and
selecting a file or folder returns to the diffs.

With live changes, each file header and each file and folder of the file tree has a checkbox that marks files as
reviewed. The checkbox of a folder marks the files below it that the filters show. A reviewed file shows its
header alone until you open it, and the counter next to **Wrap lines** gives the number of reviewed files among
the shown files.

User and ProPR comments appear next to their new-side lines in both Unified and Split layouts.
Comments whose lines are absent from the diff appear under **Unanchored comments** below the diff of their
file. Comments keep the formatting they have on the pull request, and the assessment details that ProPR
posts with a finding appear as a collapsible table.
ProPR comments retain links to their originating review traces. When Code Insights collected metadata,
the original finding comment displays classification, risk assessment, classified kinds, outcome and a recorded rejection reason.
**Duplicate** means the recorded rejection reason is Redundant. Replies retain their own authorship and
are not assigned the original finding's classification.
Recorded thread IDs take precedence when matching comments to findings. Text matching can supply missing
provider identities but cannot override conflicting IDs. The Outcome filter matches recorded dispositions
and duplicate rejection reasons; a Dismissed finding rejected as Redundant appears under both selections.

Finding counts include recorded findings and AI-rooted threads without a matching record.
Repeated copies of the same thread count once. Threads with distinct recorded identities remain
separate observations even when their comment text matches.
When thread and comment IDs are unavailable, identical job, location, and text snapshots count once;
different locations or messages remain separate observations.

Finding details load when Conversation or Changes opens and refresh when review history changes. The last successful details
for the same pull request remain visible with the loading or failure notice during a refresh. A failed metadata
read leaves the diff and discussion available and offers **Retry**. Retention settings determine which files
and comments are available; see
[raw PR data retention](../reference/security.md#what-propr-stores).

An actionable license stage appears as a warning button in the application header. Open it for the expiry
or grace-period message and the licensing link. On the PR view, other installation notices also open from
the header. Escape or an outside click closes the disclosure.

## Finding risk

Each assessed finding carries three independent judgments and their reasons:

| Dimension | Values and meaning |
|---|---|
| Impact | Low: limited local inconvenience, or a maintenance cost without wrong behaviour of the current code. Moderate: bounded user or operational disruption. High: substantial service, security or data harm. Critical: catastrophic service, security or data harm. |
| Likelihood | Likely: ordinary use of the changed feature with its default configuration reaches the scenario. Possible: a supported input, configuration or sequence of steps that is not the default reaches it. Unlikely: the scenario needs a fault of another system (a network, an external provider or a database), a malformed or hand-built request that the clients of the reviewed product do not send, or a timing coincidence between concurrent operations. The reason contains the trigger. |
| Confidence | Low: limited evidence with substantial assumptions. Medium: supporting evidence with relevant assumptions. High: strong evidence with minor uncertainty. Certain: direct deterministic evidence without relevant unresolved assumptions. The reason identifies evidence and remaining assumptions. |

ProPR asks the reviewing model to rate likelihood from the trigger that the code shows, without assumptions about
environment, traffic, deployment or usage. A finding that reports no wrong behaviour of the current code, such as a
missing test, missing documentation, naming or a structural preference, has Low impact and the likelihood Possible, so
its risk is Low. The harm of a regression that a later change might introduce does not count towards impact. A confirmed Error can have Low risk when its consequence and
exposure are limited.

Likelihood describes the occurrence scenario. Unknown means evidence is insufficient; Not applicable means there is no
meaningful occurrence scenario. Finding confidence describes the strength of evidence that the finding is correct. It
is independent of the numeric investigation, verification and classification confidence values.

The `finding-risk-v2` rubric derives risk severity from impact and likelihood:

| Impact | Unlikely | Possible | Likely |
|---|---|---|---|
| Low | Low | Low | Low |
| Moderate | Low | Medium | Medium |
| High | Medium | High | High |
| Critical | High | High | Critical |

Findings rated under the earlier `finding-risk-v1` rubric keep their risk severity and their confidence. ProPR derives
their risk severity from the same matrix. The earlier rubric rated likelihood by how routine the conditions of the
scenario were and counted substantial maintenance harm as High impact. Risk filters and reviewer performance views
count the findings of both versions together.

Missing dimensions, reasons or provenance, unsupported rubric versions and Not applicable likelihood
produce Unassessed risk. Known dimensions remain visible. Historical findings and output from custom
prompts that omit assessments remain Unassessed; ProPR does not infer their risk from classification.
ProPR records `finding-risk-v2` on every assessment that a review produces, including assessments produced under a
[prompt override](#customising-the-review-prompt). If an override contains a copy of the earlier rubric text, the
reviewing model rates findings by the earlier definitions, and ProPR still records their assessments as
`finding-risk-v2`.

ProPR resolves fresh correctness confidence from independent verification evidence. The generating model's assessment
is provisional: verification can confirm or lower its confidence, not raise it. The verifier provides a reachable input
or state sequence, its observable consequence, exact source excerpts and an explanation of relevant counterevidence.
Certain requires complete evidence without unresolved material assumptions and a separate bounded contradiction check.
ProPR runs the same check for every Error or Warning that the verifier confirms, for a confirmation after the verifier's
last repository lookup, and for a finding that states that its trigger is not established. The last two conditions
remain on the finding as assumptions and limit its confidence to Medium. The check uses the configured Low effort
model, the verifier's repository lookups and its own time limit. A confirmed Error or Warning that would be published
at Medium or below, or Unassessed, goes to a second check on the configured High effort model. Each check uses the
reviewer runtime when its purpose is unavailable, recording the fallback.

Missing or malformed confidence evidence leaves a supported finding Unassessed and preserves its impact, likelihood
and classification. A check that fails, times out or answers unusably bounds confidence without removing an
independently supported finding. A check that answers with another verdict than a confirmation gives the finding the
disposition that verdict has for the verifier, so a claim the check finds not actionable or intended moves to the
summary. Source refutation removes the false claim. A confidence reason states the witness and the consequence first,
then the counterevidence and the unresolved assumptions. A reason longer than 1,024 characters ends after its last
complete sentence within that length. When no sentence ends after the first 512 characters, the reason ends after its
last complete word, followed by an ellipsis. A combined finding cannot inherit stronger confidence from a single
selected source. Historical carried-forward assessments retain their recorded values.

Synthesis requests reconsideration with a retained finding ID, a specific doubt and counterevidence. ProPR verifies each
challenged finding once, retaining the original producing pass's repository access and structured patch. A finding
whose challenge stays unresolved becomes summary-only; a refuted claim is excluded from inline comments and verified
summary claims.

Published findings start with severity, risk, impact, likelihood and confidence badges, followed by all
supported finding types. The original description
appears in its own paragraph. Under a client's **Post configuration**, **Finding badges** selects
**Image badges (Shields.io)**, the default, or **Plain gray badges**. Images use the flat-square style with
risk colors, blue finding types and gray severity and other assessments. Image alternative text describes
each value. Plain badges use inline code without requesting external images. The choice applies to all SCM
providers and complete findings included in summaries.

Assessment details expand to show a table with Assessment, Level and Reason columns and separate Risk,
Impact, Likelihood and Confidence rows. Risk states its derivation from impact and likelihood; the other rows
retain their recorded reasons. Findings without an assessment show severity, available finding types and description.

Review summaries preserve the conclusion and show a compact table of findings to report, risk levels and
confidence levels. A finding with a comment of its own does not appear again in the summary. On GitHub,
GitLab and Forgejo, the summary lists the findings without an inline comment in full, in the layout of a
finding comment with expandable assessment details: findings without a line, and on GitHub findings on
lines outside the diff. Azure DevOps posts every finding as a thread of its own, so its summary lists no
finding. The counts describe findings offered to the provider after publication policy evaluation.
Provider deduplication or individual posting failures can reduce the number posted. Missing evidence has
an Unassessed bucket; an empty set shows zero findings and None for both distributions.

Review traces and retained finding details show the same evidence. Code Quality provides risk
distributions and independent filters for each dimension. Reviewer Performance supports those filters,
series and matrix axes; [its evidence limits](reviewer-performance.md#evidence-limits) explain score availability.

ProPR starts review summaries with a **Fix first** entry for the highest assessed confirmed defect before the
conclusion. The entry requires a confirmed defect with scored risk and uses the first recorded defect when
several share that risk. ProPR orders the listed findings by risk with stable ties. The stored comment order and
publication ordinals do not change. Findings without a scored assessment remain Unassessed.

Exact local fixes are optional. A fix specifies complete original and replacement lines in one contiguous source
range, bound to the reviewed file and revision. Azure DevOps and GitHub publish matching native ranges; GitLab
uses explicit offsets around its new-side comment line. Forgejo displays the replacement under
**Suggested change** in an ordinary code block, with syntax highlighting for supported source languages.
Structured fixes with unknown or stale source or an unsuitable anchor use the same labeled format.
Unvalidated suggestion fences remain ordinary code.
An original and replacement that are identical after line-ending normalization produce no suggested-change block.
ProPR retains the finding and records the rejected patch independently. Indentation and internal whitespace remain
significant when comparing code.
The same finding remains available when no applicable fix can be offered. Code characters and indentation are
preserved. Review and synthesis guidance asks for concrete evidenced inputs, configurations or call paths,
keeps unverified preconditions explicit, and prevents a summary from strengthening its source claims.

Error means a confirmed defect, Warning means evidence of a defect with unresolved context, and Suggestion
means a concrete improvement. A confirmed defect remains Error when its risk is low; aggregate file investigation
confidence cannot change it into an improvement. Verification promotes a finding only when it explicitly
confirms a defect; confirmation of an actionable improvement preserves its improvement classification.

Error, Warning, Suggestion and Info remain the finding classification. Minimum classification to post
uses that classification. Risk assessment does not change verification or thread resolution policy, and Low
risk does not discard a finding. A client can set a minimum risk to post, which keeps findings with a lower
assessed risk out of the pull request.

## What happens during a review

```mermaid
flowchart TD
    A["Fetch the pull request diff"] --> B["Review changed files or groups"]
    B --> C["Validate comment structure"]
    C --> D["Relevance filter"]
    D --> E["Check against past thread decisions"]
    E --> F["Verify findings against the code"]
    F --> G["Summarize across files, remove duplicates"]
    G --> H["Final gate: publish, summary-only, or drop"]
    H --> I["Post comments and the summary"]
```

**Per file.** By default, ProPR reviews each changed file in its own conversation with the model.
It skips files matched by the repository's [exclusion patterns](repository-configuration.md),
files that the pull request only moves or renames, and files whose estimated input would not fit the model's
context budget. All three skips are recorded in the job protocol.

**Grouped files.** Turn on **Group file reviews (experimental)** in the client's System settings to let
changed files with call dependencies share a baseline review. ProPR uses Roslyn for C# and Tree-sitter
for supported languages. The planner uses available receiver and import information to find connections
between changed files. It prioritizes pairs with more calls across them. Files without a resolved connection
use the individual review path.

**Group review input token limit** defaults to 80,000 estimated tokens and accepts values from 1,000 to
100,000. ProPR uses the highest effort tier among the members and reserves room for output and tools.
The shared review uses the baseline review policy, member diffs, and the prefetched code and caller context
that fit. Large groups split to fit the selected model. When the member guidance or the review transcript
exceeds the budget, ProPR tries reducing supplementary context before falling back to individual file
reviews. A finding that cannot be assigned to a member also triggers individual reviews.

New jobs capture these settings at intake. The execution trace lists each group's member files. Runner
group summaries appear when the group finishes, and the runner trace batches contain its detailed events.
Findings retain their original file and line.
Configured additional passes keep their existing scope.

**Moved files.** A file counts as moved without changes when the provider reports it as renamed with its previous
path and ProPR confirms that its content did not change. With a repository workspace and on a runner, ProPR compares
the blob ids of the previous path at the merge base and of the new path at the head. Azure DevOps without a workspace
returns the blob ids with the files. On GitHub, GitLab and Forgejo, ProPR compares the two file contents, and GitHub
and Forgejo must also report no added and no deleted line. ProPR reviews a renamed file whose content it cannot read
on either side, and a renamed binary file. ProPR records a moved file in the job protocol with the reason
`Moved from <previous path> without content changes` and writes the number of these files into the summary. For a
file that the pull request renames and edits, the review receives the changed lines: the provider pairs the two
paths, and with a repository workspace and on a runner, ProPR diffs the previous and the new path together. When more
than half of the content changed, git does not pair the paths, and the diff shows the whole file as added.

**Failed file reviews.** The review of a file fails when a model call or a later step of that review returns an
error, for example when the model endpoint refuses the request. ProPR then runs the job again, up to
`AI_MAX_FILE_REVIEW_RETRIES` times in total, and each run reviews only the files that have no result yet. If file
reviews still fail in the last run, ProPR publishes the review of the other files and lists the files whose review
failed in the summary. ProPR reviews these files again in the next review of the pull request, as described under
incremental reviews. If no file was reviewed, ProPR publishes nothing on the pull request and the job fails. The
error message of the job contains the paths of the failed files and their errors. Restart the job once the cause is
fixed.

**Relevance filtering.** ProPR screens the model's comments before they reach your pull request.
Deterministic checks run first, and a second model call decides the ambiguous ones. If that call fails,
the filter keeps the comment and records that it ran degraded.

**Thread memory.** ProPR remembers how a comment thread on this pull request was resolved, so a point you
already rejected does not come back on a later review. Each memory records the resolution: you rejected
the concern and kept the code, or you marked it fixed. A rejection carries more weight than a fix when the
same point comes up again, and a rejection the discussion never stated plainly carries less. Memories
recorded before ProPR tracked resolutions, and memories an administrator created by dismissing a pattern,
carry no resolution at all.

**Verification.** ProPR checks findings against the code before publication, once per file and again
across the whole pull request for anything that spans files. Both checks use the same judge, and a finding the judge
does not confirm is not posted. Per file, a judge on the model of the Verification purpose reads
the code at each finding, together with short excerpts that contain the symbols the finding names: from the files the
reviewing pass read, and from the same file outside the shown code. It decides four things: whether the finding is true, whether it leads to a concrete wrong
outcome, failure or maintainability defect that the author would fix, whether the pull request states the behaviour as
intended, and whether intended behaviour contradicts other functionality. Every
finding of every per-file review pass from which ProPR extracts a claim reaches the judge unless a known invariant
already contradicts it. Before it decides, the judge can make up to four read-only lookups in the repository: read a
file, search the code, or find references or a definition. Each finding therefore costs one to five model
calls, plus at most one output-budget retry. The judge requests `low` reasoning effort when the bundled
catalog advertises it for the exact model and the selected transport supports it. Other models, unknown
aliases and raw fallback clients use provider defaults. This decision is independent of the logical
model's configured effort. The initial output ceiling is 4,000 tokens, including reasoning. An
output-limit response or an unusable verdict whose measured output reaches the ceiling receives one
8,000-token retry. The retry retains completed lookups, allows no further lookups, and shares the claim's
120-second deadline. The job protocol records each lookup in an `evidence_judge_tool_call` event and each
exhausted output budget in an `evidence_judge_output_limit` event. Both attempts contribute to token usage.
The ceilings are [installation settings](../operate/configuration.md#evidence-judge-budgets).
The judge can also answer that the code it needs to decide is not in
its input. ProPR then publishes the finding if the pass that produced it read the repository with tools, and withholds
it if the pass had no tools. The inventory lens reviews without tools. A finding from which ProPR extracts no claim is withheld
without a verdict. ProPR reads the verdict from the JSON object in the judge's answer. If the end of that object is
damaged, for example by a stray quotation mark after the last quoted source line, ProPR reads the members before the
damage. When the judge cannot run, runs out of time or gives an unusable answer, the finding is withheld, and the
job protocol records a `verification_degraded` event for the file with the number of affected findings and the
reasons. Exhausting the retry records `judge_output_limit`. If the judge could decide none of a file's findings,
the file summary states that verification could not run. The job protocol records the verdict, the reason
and the line for each finding. Withheld findings retain their original comment, producing model and reason
as internal evidence, separately from publication candidates. Per-file checkpoints preserve that evidence
across job recovery, and completed job results retain final withheld evidence. Enabled Code Insights
collection includes it in withheld counts without assigning publication or precision credit.

After verification, ProPR merges findings that describe the same defect at nearly the same line. The job
protocol records each merge in a `finding_deduplication` event with the kept finding and the removed ones.

ProPR then posts one comment for a cause that the file reviews found in several places, for example a faulty helper
and each of its callers. The same mistake made independently in several places, such as a setting missing from three
deployment files, keeps one comment per place, because each place needs its own edit. One call on the model of the
Verification purpose groups the findings of the pull request by root cause. The comment of a group sits at the line where the cause is and keeps the suggested fix of the finding there.
Below its message, the comment lists the other places under `Also reported at:` with the first sentence of each finding.
The comment carries the highest classification of the group and the risk of its riskiest finding. It counts as
outside the changed lines only when all places of the group lie outside them. If the call fails or
its answer does not pass the checks, ProPR posts every finding as its own comment. The `finding_deduplication` event
records each group with the reason `root_cause`. The installation setting `AI_ROOT_CAUSE_GROUPING` turns the grouping
off.

On a runner, the judge runs on the default model the job manifest names, because a runner has no low-effort
binding, and its tokens are reported against the default model.

**Incremental reviews.** On a re-review, files with no new changes carry their previous results forward
instead of being re-reviewed and re-billed. A file whose review failed in the previous review has no result to
carry forward, so ProPR reviews it again in the next review, also when the file did not change. ProPR skips the
file when the pull request no longer contains it or an exclusion pattern matches it. If the review of the file keeps
failing, ProPR tries it again in every review, and the summary of each review lists it as failed. When the previous
review stopped before it reviewed every file, for example because a new push superseded it, ProPR reviews every file
of the pull request except the files that the stopped review reviewed and that did not change since. If ProPR cannot
compare the two revisions, it reviews every file.

Review history, duplicate detection and incremental result reuse are scoped to each client.
Manual review of an unchanged completed revision remains available.

## Why a finding did not get posted

A deterministic gate runs last, before publication. Every finding ends as **published**, **summary-only** or
**dropped**. A summary-only finding stays in the ProPR review without an inline comment, and the published summary
lists it when the pass that produced the finding wrote a summary line for it.

| Outcome | Applies to |
|---|---|
| Dropped | Findings the verification step contradicted |
| Summary-only | Findings the per-file judge did not confirm, judged true but without a concrete consequence, found intended without contradicting anything, or could not judge |
| Dropped | Findings the gate classifies as non-actionable, and "consider …"-style suggestions |
| Dropped | Repeated-pass findings where the passes disagreed and nothing supported the claim |
| Summary-only | Cross-file findings without verified supporting evidence |
| Summary-only | Broad categories: architecture, documentation, test, UI, configuration, robustness |
| Summary-only | Anything whose verification was degraded or inconclusive |
| Published | Everything else |

Six per-client filters run after the gate, all of them in [what you can tune](#what-you-can-tune): the
**minimum classification to post**, the **minimum risk to post**, the **destination of finding types**, whether
findings outside the changed lines are posted, the **maximum findings to post**, and whether outbound SCM commenting
is enabled at all. A finding the first five hold back stays in the ProPR review, and the published summary reports
how many were held back and why. ProPR counts a finding that several filters hold back once, under the first of them
in this order.
A finding whose types have the destination summary is not posted as a comment. The published summary lists it
under "Findings listed here and not posted as comments" with its file and line, the name of its type and the
first sentence of its message. For a comment of a root-cause group, the line also names up to three other places of
the group and the number of the remaining ones. The list holds at most 15 findings and gives the number of the
remaining ones. A finding that another filter holds back is not listed.
After the filters, ProPR does not post a cross-file finding of the synthesis step when every finding it rests on is
posted as a comment or listed in the summary, because those comments already state it. Its place under the maximum
findings to post goes to the next finding. The ProPR review keeps the cross-file finding with the reason
`restates_published_findings`, and the published summary does not count it as held back. If a filter holds back one
of the findings it rests on, ProPR posts the cross-file finding like any other finding. The summary links to the review once
`MEISTER_PUBLIC_BASE_URL` gives the installation its address - see
[public URL and browser origins](../operate/configuration.md#public-url-and-browser-origins).

A dropped finding also has to leave the summary. ProPR writes the summary before the gate runs, so the
summary can describe a finding the gate then rules out. Where that happens, the synthesis model rewrites the
summary without the dropped findings in one more call. If that call fails, ProPR replaces the narrative with a
short note saying how many candidates were dropped.

The client dashboard's 30-day finding count uses findings in persisted completed review results whose
completion time is at or after the window start and before the window end. It does
not count SCM comments, so disabling comment posting does not remove reviewed findings from the metric.

The review's protocol records every one of these decisions - see
[what to look at when a review misbehaves](../operate/observability.md#what-to-look-at-when-a-review-misbehaves).

If your symptom is not in this section, start from [troubleshooting](../operate/troubleshooting.md).

## What you can tune

Everything below is set in the management UI. Unless noted, the scope is one client.

| Setting | Where | Effect |
|---|---|---|
| Logical model per purpose | Tenant or client | Which model does review generation, triage, verification and embeddings - see [purposes, reasoning levels and protocol](../ai/purposes.md) |
| Reasoning level | Per review pass, purpose assignment, logical model and configured model | How hard the model thinks for the calls the place applies to; the first place that sets a level wins, and the evidence judge uses `low` where the model lists it - see [reasoning level](../ai/purposes.md#reasoning-level) |
| Baseline reasoning level | Per client | Level of the baseline review pass when neither the purpose assignment nor the logical model of the file's tier sets one, not set by default - see [reasoning level](../ai/purposes.md#reasoning-level) |
| Review aggressiveness | Per client | `Calm`, `Balanced` or `Assertive`. Calm keeps only what passes the strictest certainty gate; Balanced adds design-level observations; Assertive keeps those and lets less certain findings through |
| Review temperature | Crawl and webhook configurations | More deterministic or more creative than the model default, `0.0`–`2.0` |
| Multi-pass union | Per client | Review higher-complexity files across several independent passes and union the findings before deduplication. Costs more per file |
| Review pass list | Per client | Which extra passes run, on which model, and with which lens - see [Review passes](#review-passes) |
| Output language | Per client | The language the review writes in - see [Output language](#output-language) |
| Linked work items and issues | Per client | Pulls the work items or issues linked to the pull request into the review context, so the change is judged against its intended direction. On by default |
| Exclusion rules | Per repository | Glob patterns read from the repository - see [configuring ProPR from your repository](repository-configuration.md) |
| Concurrent reviews | Per tenant | How many reviews of the tenant run at the same time. A platform administrator sets it - see [tenant review limits](#tenant-review-limits) |
| Maximum review duration | Per tenant | How long one review of the tenant runs before it ends with the files it has reviewed. A platform administrator sets it - see [tenant review limits](#tenant-review-limits) |
| Minimum classification to post | Per client | Findings below it stay out of the pull request but remain visible in the ProPR review, and the published summary reports how many were held back. Order, high to low: error, warning, suggestion, info |
| Minimum risk to post | Per client | Findings whose assessed risk is below it stay out of the pull request but remain visible in the ProPR review. Order, high to low: critical, high, medium, low. A finding without a complete risk assessment is posted. Low by default, which posts every finding |
| Destination of finding types | Per client | For each finding type, findings are posted as comments, listed in the review summary, or kept in the ProPR review. A finding with several types takes the most visible destination. Requests for missing tests and documentation are listed in the summary by default; every other type is posted as a comment |
| Maximum findings to post | Per client | The largest number of findings posted as comments on one pull request. When more findings remain after the other settings, ProPR posts the highest ranked ones and keeps the others in the ProPR review, and the published summary reports how many were held back. The rank compares the classification, then the likelihood, then the number of places that one comment stands for, and then the risk. A finding without a risk assessment ranks with the likelihood Possible and the risk Medium. Findings listed in the summary do not count. 20 by default; an empty value posts every finding |
| Auto-resolve severities | Per client | Comments of the chosen severities are posted and then immediately resolved with a note. Azure DevOps, GitHub and GitLab; on Forgejo the setting is a no-op |
| Do not post findings outside the changed lines | Per client | Keeps findings in pre-existing code away from the diff out of the pull request. They stay visible in the ProPR review. Off by default - see [findings outside your changes](#findings-outside-your-changes) |
| Resolving comment threads | Per client | What ProPR does with its own threads once a finding is acted on: resolve quietly (default), resolve with an explanation, or leave them alone. On the first two a question you ask is answered; leaving them alone switches the pass off, so nothing is answered - see [how a review gets triggered](how-it-works.md#how-a-review-gets-triggered) |
| SCM comment posting | Per client | Run reviews without publishing anything |
| Review every pushed update | Per client | Whether pushes after the first one start another automatic review. Off by default - see [how a review gets triggered](how-it-works.md#how-a-review-gets-triggered) |
| Budget caps | Per client | Monthly, per-pull-request and per-increment soft and hard USD caps |
| Tenant budget caps | Per tenant | A monthly soft and hard USD cap over the spend of every client in the tenant |
| Review limits | Per client | Bounds on the size of a review: changed files, changed lines, diff bytes, reviews per pull request per hour, and repository size |

**Budget caps in detail.** ProPR holds a job at admission when a hard cap has already been reached, or
when the monthly or per-pull-request soft cap has. A held job does not resume by itself: an operator
restarts it once budget is free. The per-increment soft cap does not hold a job at admission. It stops a
running job from scanning further files and concludes it with a summary. A hard cap cuts further model
calls in all three scopes. Setting caps and the Budget and Spend views require a commercial license. Caps
already set are enforced in every edition - see
[editions and licensed features](../reference/editions.md).

**The tenant scope.** A tenant carries its own monthly soft and hard cap over the spend of every client in
it. ProPR evaluates it after the three client scopes, so a client cap that is also reached is the one
reported on the held job. A tenant soft cap holds a not-yet-started job at admission, on the same terms as
the client monthly soft cap, and leaves running work alone: a review, a thread pass or a mention answer
already under way finishes. A tenant hard cap holds every client of the tenant at admission and also cuts
further model calls in a running review, a thread pass and a mention answer alike. A tenant administrator sets the
caps on the tenant's Budget section. Raising a cap is what gives the tenant more room for the rest of the
month. The tenant Spend view measures the aggregate against these caps and reports the sum of the client
caps beside them.

Every scope totals all three units of work over a pull request: the file review, the thread pass that
answers the conversation, and the answer to an `@propr` mention. A thread pass is held, cut and restarted
on the same terms as a review. What it spent per thread is in its own trace, reachable from the pull
request's review view.

A mention answer is metered the same way, and only a hard cap stops it. A soft cap lets the answer through
and records that it was written past the threshold. A hard cap makes ProPR post a short reply saying the
budget for the period is used up, without calling the model. A stopped answer is not held for a restart.
The job ends there; ask again once an administrator raises the cap. An answer whose increment cannot be
determined counts toward the client and pull-request totals, and toward no per-increment cap.

**Approximate spend.** The Spend view of a client marks the spend of a month as approximate when part of the
usage has no price, has estimated tokens, or is priced with a rate that stands in for a missing one, such as
the input rate for cached input. Usage without a price adds nothing to the spend and to the caps. Estimated
tokens, such as those of a chat answer that the user stopped before the provider reported its usage, add
their estimated cost. ProPR checks the monthly caps of the client and the tenant against the same spend.

**Review limits in detail.** ProPR measures a review after the repository is fetched and the files carried forward
from an earlier review are removed, and before any model call. A renamed file counts the lines and the diff that
the pull request changes in it. A file that the pull request only moves counts no line, but it counts toward the
changed-file bound. A review over the changed-file, changed-line or diff-size bound ends in the **Not started**
state. The job carries the reason, and ProPR
posts it on the pull request as a review without findings, naming the measured value, the bound and what to
do: split the pull request, or raise the bound. A review refused on the repository-size bound has a different
remedy, because splitting the pull request leaves the repository the size it is: make the repository smaller,
or raise that bound. The per-client comment-posting setting governs that notice like every other comment.
Restarting a refused review refuses it again until the measurement is at or below the bound, either because
the pull request or the repository is smaller than it was, or because the bound was raised to at least the
measured value.

ProPR counts a refused review as the review of that pull request head. A crawl or a webhook therefore starts
no second review of the same head while the client's review limits are unchanged: the head measures the same
on every attempt, and every attempt fetches the repository again and posts the notice again. ProPR reviews
the head again once the head changes, once an administrator changes a review limit, or once somebody restarts
the refused review from the review record.

The diff-size bound counts the bytes of the unified diff exactly as ProPR obtains it, from the SCM host or
from the mirror the review runs against. An SCM host also renders the diff for reading in its web interface,
and that rendering can differ in size from the payload, so the size a pull request shows there is not the
measured one.

A pull request that has already started its hourly number of reviews is held in the **Waiting** state
instead, carrying the time it becomes admissible. It starts by itself once that time has passed, and no
comment is posted for a wait. This is what a push burst meets: the pushes are reviewed, one per window.

ProPR counts the reviews it ran for that pull request in the hour: a review that is running, and a review
that made at least one model call, in whatever state that review ended. A review that made no model call is
left out of the count, so a queued review, a review refused on a size bound and a review waiting here leave
the hour free.

ProPR applies the repository-size bound while it transfers the repository onto the host that runs the
review. About once a second it measures what git has written so far: the mirror during the fetch, and the
working copy during the checkout. At the first measurement past the bound it stops git and deletes what that
transfer wrote, because a partial mirror or checkout cannot back a review. ProPR measures the directory once
more after each transfer has ended, so the bound also holds for a repository that arrives between two
measurements. Before it fetches into a mirror it already keeps, ProPR measures that mirror and refuses the
review without transferring anything when the mirror is already larger than the bound.

Every review measures the repository as it stands at that moment, and ProPR stores no size between reviews.
Making a repository smaller leaves the pull request head as it was, so ProPR starts a review refused on this
bound again from a restart or from a raised bound. Setting these bounds needs no licence: they protect the
installation.

### Tenant review limits

A platform administrator sets two limits on the reviews of a tenant, in the **Review limits** section of the tenant
or through the [API](../reference/api.md#tenant-review-limits). Tenant administrators see both values in that section
and cannot change them.

**Concurrent reviews.** ProPR runs at most this many review jobs of the tenant at the same time. Reviews that run in
process and reviews leased to runners count together. Thread passes and answers to `@propr` mentions are not counted.
A review beyond the limit stays in the queue and starts when a running review of the tenant finishes, and the reviews
of other tenants start as usual in the meantime. The limits of the installation apply as well: the licensed number
of concurrent reviews, and `WORKER_MAX_CONCURRENT_REVIEW_JOBS` on each instance. A new limit applies to the next
review that starts. Reviews that are running when the limit changes continue.

**Maximum review duration.** The time counts from the moment the review starts processing. Once it has passed, the
review starts no further file and no pull-request-wide pass. Files that are being reviewed at that moment are
finished. The review then writes its summary over the files it reviewed and publishes the findings it has. ProPR adds
a note to the summary that the review reached the maximum review duration, with the number of files it did not
review. The summary on the pull request also contains the paths of these files. The job ends as completed, and ProPR
records the reason `timeLimitReached` on the job and shows it on the review record. A review on a runner ends at the
same deadline, because the lease carries the time that is left. A runner of an earlier release does not read it and
reviews every file.

`REVIEW_LEASE_MAX_REVIEW_DURATION_MINUTES` is a separate ceiling for the whole installation. A review that runs past
that ceiling is stopped and fails, as described under
[review job leases](../operate/configuration.md#review-job-leases). Set the maximum review duration of a tenant well
below that ceiling. The files in progress at the deadline and the summary take further time, and a review that
reaches the ceiling during that time fails.

### Output language

The **Output language** setting on the client's System tab is the language ProPR writes its review prose
in. It is a language tag such as `en`, `de` or `pt-BR`, and it defaults to `en`.

The setting reaches every place the model writes for a reader: the finding messages and assessment reasons posted as threads,
the pull-request summary, the replies ProPR leaves when it closes or continues a thread, the answers to
`@propr` mentions, and the thread-memory summaries a later review reads back. All of them use the
configured language, so one review does not arrive part German and part English.

ProPR never guesses the language from the pull request. A change whose title, comments and code are in
different languages would otherwise produce a different result on every call.

The fixed text ProPR adds around the model's prose stays English whatever you configure: the classification
label on each comment (`ERROR:`, `WARNING:`, `SUGGESTION:`, `INFO:`), the risk dimension labels and values,
the `**AI Review Summary**` heading of the Azure DevOps summary, the `ProPR Review` heading of the GitHub,
GitLab and Forgejo summary, and the notes about verification, carried-forward files and budget caps. ProPR
matches the severity prefix and the `**AI Review Summary**` heading as data on pull requests it has already
commented on. A re-review uses the prefix to recognise its own comment and avoid posting it twice, and the
heading to keep ProPR's own summary out of its recall measurements. Translating either would break those
checks on every pull request that already exists.

### Findings outside your changes

A review reads whole files, not the diff alone, so it can find something real in code the pull request
never touched. ProPR classifies those findings by comparing the line against the pull request's changed
ranges, without asking the model, and labels a finding far from every changed range as pre-existing code.
Context lines within a few lines of an edit count as part of the change.

By default ProPR posts such a finding with that label. To keep your pull requests to the change itself,
turn on **do not post findings outside the changed lines**. The findings then stay in the ProPR review,
where the job protocol lists them with the same label, and the pull request summary reports the count.

A finding ProPR cannot place against a changed range carries no label and is posted. That covers a finding
with no line number, and a finding in a file this pull request does not change at all.

A label survives later reshaping. ProPR consolidates one concern found in several files into a single
pull-request-level comment, and on a provider that only anchors comments on inserted lines it rewrites the
rest the same way. Neither carries a line number afterwards, and both keep their label, so the setting
holds them back like any other finding. A consolidated comment keeps a label only when every finding in it
agrees; a mixed group carries none and is posted.

On GitHub, a review comment has to sit on a line of the pull request's diff: an added line, or one of the
three unchanged lines GitHub shows around each change. Before publishing, ProPR compares each finding with
the diff of the reviewed commit. A finding on any other line, including a line of a file the pull request
does not change, gets no inline comment, and the review summary lists it in full with its file and line. A
suggested change whose first or last line lies outside the diff appears as ordinary code in the comment. If
GitHub still refuses a line, for example after a push during publication, ProPR sends the review once more
with every finding in the summary.

### Review passes

Pass 1 is the review each changed file already gets, on the model for its complexity tier. The review
pass list adds independent passes on top of it. Each pass is another set of model calls on every file it
runs on, so the list is the most cost-sensitive setting on this page. Up to four entries; more are
refused.

Per entry you choose:

| Field | What it decides |
|---|---|
| Model | A [logical model](models.md) by name, which brings its own reasoning effort, or a connection and model chosen directly, with a reasoning effort set on the pass |
| Lens | `None`, `Security`, `ProRV` or `Inventory` - which prompt the pass runs, and which files it applies to |
| Scope | `Per-file`, or `PR-wide` for one pass over the whole change set |
| Shadow | Whether the pass runs without publishing anything |

The lens decides both the prompt and the files:

- **None** - a plain resample of the ordinary review prompt. Runs only on files triage placed in the
  Medium or High complexity tier.
- **Security** - a security-specialist prompt, on files a security screen flagged by path, by content
  marker, or because triage escalated them. Complexity tier does not matter.
- **ProRV** - the knowledge lens. It screens the file against a catalog embedded in the product,
  per-language checks derived from CodeQL plus GitHub Actions attack classes, and hands the reviewer the
  checks that apply as focused guidance. A file the catalog matches nothing for is skipped for that pass.
  Any complexity tier.
- **Inventory** - the diff-only lens. The pass reads the file's diff text and works from that alone: it
  gets no repository tools and answers in one turn. It reports every plausible defect it can name, with
  classification independent of confidence. It produces a candidate list that deduplication,
  verification and the publication gate then filter. This trades precision per comment for coverage of
  the changed lines. It runs on any text file with a diff, at any complexity tier, and skips binary files.

Scope decides where the pass runs. A per-file pass runs alongside the baseline on each file it is in
scope for, and its findings are unioned with the baseline before deduplication; per-file passes only
fan out when **Multi-pass union** is on for the client. A PR-wide pass instead runs once over the whole
change set before the cross-file summary, and runs whether or not multi-pass union is on.

A shadow pass runs in full and records its findings in the job protocol. ProPR drops them before
deduplication and the publication gate, so nothing a shadow pass produces reaches your pull request, and
it can never suppress a finding a real pass made. Use one to try a model or a lens on live pull requests
without changing what your team sees. It costs full tokens.

## Customising the review prompt

You can replace the prompts ProPR sends per client, under the client's **Prompt Overrides** tab. An
override replaces one named segment in full. The model sees what you enter in place of the built-in text.

| Prompt key | Replaces the instructions for |
|---|---|
| `SystemPrompt` | The reviewer's standing brief: what it is looking for and how it must report it |
| `AgenticLoopGuidance` | How the reviewer uses its context-gathering tools before it decides |
| `PerFileContextPrompt` | How one changed file and its surrounding context are framed |
| `QualityFilterSystemPrompt` | The text-only screening call that judges whether a produced comment is worth posting. Live reviews do not make this call, because the per-file judge decides every finding |
| `SynthesisSystemPrompt` | The cross-file pass that summarises findings and removes duplicates |
| `MemoryReconsiderationSystemPrompt` | The pass that re-judges draft findings against how similar threads were settled before |

One override per client per key. Saving a second for the same key is refused. Delete an override to
return that segment to the built-in text.

An override has three consequences:

- Overriding `SystemPrompt` replaces the whole assembled brief, so the repository instruction files, the
  dismissed-finding patterns and the client's own system message are no longer injected into it. If you
  rely on any of those, restate them in the override.
- Every key except `SynthesisSystemPrompt` and `MemoryReconsiderationSystemPrompt` carries the client's
  review-aggressiveness setting. An override is fixed text, so aggressiveness stops affecting the stage
  you overrode.
- An override keeps the text it was saved with. When a ProPR release changes the built-in text of a segment,
  for example the definitions of the [finding risk rubric](#finding-risk), the segment you overrode keeps
  your text.

A poor override degrades every review the client runs. For team conventions - "we do not use exceptions
for control flow", "be strict about migrations" - use
[repository instruction files](repository-configuration.md) instead. They live with the code and apply
only where they are relevant.
