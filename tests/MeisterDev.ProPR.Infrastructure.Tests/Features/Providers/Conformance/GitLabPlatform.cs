// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>GitLab with its REST API and its GraphQL API.</summary>
internal sealed class GitLabPlatform : ScriptedPlatform
{
    private const string ClientName = "GitLabProvider";
    private const string DiscussionId = "6a9c1750b37d513a43987b574953fceb50b03ce7";

    /// <inheritdoc />
    public override PullRequestViewTarget Target { get; } =
        new(Guid.NewGuid(), Guid.NewGuid(), ScmProvider.GitLab, "https://gitlab.example.com", "https://gitlab.example.com", "acme/platform", "101", 7);

    public IPullRequestCommentWriter CreateCommentWriter()
    {
        var clients = this.CreateClients(ClientName);
        return new GitLabPullRequestCommentWriter(new GitLabConnectionVerifier(this.CreateConnections(), clients), clients);
    }

    public IPullRequestActionWriter CreateActionWriter()
    {
        var clients = this.CreateClients(ClientName);
        return new GitLabPullRequestActionWriter(new GitLabConnectionVerifier(this.CreateConnections(), clients), clients) { MergePollDelay = TimeSpan.Zero };
    }

    /// <summary>A discussion with one note.</summary>
    /// <param name="id">The id of the discussion.</param>
    /// <param name="resolved">Whether the discussion is resolved.</param>
    public static HttpResponseMessage Discussion(string id, bool resolved = false) =>
        Json(new { id, individual_note = false, notes = new[] { new { id = CreatedId, resolvable = true, resolved } } });

    /// <summary>The discussion of every thread, after a change of its resolution.</summary>
    /// <param name="resolved">Whether the discussion is resolved.</param>
    public static HttpResponseMessage ExistingDiscussion(bool resolved) => Discussion(DiscussionId, resolved);

    /// <summary>The answer to a mutation.</summary>
    /// <param name="mutation">The name of the mutation.</param>
    /// <param name="payload">The payload, or null when the answer does not show the change.</param>
    public static HttpResponseMessage Mutated(string mutation, object? payload) =>
        Json(new { data = new Dictionary<string, object?> { [mutation] = payload } });

    /// <summary>The answer of the GraphQL API to a mutation that it does not carry out.</summary>
    /// <remarks>GitLab gives the same error for a merge request that it does not know and for one that the account may not change.</remarks>
    /// <param name="mutation">The name of the mutation.</param>
    /// <param name="answer">The refusal or the failure.</param>
    public HttpResponseMessage RefuseMutation(string mutation, PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.MissingPermission or PlatformAnswer.MissingObject => Json(
            new
            {
                data = (object?)null,
                errors = new[]
                {
                    new { message = "The resource that you are attempting to access does not exist or you don't have permission to perform this action" },
                },
            }),
        PlatformAnswer.RefusedRequest => Mutated(mutation, new { mergeRequest = (object?)null, errors = new[] { "The merge request could not be updated." } }),
        _ => this.Refuse(answer),
    };

    /// <inheritdoc />
    protected override (string Key, string? ProviderId) ThreadIds(PullRequestViewThreadKind kind) => (DiscussionId, DiscussionId);

    /// <inheritdoc />
    protected override HttpResponseMessage AnswerRead(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/v4/projects/101" => Json(new { id = 101, path_with_namespace = "acme/platform/shop" }),
        "/api/v4/projects/101/merge_requests/7" => Json(
            new
            {
                iid = 7,
                state = "opened",
                force_remove_source_branch = false,
                diff_refs = new { base_sha = Base, start_sha = Base, head_sha = Head },
            }),
        _ => this.Refuse(PlatformAnswer.MissingObject),
    };
}
