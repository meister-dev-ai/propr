// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using Azure.Core;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Comment = Microsoft.TeamFoundation.SourceControl.WebApi.Comment;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

public sealed partial class AdoPullRequestViewReaderTests
{
    private const string Organization = "https://dev.azure.com/acme";
    private const string Reviewed = "1111111111111111111111111111111111111111";
    private static readonly DateTime Created = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly Guid _proprIdentity = Guid.NewGuid();
    private readonly Guid _humanIdentity = Guid.NewGuid();
    private readonly string _repositoryId = Guid.NewGuid().ToString("D");
    private readonly GitHttpClient _git = Substitute.For<GitHttpClient>(new Uri(Organization), new VssCredentials());
    private readonly WorkItemTrackingHttpClient _workItems = Substitute.For<WorkItemTrackingHttpClient>(new Uri(Organization), new VssCredentials());

    [Fact]
    public async Task ReadOverviewAsync_MapsDescriptionBranchesRevisionAndLinkedItemsWithState()
    {
        var pullRequest = this.PullRequest();
        pullRequest.Title = "Update payments";
        pullRequest.Description = "Fixes the rounding. ![chart](https://dev.azure.com/acme/_apis/attachments/chart.png)";
        pullRequest.IsDraft = true;
        pullRequest.SourceRefName = "refs/heads/feature/payments";
        pullRequest.TargetRefName = "refs/heads/main";
        pullRequest.CreatedBy = new IdentityRef { Id = this._humanIdentity.ToString(), UniqueName = "ann@example.com", DisplayName = "Ann" };
        this.StubPullRequest(pullRequest);
        this.StubIterations(3, "head-3", "base-3");
        this._git.GetPullRequestWorkItemRefsAsync("project", this._repositoryId, 42, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new List<ResourceRef> { new() { Id = "7" }, new() { Id = "8" }, new() { Id = "7" } });
        this._workItems.GetWorkItemsAsync(
                Arg.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 7, 8 })), Arg.Any<IEnumerable<string>>(), Arg.Any<DateTime?>(),
                Arg.Any<WorkItemExpand?>(), Arg.Any<WorkItemErrorPolicy?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new List<WorkItem> { NewWorkItem(7, "Bug", "Rounding error", "Active"), NewWorkItem(8, "User Story", "Show totals", "Done") });

        var overview = await this.CreateReader().ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal("Update payments", overview.Title);
        Assert.Equal(pullRequest.Description, overview.Description);
        Assert.Equal(CodeReviewState.Draft, overview.State);
        Assert.Equal(new PullRequestIndexPerson("ann@example.com", "Ann"), overview.Author);
        Assert.Equal("feature/payments", overview.SourceBranch);
        Assert.Equal("main", overview.TargetBranch);
        Assert.Equal("https://dev.azure.com/acme/project/_git/payments/pullrequest/42", overview.WebUrl);
        Assert.Equal(new PullRequestViewRevision("head-3", "base-3", 3), overview.Revision);
        Assert.Equal(
        [
            new PullRequestViewLinkedItem("7", "Bug", "Rounding error", "Active", "https://dev.azure.com/acme/_workitems/edit/7"),
            new PullRequestViewLinkedItem("8", "User Story", "Show totals", "Done", "https://dev.azure.com/acme/_workitems/edit/8"),
        ], overview.LinkedItems);
    }

    [Fact]
    public async Task ReadOverviewAsync_WorkItemReadFails_ReturnsOverviewWithoutLinkedItems()
    {
        this.StubPullRequest(this.PullRequest());
        this.StubIterations(1, "head-1", "base-1");
        this._git.GetPullRequestWorkItemRefsAsync("project", this._repositoryId, 42, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new List<ResourceRef> { new() { Id = "7" } });
        this._workItems.GetWorkItemsAsync(
                Arg.Any<IEnumerable<int>>(), Arg.Any<IEnumerable<string>>(), Arg.Any<DateTime?>(), Arg.Any<WorkItemExpand?>(),
                Arg.Any<WorkItemErrorPolicy?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.Forbidden, "work items denied", null));

        var overview = await this.CreateReader().ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal("Change 42", overview.Title);
        Assert.Empty(overview.LinkedItems);
    }

    [Fact]
    public async Task ReadOverviewAsync_MoreThan200LinkedWorkItems_ReadsAllInBatchesOfAtMost200()
    {
        this.StubPullRequest(this.PullRequest());
        this.StubIterations(1, "head-1", "base-1");
        var linked = Enumerable.Range(1, 450).ToList();
        this._git.GetPullRequestWorkItemRefsAsync("project", this._repositoryId, 42, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(linked.Select(id => new ResourceRef { Id = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToList());
        var batches = new List<int[]>();
        this._workItems.GetWorkItemsAsync(
                Arg.Any<IEnumerable<int>>(), Arg.Any<IEnumerable<string>>(), Arg.Any<DateTime?>(), Arg.Any<WorkItemExpand?>(),
                Arg.Any<WorkItemErrorPolicy?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var batch = call.ArgAt<IEnumerable<int>>(0).ToArray();
                batches.Add(batch);
                return batch.Select(id => NewWorkItem(id, "Task", $"Task {id}", "Active")).ToList();
            });

        var overview = await this.CreateReader().ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal([200, 200, 50], batches.Select(batch => batch.Length));
        Assert.Equal(linked, batches.SelectMany(batch => batch));
        Assert.Equal(linked.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)), overview.LinkedItems.Select(item => item.Key));
    }

    [Fact]
    public async Task ReadConversationAsync_RangeOnTheRightFile_AndALineOnTheLeftFile_GiveTheirSideAndLines()
    {
        var range = NewThread(21, Created, CommentThreadStatus.Active, "/src/Cart.cs", null, this.NewComment(1, this._humanIdentity, "Range.", Created));
        range.ThreadContext.RightFileStart = new CommentPosition { Line = 10, Offset = 1 };
        range.ThreadContext.RightFileEnd = new CommentPosition { Line = 12, Offset = 1 };
        var removed = NewThread(22, Created, CommentThreadStatus.Active, "/src/Cart.cs", null, this.NewComment(1, this._humanIdentity, "Removed.", Created));
        removed.ThreadContext.LeftFileStart = new CommentPosition { Line = 7, Offset = 1 };
        removed.ThreadContext.LeftFileEnd = new CommentPosition { Line = 7, Offset = 9 };
        this.StubThreads(range, removed);

        var conversation = await this.CreateReader().ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        var threads = conversation.Threads.ToDictionary(thread => thread.ThreadId);
        Assert.Equal((12, null, 10), (threads["21"].Line, threads["21"].OldLine, threads["21"].StartLine));
        Assert.Equal((null, 7, null), (threads["22"].Line, threads["22"].OldLine, threads["22"].StartLine));
    }

    [Fact]
    public async Task ReadConversationAsync_MapsFileGeneralAndActivityThreadsAndLeavesDeletedOnesOut()
    {
        var edited = this.NewComment(1, this._humanIdentity, "Rename this method.", Created.AddMinutes(1));
        edited.LastContentUpdatedDate = Created.AddMinutes(5);
        var deleted = NewThread(
            14, Created.AddMinutes(6), CommentThreadStatus.Active, null, null, this.NewComment(1, this._humanIdentity, "Deleted thread.", Created));
        deleted.IsDeleted = true;
        this.StubThreads(
            NewThread(
                11, Created.AddMinutes(1), CommentThreadStatus.Active, "/src/Payments.cs", 12,
                edited,
                this.NewComment(2, this._humanIdentity, "Removed reply.", Created.AddMinutes(2), deleted: true),
                this.NewComment(3, this._proprIdentity, "Done.", Created.AddMinutes(3))),
            NewThread(
                12, Created.AddMinutes(4), CommentThreadStatus.Fixed, null, null,
                this.NewComment(1, this._humanIdentity, "Looks fine.", Created.AddMinutes(4))),
            NewThread(
                13, Created, CommentThreadStatus.Unknown, null, null,
                this.NewComment(1, Guid.NewGuid(), "Ann voted 10", Created, type: CommentType.System)),
            deleted,
            NewThread(
                15, Created.AddMinutes(7), CommentThreadStatus.Active, null, null,
                this.NewComment(1, this._humanIdentity, "Only comment removed.", Created, deleted: true)));

        var conversation = await this.CreateReader().ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        Assert.Equal(["13", "11", "12"], conversation.Threads.Select(thread => thread.ThreadId));
        var activity = conversation.Threads[0];
        Assert.Equal(PullRequestViewThreadKind.Activity, activity.Kind);
        Assert.Null(activity.Status);
        Assert.True(Assert.Single(activity.Comments).IsSystem);
        Assert.Equal("Ann voted 10", activity.Comments[0].Body);

        var file = conversation.Threads[1];
        Assert.Equal(PullRequestViewThreadKind.File, file.Kind);
        Assert.Equal("11", file.ProviderThreadId);
        Assert.Equal("/src/Payments.cs", file.FilePath);
        Assert.Equal(12, file.Line);
        Assert.Equal("Active", file.Status);
        Assert.Equal(new DateTimeOffset(Created.AddMinutes(1)), file.UpdatedAt);
        Assert.Equal(["1", "3"], file.Comments.Select(comment => comment.CommentId));
        var first = file.Comments[0];
        Assert.Equal("human@example.com", first.AuthorLogin);
        Assert.Equal("Human", first.AuthorDisplayName);
        Assert.Equal(this._humanIdentity, first.AuthorId);
        Assert.False(first.IsSystem);
        Assert.Equal(new DateTimeOffset(Created.AddMinutes(1)), first.PublishedAt);
        Assert.Equal(new DateTimeOffset(Created.AddMinutes(5)), first.EditedAt);
        Assert.Equal("Rename this method.", first.Body);
        Assert.Null(file.Comments[1].EditedAt);

        var general = conversation.Threads[2];
        Assert.Equal(PullRequestViewThreadKind.General, general.Kind);
        Assert.Null(general.FilePath);
        Assert.Null(general.Line);
        Assert.Equal("Fixed", general.Status);
    }

    [Fact]
    public async Task ReadConversationAsync_MarksProPrCommentsThroughIdentityAndProvenance()
    {
        var job = Guid.NewGuid();
        this.StubThreads(
            NewThread(
                21, Created, CommentThreadStatus.Active, "/src/Payments.cs", 3,
                this.NewComment(1, this._proprIdentity, "Finding.", Created),
                this.NewComment(2, this._humanIdentity, "Disagree.", Created.AddMinutes(1))),
            NewThread(
                22, Created.AddMinutes(2), CommentThreadStatus.Active, null, null,
                this.NewComment(1, this._humanIdentity, "Posted through a personal token.", Created.AddMinutes(2))),
            NewThread(
                23, Created.AddMinutes(3), CommentThreadStatus.Active, null, null,
                this.NewComment(1, this._humanIdentity, "Question.", Created.AddMinutes(3))));
        var ownership = ThreadOwnershipResolver.Create(
            [new PostedCommentOriginRow("22", "1", job), new PostedCommentOriginRow("99", "1", Guid.NewGuid())],
            ThreadOwnerIdentity.None,
            ProviderCommentIdScope.Thread);

        var conversation = await this.CreateReader().ReadConversationAsync(this.Target(), ownership, CancellationToken.None);

        Assert.Equal(this._proprIdentity, ownership.Identity.Id);
        var finding = conversation.Threads[0].Comments;
        Assert.True(finding[0].IsAiAuthored);
        Assert.Null(finding[0].OriginatingJobId);
        Assert.False(finding[1].IsAiAuthored);
        var posted = Assert.Single(conversation.Threads[1].Comments);
        Assert.True(posted.IsAiAuthored);
        Assert.Equal(job, posted.OriginatingJobId);
        var question = Assert.Single(conversation.Threads[2].Comments);
        Assert.False(question.IsAiAuthored);
        Assert.Null(question.OriginatingJobId);
    }

    [Fact]
    public async Task ReadOverviewAsync_ProviderDoesNotKnowThePullRequest_ThrowsNotFound()
    {
        this._git.GetPullRequestAsync(
                "project", this._repositoryId, 42, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<bool?>(),
                Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.NotFound, "TF401180: provider text", null));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            this.CreateReader().ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
        Assert.DoesNotContain("provider text", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadConversationAsync_ProviderRefusesTheCredentials_ThrowsRefused()
    {
        this._git.GetThreadsAsync("project", this._repositoryId, 42, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(AdoReadFailures.Denial(HttpStatusCode.Unauthorized, true));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            this.CreateReader().ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, failure.Failure);
    }

    [Fact]
    public async Task ReadOverviewAsync_ConnectionIsUnavailable_ThrowsRefusedWithoutReading()
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns((ClientScmConnectionCredentialDto?)null);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            this.CreateReader(connections).ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, failure.Failure);
        Assert.Empty(this._git.ReceivedCalls());
    }

    [Fact]
    public async Task ReadOverviewAsync_PullRequestOfAnotherRepository_ThrowsNotFound()
    {
        var pullRequest = this.PullRequest();
        pullRequest.Repository = new GitRepository { Id = Guid.NewGuid(), Name = "other" };
        this.StubPullRequest(pullRequest);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            this.CreateReader().ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    // The changes of the newest iteration list no line counts. A folder has no diff, and a renamed file carries its old
    // path.
    [Fact]
    public async Task ReadChangesAsync_ListsTheChangesOfTheNewestIterationWithTheOldPathOfARename()
    {
        this.StubIterations(3, "head-3", "base-3");
        this.StubChanges(
            new GitPullRequestChange { ChangeType = VersionControlChangeType.Edit, Item = new GitItem { Path = "/src/Payments.cs" } },
            new GitPullRequestChange
            {
                ChangeType = VersionControlChangeType.Rename | VersionControlChangeType.Edit, Item = new GitItem { Path = "/src/Totals.cs" },
                SourceServerItem = "/src/Sums.cs",
            },
            new GitPullRequestChange { ChangeType = VersionControlChangeType.Delete, Item = new GitItem { Path = "/src/Legacy.cs" } },
            new GitPullRequestChange { ChangeType = VersionControlChangeType.Add, Item = new GitItem { Path = "/docs", IsFolder = true } });

        var changes = await this.CreateReader().ReadChangesAsync(this.Target(), null, CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision("head-3", "base-3", 3), changes.Revision);
        Assert.Equal(
        [
            new PullRequestViewChangedFile("src/Payments.cs", null, ChangeType.Edit),
            new PullRequestViewChangedFile("src/Totals.cs", "src/Sums.cs", ChangeType.Rename),
            new PullRequestViewChangedFile("src/Legacy.cs", null, ChangeType.Delete),
        ], changes.Files);
        Assert.Empty(changes.Diffs);
    }

    // A comparison names the head commit of a reviewed revision, and Azure DevOps compares iterations, so the reader
    // compares the newest iteration with the newest iteration at that commit.
    // The diff version of a file names the Git objects of both sides of the change, with "-" for the side that an added or
    // deleted file lacks. A side without a valid object leaves the file without a diff version.
    [Fact]
    public async Task ReadChangesAsync_GivesEachFileTheGitObjectsOfBothSidesAsDiffVersion()
    {
        const string before = "1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a";
        const string after = "2B2B2B2B2B2B2B2B2B2B2B2B2B2B2B2B2B2B2B2B";
        this.StubIterations(3, "head-3", "base-3");
        this.StubChanges(
            new GitPullRequestChange
            {
                ChangeType = VersionControlChangeType.Edit, Item = new GitItem { Path = "/src/Payments.cs", OriginalObjectId = before, ObjectId = after },
            },
            new GitPullRequestChange { ChangeType = VersionControlChangeType.Add, Item = new GitItem { Path = "/src/New.cs", ObjectId = after } },
            new GitPullRequestChange
            {
                ChangeType = VersionControlChangeType.Delete, Item = new GitItem { Path = "/src/Legacy.cs", OriginalObjectId = before },
            },
            new GitPullRequestChange
            {
                ChangeType = VersionControlChangeType.Edit,
                Item = new GitItem { Path = "/src/Unknown.cs", OriginalObjectId = "0000000000000000000000000000000000000000", ObjectId = after },
            });

        var changes = await this.CreateReader().ReadChangesAsync(this.Target(), null, CancellationToken.None);

        Assert.Equal(
            [$"{before}:{after.ToLowerInvariant()}", $"-:{after.ToLowerInvariant()}", $"{before}:-", null],
            changes.Files.Select(file => file.DiffVersion));
    }

    [Fact]
    public async Task ReadChangesAsync_WithAComparison_ComparesWithTheIterationOfTheReviewedHead()
    {
        this.StubIterations(3, "head-3", "base-3");
        this._git.GetPullRequestIterationsAsync("project", this._repositoryId, 42, Arg.Any<bool?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(
                Enumerable.Range(1, 3)
                    .Select(id => new GitPullRequestIteration { Id = id, SourceRefCommit = new GitCommitRef { CommitId = id == 2 ? Reviewed : $"head-{id}" } })
                    .ToList());
        int? comparedIteration = null;
        this._git.GetPullRequestIterationChangesAsync(
                "project", this._repositoryId, 42, 3, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                comparedIteration = call.ArgAt<int?>(6);
                return Task.FromResult(new GitPullRequestIterationChanges { ChangeEntries = [] });
            });

        await this.CreateReader().ReadChangesAsync(this.Target(), Reviewed, CancellationToken.None);

        Assert.Equal(2, comparedIteration);
    }

    // Azure DevOps has no patch API. The diff of a renamed file is built from the content of the old path at the base and
    // of the new path at the head, and the line counts come from the diff.
    [Fact]
    public async Task ReadFileDiffAsync_RenamedFile_BuildsTheDiffFromTheOldPathAtTheBaseAndTheNewPathAtTheHead()
    {
        this.StubContent(
            new Dictionary<(string Path, string Version), string>
            {
                [("/src/Sums.cs", "base-3")] = "namespace Shop;\nclass Sums {}\n",
                [("/src/Totals.cs", "head-3")] = "namespace Shop;\nclass Totals {}\n",
            });

        var diff = await this.CreateReader().ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-3", "base-3", 3),
            new PullRequestViewChangedFile("src/Totals.cs", "src/Sums.cs", ChangeType.Rename), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.StartsWith("--- a/src/Sums.cs\n+++ b/src/Totals.cs\n", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("-class Sums {}", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+class Totals {}", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Equal(1, diff.Additions);
        Assert.Equal(1, diff.Deletions);
    }

    // The content is read as a stream with the size limit of a diff, so a larger file is unavailable as too large.
    [Fact]
    public async Task ReadFileDiffAsync_FileAboveTheSizeLimit_IsUnavailableAsTooLarge()
    {
        this.StubContent(
            new Dictionary<(string Path, string Version), string>
            {
                [("/data/export.csv", "base-3")] = "a\n",
                [("/data/export.csv", "head-3")] = new string('x', PullRequestViewFileContent.MaxBytes + 1),
            });

        var diff = await this.CreateReader().ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-3", "base-3", 3),
            new PullRequestViewChangedFile("data/export.csv", null, ChangeType.Edit), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, diff.Availability);
        Assert.Equal("The file is larger than 2 MiB, so ProPR shows no diff of it.", diff.Message);
    }

    // Content with a NUL byte in its first 8,000 bytes is binary, whatever the name of the file.
    [Fact]
    public async Task ReadFileDiffAsync_ContentWithANulByte_IsBinary()
    {
        this.StubContent(
            new Dictionary<(string Path, string Version), string>
            {
                [("/build/module.wasm", "base-3")] = "\0asm\u0001\0\0\0",
                [("/build/module.wasm", "head-3")] = "\0asm\u0001\0\0\0\u0001",
            });

        var diff = await this.CreateReader().ReadFileDiffAsync(
            this.Target(), new PullRequestViewRevision("head-3", "base-3", 3),
            new PullRequestViewChangedFile("build/module.wasm", null, ChangeType.Edit), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Binary, diff.Availability);
    }

    // A file that Azure DevOps does not find at a commit, or an answer without content, leaves the content unknown. The
    // diff is unavailable and does not show the other side as added or deleted.
    [Fact]
    public async Task ReadFileDiffAsync_MissingItemOrContent_IsUnavailable()
    {
        this._git.GetItemContentAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<VersionControlRecursionType?>(),
                Arg.Any<bool?>(), Arg.Any<bool?>(), Arg.Any<bool?>(), Arg.Any<GitVersionDescriptor>(), Arg.Any<bool?>(), Arg.Any<bool?>(),
                Arg.Any<bool?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<string>(2) switch
            {
                "/src/Missing.cs" => Task.FromException<Stream>(new VssServiceResponseException(HttpStatusCode.NotFound, "TF401174: not found", null)),
                "/src/Empty.cs" => Task.FromResult<Stream>(null!),
                _ => Task.FromResult<Stream>(new MemoryStream("class Other {}\n"u8.ToArray())),
            });
        var revision = new PullRequestViewRevision("head-3", "base-3", 3);

        var missing = await this.CreateReader().ReadFileDiffAsync(
            this.Target(), revision, new PullRequestViewChangedFile("src/Missing.cs", null, ChangeType.Edit), null, CancellationToken.None);
        var empty = await this.CreateReader().ReadFileDiffAsync(
            this.Target(), revision, new PullRequestViewChangedFile("src/Empty.cs", null, ChangeType.Edit), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, missing.Availability);
        Assert.Equal("Azure DevOps does not find the file src/Missing.cs at commit base-3.", missing.Message);
        Assert.Equal(FileDiffAvailability.ProviderUnavailable, empty.Availability);
        Assert.Equal("Azure DevOps returned no content for this file.", empty.Message);
    }

    private static WorkItem NewWorkItem(int id, string type, string title, string state) => new()
    {
        Id = id,
        Fields = new Dictionary<string, object> { ["System.WorkItemType"] = type, ["System.Title"] = title, ["System.State"] = state },
    };

    private static GitPullRequestCommentThread NewThread(
        int id,
        DateTime updated,
        CommentThreadStatus status,
        string? filePath,
        int? line,
        params Comment[] comments) => new()
    {
        Id = id,
        Status = status,
        LastUpdatedDate = updated,
        ThreadContext = filePath is null
            ? null
            : new CommentThreadContext { FilePath = filePath, RightFileStart = line is { } value ? new CommentPosition { Line = value } : null },
        Comments = comments.ToList(),
    };

    private Comment NewComment(short id, Guid author, string content, DateTime published, bool deleted = false, CommentType type = CommentType.Text)
    {
        var name = author == this._proprIdentity ? "ProPR" : author == this._humanIdentity ? "Human" : "Azure DevOps";
        return new Comment
        {
            Id = id,
            Author = new IdentityRef
                { Id = author.ToString(), DisplayName = name, UniqueName = $"{name.Replace(" ", string.Empty).ToLowerInvariant()}@example.com" },
            Content = content,
            PublishedDate = published,
            LastContentUpdatedDate = published,
            IsDeleted = deleted,
            CommentType = type,
        };
    }

    private GitPullRequest PullRequest() => new()
    {
        PullRequestId = 42,
        Title = "Change 42",
        Status = PullRequestStatus.Active,
        CreationDate = Created,
        Repository = new GitRepository { Id = Guid.Parse(this._repositoryId), Name = "payments" },
        LastMergeSourceCommit = new GitCommitRef { CommitId = "merge-head" },
        LastMergeTargetCommit = new GitCommitRef { CommitId = "merge-base" },
    };

    private void StubPullRequest(GitPullRequest pullRequest) =>
        this._git.GetPullRequestAsync(
                "project", this._repositoryId, 42, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<bool?>(),
                Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(pullRequest);

    private void StubContent(Dictionary<(string Path, string Version), string> items) =>
        this._git.GetItemContentAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<VersionControlRecursionType?>(),
                Arg.Any<bool?>(), Arg.Any<bool?>(), Arg.Any<bool?>(), Arg.Any<GitVersionDescriptor>(), Arg.Any<bool?>(), Arg.Any<bool?>(),
                Arg.Any<bool?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call => items.TryGetValue((call.ArgAt<string>(2), call.ArgAt<GitVersionDescriptor>(8).Version), out var content)
                ? Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)))
                : Task.FromException<Stream>(new InvalidOperationException("The item could not be read.")));

    // Every push creates an iteration, and a comparison compares iterations, so the revision list holds the iterations,
    // newest first. An iteration without a head commit is left out.
    [Fact]
    public async Task ReadRevisionsAsync_ListsTheIterationsNewestFirst()
    {
        this._git.GetPullRequestIterationsAsync("project", this._repositoryId, 42, Arg.Any<bool?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new GitPullRequestIteration
                {
                    Id = 1, SourceRefCommit = new GitCommitRef { CommitId = "head-1" }, Description = "Start", CreatedDate = Created,
                    Author = new IdentityRef { DisplayName = "Bob" },
                },
                new GitPullRequestIteration { Id = 2 },
                new GitPullRequestIteration
                {
                    Id = 3, SourceRefCommit = new GitCommitRef { CommitId = "head-3" }, Description = " Apply the discount ", CreatedDate = Created.AddHours(1),
                },
            ]);

        var revisions = await this.CreateReader().ReadRevisionsAsync(this.Target(), CancellationToken.None);

        Assert.Equal([("head-3", (int?)3), ("head-1", (int?)1)], revisions.Revisions.Select(revision => (revision.HeadSha, revision.Iteration)));
        Assert.Equal("Apply the discount", revisions.Revisions[0].Title);
        Assert.Equal("Bob", revisions.Revisions[1].Author);
        Assert.Equal(new DateTimeOffset(Created, TimeSpan.Zero), revisions.Revisions[1].CreatedAt);
        Assert.False(revisions.Truncated);
    }

    private void StubIterations(int newest, string head, string common)
    {
        this._git.GetPullRequestIterationsAsync("project", this._repositoryId, 42, Arg.Any<bool?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Enumerable.Range(1, newest).Select(id => new GitPullRequestIteration { Id = id }).ToList());
        this._git.GetPullRequestIterationAsync("project", this._repositoryId, 42, newest, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(
                new GitPullRequestIteration
                {
                    Id = newest, SourceRefCommit = new GitCommitRef { CommitId = head }, CommonRefCommit = new GitCommitRef { CommitId = common },
                });
    }

    private void StubChanges(params GitPullRequestChange[] changes) =>
        this._git.GetPullRequestIterationChangesAsync(
                "project", this._repositoryId, 42, Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(new GitPullRequestIterationChanges { ChangeEntries = changes.ToList() });

    private void StubThreads(params GitPullRequestCommentThread[] threads) =>
        this._git.GetThreadsAsync("project", this._repositoryId, 42, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(threads.ToList());

    private PullRequestViewTarget Target() => new(
        this._clientId, this._connectionId, ScmProvider.AzureDevOps, "https://dev.azure.com", Organization, "project", this._repositoryId, 42);

    private AdoPullRequestViewReader CreateReader(IClientScmConnectionRepository? connections = null) => new(
        connections ?? this.SelectedConnection(),
        Substitute.For<IClientScmScopeRepository>(),
        new VssConnectionFactory(Substitute.For<TokenCredential>()),
        NullLogger<AdoPullRequestViewReader>.Instance)
    {
        GitClientResolver = (_, _, _) => Task.FromResult(this._git),
        WorkItemClientResolver = (_, _, _) => Task.FromResult(this._workItems),
        AuthorizedIdentityResolver = (_, _, _) => Task.FromResult<Guid?>(this._proprIdentity),
        PolicyClientResolver = (_, _, _) => Task.FromResult(this.PolicyClient()),
    };

    private IClientScmConnectionRepository SelectedConnection()
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.AzureDevOps,
                    Organization, ScmAuthenticationKind.PersonalAccessToken, "Selected", "selected-fixture", true));
        return connections;
    }
}
