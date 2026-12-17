// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using Azure.Core;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     The Azure DevOps comment writer starts threads, posts replies and sets thread statuses with a connection of the
///     user's personal token, refuses a token of the connection's identity, and reports the exceptions of the client as
///     failures of the write.
/// </summary>
public sealed class AdoPullRequestCommentWriterTests
{
    private const string OrganizationUrl = "https://dev.azure.com/testorg";
    private const string PersonalToken = "alice-pat";

    private static readonly Guid AliceIdentity = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid ServiceIdentity = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private readonly GitHttpClient _gitClient = Substitute.For<GitHttpClient>(new Uri(OrganizationUrl), new VssCredentials());
    private readonly List<(string OrganizationUrl, string Token)> _sessions = [];

    [Fact]
    public async Task PostGeneralAsync_StartsAnActiveThreadWithoutAFileWithThePersonalToken()
    {
        GitPullRequestCommentThread? sent = null;
        this._gitClient.CreateThreadAsync(
                Arg.Do<GitPullRequestCommentThread>(thread => sent = thread), "project", "repository", 7, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new GitPullRequestCommentThread { Id = 12, Comments = [new Comment { Id = 1 }] });
        var sut = this.CreateWriter();

        var written = await sut.PostGeneralAsync(Target(), new ProviderWriteCredential(PersonalToken), "Please rename the variable.", default);

        Assert.Equal(new PullRequestCommentWritten("1", "12"), written);
        Assert.Equal((OrganizationUrl, PersonalToken), Assert.Single(this._sessions));
        Assert.Equal(CommentThreadStatus.Active, sent!.Status);
        Assert.Null(sent.ThreadContext);
        Assert.Equal("Please rename the variable.", Assert.Single(sent.Comments).Content);
    }

    [Fact]
    public async Task PostFileThreadAsync_StartsAThreadWithTheChangeOfTheFileInTheIterationOfTheAnchor()
    {
        this.StubChanges(new GitPullRequestChange { ChangeTrackingId = 4, Item = new GitItem { Path = "/src/pricing.ts" } });
        GitPullRequestCommentThread? sent = null;
        this._gitClient.CreateThreadAsync(
                Arg.Do<GitPullRequestCommentThread>(thread => sent = thread), "project", "repository", 7, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new GitPullRequestCommentThread { Id = 14, Comments = [new Comment { Id = 1 }] });
        var sut = this.CreateWriter();

        var written = await sut.PostFileThreadAsync(Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 12), "Text", default);

