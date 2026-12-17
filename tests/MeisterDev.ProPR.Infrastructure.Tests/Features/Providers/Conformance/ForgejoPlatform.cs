// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>Forgejo with its REST API.</summary>
internal sealed class ForgejoPlatform : ScriptedPlatform
{
    /// <summary>The id of the review that holds a comment on a line.</summary>
    public const int ReviewId = 31;

    private const string ClientName = "ForgejoProvider";

    /// <inheritdoc />
    public override PullRequestViewTarget Target { get; } =
        new(Guid.NewGuid(), Guid.NewGuid(), ScmProvider.Forgejo, "https://forgejo.example.com", "https://forgejo.example.com", "team", "55", 7);

    public IPullRequestCommentWriter CreateCommentWriter()
    {
        var clients = this.CreateClients(ClientName);
        return new ForgejoPullRequestCommentWriter(new ForgejoConnectionVerifier(this.CreateConnections(), clients), clients);
    }

    public IPullRequestActionWriter CreateActionWriter()
    {
        var clients = this.CreateClients(ClientName);
        return new ForgejoPullRequestActionWriter(new ForgejoConnectionVerifier(this.CreateConnections(), clients), clients);
    }

    /// <inheritdoc />
    protected override (string Key, string? ProviderId) ThreadIds(PullRequestViewThreadKind kind) => kind switch
    {
        PullRequestViewThreadKind.File => ("line-" + ExistingCommentId, ExistingCommentId),
        PullRequestViewThreadKind.ReviewSummary => ("review-" + ExistingCommentId, null),
        _ => ("comment-" + ExistingCommentId, ExistingCommentId),
    };

    /// <inheritdoc />
    protected override string? ReviewIdOf(PullRequestViewThreadKind kind) => kind == PullRequestViewThreadKind.File ? $"{ReviewId}" : null;

    /// <inheritdoc />
    protected override HttpResponseMessage AnswerRead(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/v1/repositories/55" => Json(new { id = 55, full_name = "team/shop" }),
        "/api/v1/repos/team/shop/pulls/7/reviews/31/comments" => Json(new[] { new { id = CreatedId } }),
        _ => this.Refuse(PlatformAnswer.MissingObject),
    };
}
