// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Discovery;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Identity;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

public sealed class GitLabConnectionVerifierTests
{
    [Fact]
    public async Task VerifyAsync_ValidPersonalAccessToken_ReturnsAuthenticatedUsername()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabConnectionVerifier(repository, httpClientFactory);

        var result = await sut.VerifyAsync(clientId, host);

        Assert.Equal("meister-dev", result.AuthenticatedUsername);
        Assert.Equal("glpat-test", result.Connection.Secret);
    }
}

public sealed class GitLabDiscoveryServiceTests
{
    [Fact]
    public async Task ListScopesAsync_IncludesAuthenticatedUserAndGroups()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/groups?per_page=100&page=1&min_access_level=10" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new[]
                        {
                            new { path = "acme", full_path = "acme" },
                            new { path = "platform", full_path = "acme/platform" },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var scopes = await sut.ListScopesAsync(clientId, host);

        Assert.Equal(["acme", "acme/platform", "meister-dev"], scopes);
    }

    // A connection is verified before it is activated, so the verification reads the inactive connection by its ID and
    // checks its stored token with the requests of the scope listing.
    [Fact]
    public async Task VerifyConnectionAsync_InactiveConnection_ChecksItsStoredCredentials()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connection = new ClientScmConnectionCredentialDto(
            Guid.NewGuid(), clientId, ScmProvider.GitLab, host.HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "GitLab",
            "glpat-inactive", false);
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetConnectionForVerificationAsync(clientId, connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        var requests = new List<(string Uri, string? Credential)>();
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.TryGetValues("PRIVATE-TOKEN", out var token) ? token.Single() : null));
            return request.RequestUri.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/groups?per_page=100&page=1&min_access_level=10" =>
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        await sut.VerifyConnectionAsync(new ConnectionDiscoveryContext(clientId, connection.Id, host));

        Assert.Contains(requests, call => call.Uri == "https://gitlab.example.com/api/v4/user");
        Assert.Contains(requests, call => call.Uri == "https://gitlab.example.com/api/v4/groups?per_page=100&page=1&min_access_level=10");
        Assert.All(requests, call => Assert.Equal("glpat-inactive", call.Credential));
        await connectionRepository.DidNotReceiveWithAnyArgs().GetOperationalConnectionByIdAsync(default, default);
        await connectionRepository.DidNotReceiveWithAnyArgs().GetOperationalConnectionAsync(default, default!);
    }

    [Fact]
    public async Task ListRepositoriesAsync_GroupScope_ReturnsNormalizedRepositoryReferences()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/groups/acme%2Fplatform/projects?per_page=100&page=1&include_subgroups=true&simple=true"
                    => GitLabTestHelpers.CreateJsonResponse(
                        new[]
                        {
                            new
                            {
                                id = 101, path_with_namespace = "acme/platform/propr",
                                @namespace = new { full_path = "acme/platform" },
                            },
                            new
                            {
                                id = 102, path_with_namespace = "acme/platform/another",
                                @namespace = new { full_path = "acme/platform" },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabDiscoveryService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var repositories = await sut.ListRepositoriesAsync(clientId, host, "acme/platform");

        Assert.Equal(2, repositories.Count);
        Assert.Equal("101", repositories[0].ExternalRepositoryId);
        Assert.Equal("acme/platform", repositories[0].OwnerOrNamespace);
        Assert.Equal("acme/platform/propr", repositories[0].ProjectPath);
    }
}

public sealed class GitLabReviewerIdentityServiceTests
{
    [Fact]
    public async Task ResolveCandidatesAsync_ReturnsSortedReviewerIdentities()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/users?search=meister&per_page=20" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new { id = 2, username = "meister-review-bot", name = "Meister Review Bot", bot = true },
                            new { id = 1, username = "meister-dev", name = "Meister Dev", bot = false },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabReviewerIdentityService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var candidates = await sut.ResolveCandidatesAsync(clientId, host, "meister");

        Assert.Equal(2, candidates.Count);
        Assert.Equal("meister-dev", candidates[0].Login);
        Assert.False(candidates[0].IsBot);
        Assert.True(candidates[1].IsBot);
    }
}

