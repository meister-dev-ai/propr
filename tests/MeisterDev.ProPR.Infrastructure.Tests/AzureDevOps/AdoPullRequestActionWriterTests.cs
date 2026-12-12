// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using Azure.Core;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     The Azure DevOps action writer sets the vote of the reviewer entry of the token's identity, with the five vote
///     values of Azure DevOps, and refuses a token of the connection's identity.
/// </summary>
public sealed class AdoPullRequestActionWriterTests
{
    private const string OrganizationUrl = "https://dev.azure.com/testorg";
    private const string PersonalToken = "alice-pat";

    private static readonly Guid AliceIdentity = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid ServiceIdentity = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private readonly GitHttpClient _gitClient = Substitute.For<GitHttpClient>(new Uri(OrganizationUrl), new VssCredentials());
    private readonly List<(string OrganizationUrl, string Token)> _sessions = [];

    [Theory]
    [InlineData(PullRequestVotes.Approve, 10)]
    [InlineData(PullRequestVotes.ApproveWithSuggestions, 5)]
    [InlineData(PullRequestVotes.WaitForAuthor, -5)]
    [InlineData(PullRequestVotes.Reject, -10)]
    [InlineData(PullRequestVotes.Reset, 0)]
    public async Task VoteAsync_SetsTheVoteOfTheReviewerEntryOfTheTokensIdentity(string vote, short expected)
    {
        IdentityRefWithVote? sent = null;
        this._gitClient.CreatePullRequestReviewerAsync(
                Arg.Do<IdentityRefWithVote>(reviewer => sent = reviewer), "project", "repository", 7, AliceIdentity.ToString("D"), Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(new IdentityRefWithVote { Vote = expected });
        var sut = this.CreateWriter();

        await sut.VoteAsync(Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(vote, null, null, null, false), default);

        Assert.Equal(expected, sent!.Vote);
        Assert.Equal((OrganizationUrl, PersonalToken), Assert.Single(this._sessions));
    }

    [Fact]
    public async Task VoteAsync_ForbiddenAnswer_CarriesThePermissionForVotes()
    {
        this._gitClient.CreatePullRequestReviewerAsync(
                Arg.Any<IdentityRefWithVote>(), "project", "repository", 7, Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.Forbidden, "TF401027: You need the Git 'PullRequestContribute' permission.", null));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, null, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Voting needs", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoteAsync_TokenOfTheConnectionsIdentity_IsRefusedBeforeTheVote()
    {
        var sut = this.CreateWriter(ServiceIdentity);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, null, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        await this._gitClient.DidNotReceiveWithAnyArgs()
            .CreatePullRequestReviewerAsync(default!, default(string)!, default(string)!, default, default(string)!, default, default);
    }

    private static PullRequestViewTarget Target() =>
        new(Guid.NewGuid(), Guid.NewGuid(), ScmProvider.AzureDevOps, "https://dev.azure.com", OrganizationUrl + "/", "project", "repository", 7);

    private AdoPullRequestActionWriter CreateWriter(Guid? personalIdentity = null) =>
        new(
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
}