        Assert.Equal(new PullRequestCommentWritten("1", "14"), written);
        Assert.Equal((OrganizationUrl, PersonalToken), Assert.Single(this._sessions));
        Assert.Equal(CommentThreadStatus.Active, sent!.Status);
        Assert.Equal("/src/pricing.ts", sent.ThreadContext.FilePath);
        Assert.Equal(12, sent.ThreadContext.RightFileEnd.Line);
        Assert.Equal(4, sent.PullRequestThreadContext.ChangeTrackingId);
        Assert.Equal("Text", Assert.Single(sent.Comments).Content);
    }

    [Fact]
    public async Task PostFileThreadAsync_FileWithoutAChangeInTheIteration_IsAnAnchorRefusalWithoutAWrite()
    {
        this.StubChanges(new GitPullRequestChange { ChangeTrackingId = 2, Item = new GitItem { Path = "/src/cart.ts" } });
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 12), "Text", default));

        Assert.Equal(PullRequestWriteFailure.AnchorRefused, failure.Failure);
        await this._gitClient.DidNotReceiveWithAnyArgs().CreateThreadAsync(default!, default(string)!, default(string)!, default, default, default);
    }

    [Fact]
    public async Task PostFileThreadAsync_PositionRefusedByAzureDevOps_IsAnAnchorRefusal()
    {
        this.StubChanges(new GitPullRequestChange { ChangeTrackingId = 4, Item = new GitItem { Path = "/src/pricing.ts" } });
        this._gitClient.CreateThreadAsync(Arg.Any<GitPullRequestCommentThread>(), "project", "repository", 7, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.BadRequest, "The line is outside the file.", null));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 12), "Text", default));

        Assert.Equal(PullRequestWriteFailure.AnchorRefused, failure.Failure);
        Assert.Equal(400, failure.ProviderStatus);
    }

    // The writer reads the changes of the iteration before it sends the comment, so a failed read wrote nothing.
    [Fact]
    public async Task PostFileThreadAsync_ChangesNotReadInTime_IsUnavailableWithoutAWrite()
    {
        this._gitClient.GetPullRequestIterationChangesAsync(
                "project", "repository", 7, 3, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("The request timed out."));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 12), "Text", default));

        Assert.Equal(PullRequestWriteFailure.Unavailable, failure.Failure);
        await this._gitClient.DidNotReceiveWithAnyArgs().CreateThreadAsync(default!, default(string)!, default(string)!, default, default, default);
    }

    [Fact]
    public async Task PostFileThreadAsync_RevisionWithoutAnIteration_IsRefusedWithoutASession()
    {
        var sut = this.CreateWriter();
        var anchor = Anchor(PullRequestDiffSide.New, 12) with { Revision = new PullRequestViewRevision("head-sha", "base-sha") };

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            Target(), new ProviderWriteCredential(PersonalToken), anchor, "Text", default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Empty(this._sessions);
    }

    [Fact]
    public void BuildFileThreadContexts_OldSide_UsesTheLeftPositionsWithThePathAtTheHead()
    {
        var anchor = Anchor(PullRequestDiffSide.Old, 12) with { StartLine = 10 };

        var (context, pullRequestContext) = AdoPullRequestCommentWriter.BuildFileThreadContexts(anchor, 4, 3);

        Assert.Equal("/src/pricing.ts", context.FilePath);
        Assert.Equal((10, 1, 12, 1), (context.LeftFileStart.Line, context.LeftFileStart.Offset, context.LeftFileEnd.Line, context.LeftFileEnd.Offset));
        Assert.Null(context.RightFileStart);
        Assert.Null(context.RightFileEnd);
        Assert.Equal(4, pullRequestContext.ChangeTrackingId);
        Assert.Equal((1, 3), (pullRequestContext.IterationContext.FirstComparingIteration, pullRequestContext.IterationContext.SecondComparingIteration));
    }

    [Fact]
    public void BuildFileThreadContexts_Selection_UsesItsColumnsOnTheRightFile()
    {
        var anchor = Anchor(PullRequestDiffSide.New, 12) with { StartColumn = 7, EndColumn = 11 };

        var (context, _) = AdoPullRequestCommentWriter.BuildFileThreadContexts(anchor, 4, 3);

        Assert.Equal((12, 7, 12, 11), (context.RightFileStart.Line, context.RightFileStart.Offset, context.RightFileEnd.Line, context.RightFileEnd.Offset));
        Assert.Null(context.LeftFileStart);
    }

    [Fact]
    public async Task ReplyAsync_PostsACommentIntoTheThread()
    {
        Comment? sent = null;
        this._gitClient.CreateCommentAsync(
                Arg.Do<Comment>(comment => sent = comment), "project", "repository", 7, 12, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new Comment { Id = 2 });
        var sut = this.CreateWriter();

        var written = await sut.ReplyAsync(Target(), new ProviderWriteCredential(PersonalToken), Thread(), "Done.", default);

        Assert.Equal(new PullRequestCommentWritten("2", "12"), written);
        Assert.Equal("Done.", sent!.Content);
    }

    [Theory]
    [InlineData(PullRequestThreadStatuses.WontFix, CommentThreadStatus.WontFix)]
    [InlineData(PullRequestThreadStatuses.ByDesign, CommentThreadStatus.ByDesign)]
    [InlineData(PullRequestThreadStatuses.Pending, CommentThreadStatus.Pending)]
    public async Task SetStatusAsync_SetsTheStatusOfTheThread(string status, CommentThreadStatus expected)
    {
        GitPullRequestCommentThread? sent = null;
        this._gitClient.UpdateThreadAsync(
                Arg.Do<GitPullRequestCommentThread>(thread => sent = thread), "project", "repository", 7, 12, Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(new GitPullRequestCommentThread { Id = 12 });
        var sut = this.CreateWriter();

        await sut.SetStatusAsync(Target(), new ProviderWriteCredential(PersonalToken), Thread(), status, default);

        Assert.Equal(expected, sent!.Status);
    }

    [Fact]
    public async Task SetStatusAsync_UnknownStatusName_IsRefusedWithoutASession()
    {
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetStatusAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Thread(), "unknown", default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Empty(this._sessions);
    }

    [Fact]
    public async Task PostGeneralAsync_TokenOfTheConnectionIdentity_IsRefusedBeforeAnyWrite()
    {
        var sut = this.CreateWriter(personalIdentity: ServiceIdentity);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        await this._gitClient.DidNotReceiveWithAnyArgs().CreateThreadAsync(default!, default(string)!, default(string)!, default, default, default);
    }

    [Fact]
    public async Task PostGeneralAsync_ConnectionWithoutIdentity_IsRefusedBeforeTheTokenIsUsed()
    {
        var sut = this.CreateWriter();
        sut.ConnectionIdentityResolver = (_, _) => Task.FromResult<Guid?>(null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Contains("no identity for the source control connection", failure.Message, StringComparison.Ordinal);
        Assert.Empty(this._sessions);
        await this._gitClient.DidNotReceiveWithAnyArgs().CreateThreadAsync(default!, default(string)!, default(string)!, default, default, default);
    }

    [Fact]
    public async Task PostGeneralAsync_TokenWithoutIdentity_IsRefusedBeforeAnyWrite()
    {
        var sut = this.CreateWriter();
        sut.PersonalSessionResolver = (_, _, _) => Task.FromResult(new AdoPullRequestCommentWriter.PersonalSession(this._gitClient, null, null));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Contains("no identity for your token", failure.Message, StringComparison.Ordinal);
        await this._gitClient.DidNotReceiveWithAnyArgs().CreateThreadAsync(default!, default(string)!, default(string)!, default, default, default);
    }

    [Fact]
    public async Task PostGeneralAsync_ForbiddenAnswer_CarriesThePermissionOfAzureDevOps()
    {
        this._gitClient.CreateThreadAsync(Arg.Any<GitPullRequestCommentThread>(), "project", "repository", 7, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.Forbidden, "TF401027: You need the Git 'PullRequestContribute' permission.", null));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Contribute to pull requests", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TF401027", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplyAsync_UnauthorizedAnswer_IsATokenRefusal()
    {
        this._gitClient.CreateCommentAsync(Arg.Any<Comment>(), "project", "repository", 7, 12, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssUnauthorizedException("expired"));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReplyAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Thread(), "Done.", default));

        Assert.Equal(PullRequestWriteFailure.TokenRefused, failure.Failure);
    }

    [Fact]
    public async Task ReplyAsync_MissingThread_IsNotFound()
    {
        this._gitClient.CreateCommentAsync(Arg.Any<Comment>(), "project", "repository", 7, 12, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.NotFound, "TF401180", null));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReplyAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Thread(), "Done.", default));

        Assert.Equal(PullRequestWriteFailure.NotFound, failure.Failure);
    }

    [Fact]
    public async Task EditAsync_ReplacesTheTextOfTheCommentInItsThread()
    {
        Comment? sent = null;
        this._gitClient.UpdateCommentAsync(
                Arg.Do<Comment>(comment => sent = comment), "project", "repository", 7, 12, 1, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new Comment { Id = 1, Content = "Renamed." });
        var sut = this.CreateWriter();

        await sut.EditAsync(Target(), new ProviderWriteCredential(PersonalToken), Thread(), Thread().Comments[0], "Renamed.", default);

        Assert.Equal((OrganizationUrl, PersonalToken), Assert.Single(this._sessions));
        Assert.Equal("Renamed.", sent!.Content);
    }

    [Fact]
    public async Task DeleteAsync_DeletesTheCommentInItsThread_AndAMissingCommentIsNotFound()
    {
        this._gitClient.DeleteCommentAsync("project", "repository", 7, 12, 2, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.NotFound, "TF401181", null));
        var sut = this.CreateWriter();

        await sut.DeleteAsync(Target(), new ProviderWriteCredential(PersonalToken), Thread(), Thread().Comments[0], default);
        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.DeleteAsync(
            Target(), new ProviderWriteCredential(PersonalToken), Thread(), Thread().Comments[0] with { CommentId = "2" }, default));

        await this._gitClient.Received(1).DeleteCommentAsync("project", "repository", 7, 12, 1, Arg.Any<object>(), Arg.Any<CancellationToken>());
        Assert.Equal(PullRequestWriteFailure.NotFound, failure.Failure);
    }

    private static PullRequestLineAnchor Anchor(PullRequestDiffSide side, int line) =>
        new(new PullRequestViewRevision("head-sha", "base-sha", 3), "src/pricing.ts", "src/prices.ts", ChangeType.Rename, side, line, null, null, null, null);

    private void StubChanges(params GitPullRequestChange[] changes) =>
        this._gitClient.GetPullRequestIterationChangesAsync(
                "project", "repository", 7, 3, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new GitPullRequestIterationChanges { ChangeEntries = changes });

    private static PullRequestViewTarget Target() =>
        new(Guid.NewGuid(), Guid.NewGuid(), ScmProvider.AzureDevOps, "https://dev.azure.com", OrganizationUrl + "/", "project", "repository", 7);

    private static PullRequestViewThread Thread() =>
        new(
            "12",
            "12",
            PullRequestViewThreadKind.File,
            "/src/Cart.cs",
            5,
            "active",
            DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("1", "bob@example.com", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.")]);

    private AdoPullRequestCommentWriter CreateWriter(Guid? personalIdentity = null)
    {
        var sut = new AdoPullRequestCommentWriter(
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            Substitute.For<IClientScmConnectionRepository>(),
            Substitute.For<IClientScmScopeRepository>())
        {
            ConnectionIdentityResolver = (_, _) => Task.FromResult<Guid?>(ServiceIdentity),
            PersonalSessionResolver = (organizationUrl, token, _) =>
            {
                this._sessions.Add((organizationUrl, token));
                return Task.FromResult(new AdoPullRequestCommentWriter.PersonalSession(this._gitClient, personalIdentity ?? AliceIdentity, null));
            },
        };
        return sut;
    }
}