public sealed class GitLabCodeReviewQueryServiceTests
{
    [Fact]
    public async Task GetReviewAsync_ReturnsNormalizedReviewMetadataAndRevision()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            id = 4201,
                            iid = 42,
                            title = "Add provider-neutral adapters",
                            web_url = "https://gitlab.example.com/acme/platform/propr/-/merge_requests/42",
                            state = "opened",
                            draft = false,
                            source_branch = "feature/providers",
                            target_branch = "main",
                            sha = "head-sha",
                            diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                            reviewers = new object[]
                            {
                                new
                                {
                                    id = 99, username = "meister-review-bot", name = "Meister Review Bot", bot = true,
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabCodeReviewQueryService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewAsync(clientId, review);

        Assert.NotNull(result);
        Assert.Equal(CodeReviewState.Open, result!.ReviewState);
        Assert.Equal("Add provider-neutral adapters", result.Title);
        Assert.Equal("feature/providers", result.SourceBranch);
        Assert.Equal("main", result.TargetBranch);
        Assert.Equal("head-sha", result.ReviewRevision!.HeadSha);
        Assert.Equal("base-sha", result.ReviewRevision.BaseSha);
        Assert.Equal("meister-review-bot", result.RequestedReviewerIdentity!.Login);
    }
}

public sealed class GitLabPullRequestFetcherTests
{
    [Fact]
    public async Task FetchAsync_ReturnsChangedFilesAndThreads()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Add provider fetchers",
                            description = "Fetch PRs without Azure-specific infrastructure.",
                            state = "opened",
                            source_branch = "feature/providers",
                            target_branch = "main",
                            sha = "head-sha",
                            diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                            references = new { full = "acme/platform/propr!42", @short = "propr!42" },
                            author = new { id = 77, username = "octo-dev", name = "Octo Dev" },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/changes" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            changes = new object[]
                            {
                                new
                                {
                                    old_path = "src/OldProvider.cs", new_path = "src/NewProvider.cs",
                                    diff = "rename diff", new_file = false, deleted_file = false, renamed_file = true,
                                },
                                new
                                {
                                    old_path = (string?)null, new_path = "src/Fetcher.cs", diff = "+class Fetcher",
                                    new_file = true, deleted_file = false, renamed_file = false,
                                },
                            },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FNewProvider.cs/raw?ref=head-sha"
                    => new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("public class NewProvider {}") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FOldProvider.cs/raw?ref=base-sha"
                    => new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("public class OldProvider {}") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FFetcher.cs/raw?ref=head-sha" =>
                    new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("public class Fetcher {}") },
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = "3f2b1c9d",
                                individual_note = false,
                                notes = new object[]
                                {
                                    new
                                    {
                                        id = 501,
                                        body = "Please handle null.",
                                        system = false,
                                        resolved = false,
                                        created_at = "2026-04-17T10:00:00Z",
                                        author = new { id = 99, username = "meister-dev" },
                                        position = new
                                        {
                                            new_path = "src/Fetcher.cs", old_path = "src/Fetcher.cs", new_line = 18,
                                            old_line = (int?)null,
                                        },
                                    },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabPullRequestFetcher(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("Add provider fetchers", result.Title);
        Assert.Equal("feature/providers", result.SourceBranch);
        Assert.Equal(2, result.ChangedFiles.Count);
        Assert.Equal(ChangeType.Rename, result.ChangedFiles[0].ChangeType);
        Assert.Equal("src/OldProvider.cs", result.ChangedFiles[0].OriginalPath);
        Assert.Equal("src/Fetcher.cs", result.ChangedFiles[1].Path);
        var thread = Assert.Single(result.ExistingThreads!);
        Assert.Equal("3f2b1c9d", thread.ThreadId);
        Assert.Equal("src/Fetcher.cs", thread.FilePath);

        // The note author's numeric account id, in the same form the merge-request payload states it, so one
        // person is one identifier across both reads. The derived identifier beside it is a different value.
        var note = Assert.Single(thread.Comments);
        Assert.Equal("99", note.AuthorNativeId);
        Assert.NotEqual("99", note.AuthorId?.ToString());
        Assert.NotNull(result.Author);
        Assert.Equal(ScmProvider.GitLab, result.Author!.Host.Provider);
        Assert.Equal("https://gitlab.example.com", result.Author.Host.HostBaseUrl);
        Assert.Equal("77", result.Author.ExternalUserId);
        Assert.Equal("octo-dev", result.Author.Login);
        Assert.Equal("Octo Dev", result.Author.DisplayName);

        // The documented merge-request author object carries no bot field, so the signal stays unset.
        Assert.Null(result.Author.IsBot);
    }

    [Fact]
    public async Task FetchAsync_AuthorFlaggedAsBot_ReportsTheBotSignal()
    {
        // "bot" is not part of the documented merge-request author object, so this covers the mapping rather
        // than a payload shape GitLab is known to produce.
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Bump dependencies",
                            description = "Automated dependency update.",
                            state = "opened",
                            source_branch = "renovate/nuget",
                            target_branch = "main",
                            sha = "head-sha",
                            diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                            references = new { full = "acme/platform/propr!42", @short = "propr!42" },
                            author = new { id = 4111, username = "project_4_bot", name = "Renovate", bot = true },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/changes" => GitLabTestHelpers
                    .CreateJsonResponse(new { changes = Array.Empty<object>() }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabPullRequestFetcher(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("4111", result.Author!.ExternalUserId);
        Assert.True(result.Author.IsBot);
    }

    // GitLab reports no line counts per file, and an empty diff for a renamed file, so the fetcher builds the diff
    // from the raw content at the merge base and at the head. A rename counts as only moved when both contents were
    // read and are equal. A rename whose content could not be read, and a rename that only adds the final newline,
    // which the built diff does not show, are reviewed.
    [Fact]
    public async Task FetchAsync_TakesAnUnchangedMoveFromEqualContents_AndNeverFromAFailedRead()
    {
        static HttpResponseMessage Raw(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

        static object Rename(string oldPath, string newPath) =>
            new { old_path = oldPath, new_path = newPath, diff = string.Empty, new_file = false, deleted_file = false, renamed_file = true };

        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Move the providers",
                            state = "opened",
                            source_branch = "feature/move",
                            target_branch = "main",
                            sha = "head-sha",
                            diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/changes" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            changes = new[]
                            {
                                Rename("src/Moved.cs", "src/moved/Moved.cs"),
                                Rename("src/Unreadable.cs", "src/moved/Unreadable.cs"),
                                Rename("src/Newline.cs", "src/moved/Newline.cs"),
                            },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2Fmoved%2FMoved.cs/raw?ref=head-sha" =>
                    Raw("public class Moved {}\n"),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FMoved.cs/raw?ref=base-sha" =>
                    Raw("public class Moved {}\n"),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2Fmoved%2FNewline.cs/raw?ref=head-sha" =>
                    Raw("public class Newline {}\n"),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FNewline.cs/raw?ref=base-sha" =>
                    Raw("public class Newline {}"),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabPullRequestFetcher(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        var moved = Assert.Single(result.ChangedFiles, file => file.Path == "src/moved/Moved.cs");
        Assert.True(moved.ContentUnchanged);
        Assert.True(ReviewFileSelectionService.IsUnchangedMove(moved));

        var unreadable = Assert.Single(result.ChangedFiles, file => file.Path == "src/moved/Unreadable.cs");
        Assert.Equal(ChangeType.Rename, unreadable.ChangeType);
        Assert.False(unreadable.ContentUnchanged);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(unreadable));

        var newline = Assert.Single(result.ChangedFiles, file => file.Path == "src/moved/Newline.cs");
        Assert.False(newline.ContentUnchanged);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(newline));
    }

    [Fact]
    public async Task FetchAsync_PayloadWithoutAuthor_YieldsNoAuthor()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Add provider fetchers",
                            description = "Fetch PRs without Azure-specific infrastructure.",
                            state = "opened",
                            source_branch = "feature/providers",
                            target_branch = "main",
                            sha = "head-sha",
                            diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                            references = new { full = "acme/platform/propr!42", @short = "propr!42" },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/changes" => GitLabTestHelpers
                    .CreateJsonResponse(new { changes = Array.Empty<object>() }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabPullRequestFetcher(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Null(result.Author);
    }

    [Fact]
    public async Task FetchAsync_DeltaReview_ReturnsOnlyComparedFilesAndPreservesFullManifest()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var baselineRevision = new ReviewRevision("old-head", "base-sha", "start-sha", "old-head", "base-sha...old-head");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Add provider fetchers",
                            description = "Fetch PRs without Azure-specific infrastructure.",
                            state = "opened",
                            source_branch = "feature/providers",
                            target_branch = "main",
                            sha = "new-head",
                            diff_refs = new { base_sha = "base-sha", head_sha = "new-head", start_sha = "start-sha" },
                            references = new { full = "acme/platform/propr!42", @short = "propr!42" },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/changes" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            changes = new object[]
                            {
                                new
                                {
                                    old_path = "src/LegacyProvider.cs", new_path = "src/NewProvider.cs",
                                    diff = "rename diff", new_file = false, deleted_file = false, renamed_file = true,
                                },
                                new
                                {
                                    old_path = (string?)null, new_path = "src/Fetcher.cs", diff = "+class Fetcher",
                                    new_file = true, deleted_file = false, renamed_file = false,
                                },
                                new
                                {
                                    old_path = "src/Stable.cs", new_path = "src/Stable.cs", diff = "stable diff",
                                    new_file = false, deleted_file = false, renamed_file = false,
                                },
                            },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/repository/compare?from=old-head&to=new-head" => GitLabTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            diffs = new object[]
                            {
                                new
                                {
                                    old_path = "src/LegacyProvider.cs", new_path = "src/NewProvider.cs",
                                    diff = "rename diff", new_file = false, deleted_file = false, renamed_file = true,
                                },
                                new
                                {
                                    old_path = (string?)null, new_path = "src/Fetcher.cs", diff = "+class Fetcher",
                                    new_file = true, deleted_file = false, renamed_file = false,
                                },
                            },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FNewProvider.cs/raw?ref=new-head"
                    => new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("public class NewProvider {}") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FLegacyProvider.cs/raw?ref=base-sha"
                    => new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("public class LegacyProvider {}") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FFetcher.cs/raw?ref=new-head" =>
                    new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("public class Fetcher {}") },
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabPullRequestFetcher(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None,
            compareToReviewRevision: baselineRevision);

        Assert.Collection(
            result.ChangedFiles,
            item =>
            {
                Assert.Equal("src/NewProvider.cs", item.Path);
                Assert.Equal(ChangeType.Rename, item.ChangeType);
                Assert.Equal("src/LegacyProvider.cs", item.OriginalPath);
            },
            item =>
            {
                Assert.Equal("src/Fetcher.cs", item.Path);
                Assert.Equal(ChangeType.Add, item.ChangeType);
            });
        Assert.Collection(
            result.AllPrFileSummaries,
            item =>
            {
                Assert.Equal("src/NewProvider.cs", item.Path);
                Assert.Equal(ChangeType.Rename, item.ChangeType);
            },
            item =>
            {
                Assert.Equal("src/Fetcher.cs", item.Path);
                Assert.Equal(ChangeType.Add, item.ChangeType);
            },
            item =>
            {
                Assert.Equal("src/Stable.cs", item.Path);
                Assert.Equal(ChangeType.Edit, item.ChangeType);
            });
    }

    // A file whose review failed in the baseline joins the delta review. The compare between the baseline head
    // and the current head does not contain it when it did not change, so the fetcher takes it from the change
    // listing of the merge request and reads its content like a file of the delta. A requested file that the
    // merge request no longer contains adds nothing.
    [Fact]
    public async Task FetchAsync_DeltaReview_AddsTheRequestedFilesFromTheFullListing()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var baselineRevision = new ReviewRevision("old-head", "base-sha", "start-sha", "old-head", "base-sha...old-head");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42" => GitLabTestHelpers.CreateJsonResponse(
                    new
                    {
                        title = "Add provider fetchers",
                        description = (string?)null,
                        state = "opened",
                        source_branch = "feature/providers",
                        target_branch = "main",
                        sha = "new-head",
                        diff_refs = new { base_sha = "base-sha", head_sha = "new-head", start_sha = "start-sha" },
                        references = new { full = "acme/platform/propr!42", @short = "propr!42" },
                    }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/changes" => GitLabTestHelpers.CreateJsonResponse(
                    new
                    {
                        changes = new object[]
                        {
                            new
                            {
                                old_path = "src/Fetcher.cs", new_path = "src/Fetcher.cs", diff = "fetcher diff",
                                new_file = false, deleted_file = false, renamed_file = false,
                            },
                            new
                            {
                                old_path = "src/Stable.cs", new_path = "src/Stable.cs", diff = "stable diff",
                                new_file = false, deleted_file = false, renamed_file = false,
                            },
                            new
                            {
                                old_path = "src/Other.cs", new_path = "src/Other.cs", diff = "other diff",
                                new_file = false, deleted_file = false, renamed_file = false,
                            },
                        },
                    }),
                "https://gitlab.example.com/api/v4/projects/101/repository/compare?from=old-head&to=new-head" =>
                    GitLabTestHelpers.CreateJsonResponse(
                        new
                        {
                            diffs = new object[]
                            {
                                new
                                {
                                    old_path = "src/Fetcher.cs", new_path = "src/Fetcher.cs", diff = "fetcher delta",
                                    new_file = false, deleted_file = false, renamed_file = false,
                                },
                            },
                        }),
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FFetcher.cs/raw?ref=new-head" =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("class Fetcher { }") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FFetcher.cs/raw?ref=base-sha" =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("class Fetcher;") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FStable.cs/raw?ref=new-head" =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("class Stable { }") },
                "https://gitlab.example.com/api/v4/projects/101/repository/files/src%2FStable.cs/raw?ref=base-sha" =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("class Stable;") },
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new GitLabPullRequestFetcher(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None,
            compareToReviewRevision: baselineRevision,
            additionalFilePaths: ["src/Stable.cs", "src/Removed.cs", "src/Fetcher.cs"]);

        Assert.Collection(
            result.ChangedFiles,
            item => Assert.Equal("src/Fetcher.cs", item.Path),
            item =>
            {
                Assert.Equal("src/Stable.cs", item.Path);
                Assert.Equal(ChangeType.Edit, item.ChangeType);
                Assert.Equal("class Stable { }", item.FullContent);
                Assert.Equal("stable diff", item.UnifiedDiff);
            });
        Assert.Equal(
            ["src/Fetcher.cs", "src/Stable.cs", "src/Other.cs"],
            result.AllPrFileSummaries.Select(summary => summary.Path));
    }
}

public sealed class GitLabCodeReviewPublicationServiceTests
{
    [Fact]
    public async Task PublishReviewAsync_PostsOverviewAndInlineDiscussions()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [
                new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard this null case."),
                new ReviewComment(null, null, CommentSeverity.Info, "No blocking issues found."),
            ]);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);

        var postedBodies = new List<(string ContentType, string Body)>();
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://gitlab.example.com/api/v4/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/versions")
            {
                return GitLabTestHelpers.CreateJsonResponse(
                    new object[]
                    {
                        new
                        {
                            id = 7, base_commit_sha = "latest-base-sha", head_commit_sha = "latest-head-sha",
                            start_commit_sha = "latest-start-sha",
                        },
                    });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions")
            {
                postedBodies.Add(
                    (request.Content!.Headers.ContentType?.MediaType ?? string.Empty,
                        await request.Content.ReadAsStringAsync()));
                return GitLabTestHelpers.CreateJsonResponse(new { id = "discussion-1" }, HttpStatusCode.Created);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new GitLabCodeReviewPublicationService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.Equal(2, postedBodies.Count);
        Assert.All(postedBodies, body => Assert.Equal("multipart/form-data", body.ContentType));

        var overview = GitLabTestHelpers.ReadMultipartField(postedBodies[0].Body, "body");
        Assert.Contains("Looks solid overall.", overview, StringComparison.Ordinal);
        Assert.Contains("No blocking issues found.", overview, StringComparison.Ordinal);
        TestPostedCommentComposer.AssertMarkedOnce(overview, TestPostedCommentComposer.DistinctiveMarker);

        Assert.Equal(
            "![Severity: Warning](https://img.shields.io/badge/Severity-Warning-64748b?style=flat-square)\n\nGuard this null case.\n\n" +
            TestPostedCommentComposer.DistinctiveMarker,
            GitLabTestHelpers.ReadMultipartField(postedBodies[1].Body, "body"));
        Assert.Contains("position[new_path]", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("src/file.ts", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("position[old_path]", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("position[new_line]", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("18", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("position[base_sha]", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("latest-base-sha", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("position[head_sha]", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("latest-head-sha", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("position[start_sha]", postedBodies[1].Body, StringComparison.Ordinal);
        Assert.Contains("latest-start-sha", postedBodies[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishReviewAsync_NormalizesInlineDiscussionPathBeforePosting()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [new ReviewComment("  /src/file.ts  ", 18, CommentSeverity.Warning, "Guard this null case.")]);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);

        var postedBodies = new List<string>();
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://gitlab.example.com/api/v4/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/versions")
            {
                return GitLabTestHelpers.CreateJsonResponse(
                    new object[]
                    {
                        new
                        {
                            id = 7, base_commit_sha = "latest-base-sha", head_commit_sha = "latest-head-sha",
                            start_commit_sha = "latest-start-sha",
                        },
                    });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions")
            {
                postedBodies.Add(await request.Content!.ReadAsStringAsync());
                return GitLabTestHelpers.CreateJsonResponse(new { id = "discussion-1" }, HttpStatusCode.Created);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new GitLabCodeReviewPublicationService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.Equal(2, postedBodies.Count);
        var inlineBody = postedBodies[1];
        Assert.Contains("src/file.ts", inlineBody, StringComparison.Ordinal);
        Assert.DoesNotContain("/src/file.ts", inlineBody, StringComparison.Ordinal);
        Assert.DoesNotContain("  /src/file.ts  ", inlineBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishReviewAsync_NeutralizesMarkupWithoutEncodingCode()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Summary with <script>alert('xss')</script>",
            [new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard <b>this</b> null case.")]);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);

        var postedBodies = new List<string>();
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://gitlab.example.com/api/v4/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/versions")
            {
                return GitLabTestHelpers.CreateJsonResponse(
                    new object[]
                    {
                        new
                        {
                            id = 7, base_commit_sha = "latest-base-sha", head_commit_sha = "latest-head-sha",
                            start_commit_sha = "latest-start-sha",
                        },
                    });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions")
            {
                postedBodies.Add(await request.Content!.ReadAsStringAsync());
                return GitLabTestHelpers.CreateJsonResponse(new { id = "discussion-1" }, HttpStatusCode.Created);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new GitLabCodeReviewPublicationService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.Equal(2, postedBodies.Count);
        Assert.Contains("&lt;script&gt;alert(&#39;xss&#39;)&lt;/script&gt;", postedBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert('xss')</script>", postedBodies[0], StringComparison.Ordinal);
        Assert.Contains("Guard <\u200Bb>this<\u200B/b> null case.", postedBodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Guard <b>this</b> null case.", postedBodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishReviewAsync_WhenEveryDiscussionForbidden_SurfacesScopeAwarePublicationFailure()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult("Looks solid overall.", []);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://gitlab.example.com/api/v4/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions")
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("{\"message\":\"insufficient_scope\"}"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new GitLabCodeReviewPublicationService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        // The only discussion (the summary) is forbidden, so nothing posts — surfaced as a publication failure
        // whose inner exception carries the scope-aware provider detail.
        var ex = await Assert.ThrowsAsync<ReviewCommentPublicationFailedException>(() =>
            sut.PublishReviewAsync(clientId, review, revision, result, reviewer));

        Assert.Equal(0, ex.Diagnostics.PostedCount);
        Assert.Equal(1, ex.Diagnostics.FailedCount);
        var inner = Assert.Single(ex.InnerExceptions);
        Assert.Contains("forbidden", inner.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("api scope", inner.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("insufficient_scope", inner.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishReviewAsync_WithServerErrorOnInlineDiscussion_IsolatesTheFailedInlineWithTargetedDetail()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [
                new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard this null case."),
            ]);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var discussionPostCount = 0;
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://gitlab.example.com/api/v4/user")
            {
                return Task.FromResult(GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/versions")
            {
                return Task.FromResult(
                    GitLabTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 8, base_commit_sha = "latest-base-sha", head_commit_sha = "latest-head-sha",
                                start_commit_sha = "latest-start-sha",
                            },
                        }));
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions")
            {
                discussionPostCount++;
                return Task.FromResult(
                    discussionPostCount == 1
                        ? GitLabTestHelpers.CreateJsonResponse(new { id = "discussion-1" }, HttpStatusCode.Created)
                        : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        {
                            Content = new StringContent("{\"message\":\"500 Internal Server Error\"}"),
                        });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var sut = new GitLabCodeReviewPublicationService(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        // The summary posts; the single inline server error is isolated and recorded (not thrown), and its
        // targeted provider detail is preserved on the recorded failure.
        var diagnostics = await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.Equal(1, diagnostics.FailedCount);
        var failure = Assert.Single(diagnostics.PostingFailures);
        Assert.Equal("inline", failure.ThreadKind);
        Assert.Contains("inline discussion 2/2", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("src/file.ts:L18", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("after 1 successful discussion", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("status 500", failure.Error, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class GitLabReviewDiscoveryProviderTests
{
    [Fact]
    public async Task ListOpenReviewsAsync_WithRequestedReviewer_FiltersToMatchingReviews()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests?state=opened&per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 4201,
                                iid = 42,
                                title = "Provider neutral adapters",
                                web_url = "https://gitlab.example.com/acme/platform/propr/-/merge_requests/42",
                                state = "opened",
                                draft = false,
                                source_branch = "feature/providers",
                                target_branch = "main",
                                sha = "head-sha",
                                diff_refs = new
                                    { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                                reviewers = new object[]
                                {
                                    new
                                    {
                                        id = 99, username = "meister-review-bot", name = "Meister Review Bot",
                                        bot = true,
                                    },
                                },
                            },
                            new
                            {
                                id = 4301,
                                iid = 43,
                                title = "Unassigned review",
                                web_url = "https://gitlab.example.com/acme/platform/propr/-/merge_requests/43",
                                state = "opened",
                                draft = false,
                                source_branch = "feature/other",
                                target_branch = "main",
                                sha = "head-sha-2",
                                diff_refs = new
                                    { base_sha = "base-sha-2", head_sha = "head-sha-2", start_sha = "start-sha-2" },
                                reviewers = new object[]
                                {
                                    new { id = 12, username = "other-reviewer", name = "Other Reviewer", bot = false },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new GitLabReviewDiscoveryProvider(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.ListOpenReviewsAsync(clientId, repository, reviewer);

        var item = Assert.Single(result);
        Assert.Equal(42, item.CodeReview.Number);
        Assert.Equal(CodeReviewState.Open, item.ReviewState);
        Assert.Equal("head-sha", item.ReviewRevision!.HeadSha);
        Assert.Equal("base-sha", item.ReviewRevision.BaseSha);
        Assert.Equal("meister-review-bot", item.RequestedReviewerIdentity!.Login);
    }

    [Fact]
    public async Task ListOpenReviewsAsync_WithoutRequestedReviewer_ReturnsBaselineOpenReviews()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var repository = new RepositoryRef(host, "101", "acme/platform", "acme/platform/propr");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests?state=opened&per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 4201,
                                iid = 42,
                                title = "Provider neutral adapters",
                                web_url = "https://gitlab.example.com/acme/platform/propr/-/merge_requests/42",
                                state = "opened",
                                draft = false,
                                source_branch = "feature/providers",
                                target_branch = "main",
                                sha = "head-sha",
                                diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                                reviewers = new object[]
                                {
                                    new { id = 99, username = "meister-review-bot", name = "Meister Review Bot", bot = true },
                                },
                            },
                            new
                            {
                                id = 4301,
                                iid = 43,
                                title = "Unassigned review",
                                web_url = "https://gitlab.example.com/acme/platform/propr/-/merge_requests/43",
                                state = "opened",
                                draft = false,
                                source_branch = "feature/other",
                                target_branch = "main",
                                sha = "head-sha-2",
                                diff_refs = new { base_sha = "base-sha-2", head_sha = "head-sha-2", start_sha = "start-sha-2" },
                                reviewers = new object[]
                                {
                                    new { id = 12, username = "other-reviewer", name = "Other Reviewer", bot = false },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new GitLabReviewDiscoveryProvider(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.ListOpenReviewsAsync(clientId, repository, null);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, item => item.CodeReview.Number == 42);
        Assert.Contains(result, item => item.CodeReview.Number == 43);
    }
}

public sealed class GitLabReviewThreadStatusProviderTests
{
    [Fact]
    public async Task GetReviewerThreadStatusesAsync_ReviewerOwnedDiffThreads_ReturnsHistoryAndReplyCounts()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://gitlab.example.com/api/v4/user" => GitLabTestHelpers.CreateJsonResponse(new { username = "meister-dev" }),
                "https://gitlab.example.com/api/v4/projects/101/merge_requests/42/discussions?per_page=100" =>
                    GitLabTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = "3f2b1c9d",
                                individual_note = false,
                                notes = new object[]
                                {
                                    new
                                    {
                                        id = 501,
                                        body = "Please handle null.",
                                        system = false,
                                        resolved = false,
                                        author = new { id = 99, username = "meister-dev" },
                                        position = new { new_path = "src/feature.ts", old_path = "src/feature.ts" },
                                    },
                                    new
                                    {
                                        id = 502,
                                        body = "Done.",
                                        system = false,
                                        resolved = true,
                                        author = new { id = 7, username = "octocat" },
                                        position = new { new_path = "src/feature.ts", old_path = "src/feature.ts" },
                                    },
                                },
                            },
                            new
                            {
                                individual_note = true,
                                notes = new object[]
                                {
                                    new
                                    {
                                        id = 601,
                                        body = "Overview note.",
                                        system = false,
                                        resolved = false,
                                        author = new { id = 99, username = "meister-review-bot" },
                                        position = (object?)null,
                                    },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new GitLabReviewThreadStatusProvider(
            new GitLabConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://gitlab.example.com",
            "acme/platform",
            "101",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("3f2b1c9d", entry.ThreadId);
        Assert.Equal("Fixed", entry.Status);
        Assert.Equal("src/feature.ts", entry.FilePath);
        Assert.Equal(1, entry.NonReviewerReplyCount);
        Assert.Contains("meister-dev: Please handle null.", entry.CommentHistory);
        Assert.Contains("octocat: Done.", entry.CommentHistory);
    }
}

internal static class GitLabTestHelpers
{
    public static IClientScmConnectionRepository CreateConnectionRepository(
        Guid clientId,
        ProviderHostRef host,
        string secret = "glpat-test")
    {
        var repository = Substitute.For<IClientScmConnectionRepository>();
        repository.GetOperationalConnectionAsync(clientId, host, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.GitLab,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken,
                    "GitLab",
                    secret,
                    true));
        return repository;
    }

    public static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("GitLabProvider")
            .Returns(new HttpClient(new StubHttpMessageHandler(request => Task.FromResult(responder(request)))));
        return factory;
    }

    public static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("GitLabProvider").Returns(new HttpClient(new StubHttpMessageHandler(responder)));
        return factory;
    }

    /// <summary>
    ///     Reads one field out of a multipart form payload. GitLab takes a discussion as form data, so an
    ///     assertion over the whole serialized payload cannot tell the comment text from the position fields
    ///     around it, and cannot say where in the text something sits.
    /// </summary>
    public static string ReadMultipartField(string payload, string name)
    {
        var firstLineBreak = payload.IndexOf("\r\n", StringComparison.Ordinal);
        Assert.True(firstLineBreak >= 0, "Multipart payload has no CRLF, so it carries no boundary line.");
        var boundary = payload[..firstLineBreak];

        var part = Assert.Single(
            payload.Split(boundary, StringSplitOptions.RemoveEmptyEntries),
            candidate => candidate.Contains($"name={name}\r\n", StringComparison.Ordinal)
                         || candidate.Contains($"name=\"{name}\"", StringComparison.Ordinal));

        var headerEnd = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(
            headerEnd >= 0,
            $"Part '{name}' has no blank line between its headers and its value.");

        var value = part[(headerEnd + 4)..];
        return value.EndsWith("\r\n", StringComparison.Ordinal) ? value[..^2] : value;
    }

    public static HttpResponseMessage CreateJsonResponse<T>(T payload, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload)),
        };
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return responder(request);
        }
    }
}
