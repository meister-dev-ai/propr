// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Discovery;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Identity;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

public sealed class ForgejoConnectionVerifierTests
{
    [Fact]
    public async Task VerifyAsync_ValidPersonalAccessToken_ReturnsAuthenticatedUsername()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoConnectionVerifier(repository, httpClientFactory);

        var result = await sut.VerifyAsync(clientId, host);

        Assert.Equal("meister-dev", result.AuthenticatedUsername);
        Assert.Equal("forgejo-token", result.Connection.Secret);
    }
}

public sealed class ForgejoDiscoveryServiceTests
{
    [Fact]
    public async Task ListScopesAsync_IncludesAuthenticatedUserAndOrganizations()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/user/orgs?limit=100" => ForgejoTestHelpers.CreateJsonResponse(
                    new[]
                    {
                        new { username = "acme", name = "Acme" },
                        new { username = "acme-platform", name = "Acme Platform" },
                    }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var scopes = await sut.ListScopesAsync(clientId, host);

        Assert.Equal(["acme", "acme-platform", "meister-dev"], scopes);
    }

    // A connection is verified before it is activated, so the verification reads the inactive connection by its ID and
    // checks its stored token with the requests of the scope listing.
    [Fact]
    public async Task VerifyConnectionAsync_InactiveConnection_ChecksItsStoredCredentials()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connection = new ClientScmConnectionCredentialDto(
            Guid.NewGuid(), clientId, ScmProvider.Forgejo, host.HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "Forgejo",
            "forgejo-inactive", false);
        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetConnectionForVerificationAsync(clientId, connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        var requests = new List<(string Uri, string? Credential)>();
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
        {
            requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            return request.RequestUri.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/user/orgs?limit=100" => ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        await sut.VerifyConnectionAsync(new ConnectionDiscoveryContext(clientId, connection.Id, host));

        Assert.Contains(requests, call => call.Uri == "https://codeberg.example.com/api/v1/user");
        Assert.Contains(requests, call => call.Uri == "https://codeberg.example.com/api/v1/user/orgs?limit=100");
        Assert.All(requests, call => Assert.Equal("token forgejo-inactive", call.Credential));
        await connectionRepository.DidNotReceiveWithAnyArgs().GetOperationalConnectionByIdAsync(default, default);
        await connectionRepository.DidNotReceiveWithAnyArgs().GetOperationalConnectionAsync(default, default!);
    }

    [Fact]
    public async Task ListRepositoriesAsync_OrganizationScope_ReturnsNormalizedRepositoryReferences()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/orgs/acme/repos?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new[]
                        {
                            new { id = 101, full_name = "acme/propr", owner = new { login = "acme" } },
                            new { id = 102, full_name = "acme/platform", owner = new { login = "acme" } },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoDiscoveryService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var repositories = await sut.ListRepositoriesAsync(clientId, host, "acme");

        Assert.Equal(2, repositories.Count);
        Assert.Equal("101", repositories[0].ExternalRepositoryId);
        Assert.Equal("acme", repositories[0].OwnerOrNamespace);
        Assert.Equal("acme/propr", repositories[0].ProjectPath);
    }
}

public sealed class ForgejoReviewerIdentityServiceTests
{
    [Fact]
    public async Task ResolveCandidatesAsync_ReturnsSortedReviewerIdentities()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/users/search?q=meister&limit=20" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            ok = true,
                            data = new object[]
                            {
                                new { id = 2, login = "meister-review-bot", full_name = "Meister Review Bot" },
                                new { id = 1, login = "meister-dev", full_name = "Meister Dev" },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoReviewerIdentityService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var candidates = await sut.ResolveCandidatesAsync(clientId, host, "meister");

        Assert.Equal(2, candidates.Count);
        Assert.Equal("meister-dev", candidates[0].Login);
        Assert.False(candidates[0].IsBot);
        Assert.True(candidates[1].IsBot);
    }
}

public sealed class ForgejoCodeReviewQueryServiceTests
{
    [Fact]
    public async Task GetReviewAsync_ReturnsNormalizedReviewMetadataAndRevision()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            id = 4201,
                            number = 42,
                            title = "Add provider-neutral adapters",
                            html_url = "https://codeberg.example.com/acme/propr/pulls/42",
                            state = "open",
                            draft = false,
                            merged = false,
                            head = new { @ref = "feature/providers", sha = "head-sha" },
                            @base = new { @ref = "main", sha = "base-sha", repo_id = 101 },
                            requested_reviewers = new object[]
                            {
                                new { id = 99, login = "meister-review-bot", full_name = "Meister Review Bot" },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoCodeReviewQueryService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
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
        Assert.Equal("101", result.ProviderRepositoryId);
    }

    // A repository that was rebuilt from stored data holds its id where the name belongs, so the adapter asks for the name first.
    [Fact]
    public async Task GetReviewAsync_RepositoryWithoutAName_IsMissingOnThePlatform_ReturnsNull() =>
        Assert.Null(await ReadReviewOfARepositoryWithoutANameAsync(HttpStatusCode.NotFound));

    [Fact]
    public async Task GetReviewAsync_RepositoryWithoutAName_LookupFails_Throws()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadReviewOfARepositoryWithoutANameAsync(HttpStatusCode.InternalServerError));

        Assert.Contains("repository lookup for 101 failed with status 500", failure.Message, StringComparison.Ordinal);
    }

    private static async Task<ReviewDiscoveryItemDto?> ReadReviewOfARepositoryWithoutANameAsync(HttpStatusCode lookup)
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var review = new CodeReviewRef(new RepositoryRef(host, "101", "acme", "101"), CodeReviewPlatformKind.PullRequest, "42", 42);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repositories/101" => new HttpResponseMessage(lookup),
                var other => throw new InvalidOperationException($"The test has no answer for {other}."),
            });
        var sut = new ForgejoCodeReviewQueryService(
            new ForgejoConnectionVerifier(ForgejoTestHelpers.CreateConnectionRepository(clientId, host), httpClientFactory),
            httpClientFactory);

        return await sut.GetReviewAsync(clientId, review);
    }

    [Fact]
    public async Task GetReviewAsync_PathBasedRepositoryIdentifier_FallsBackToAssigneeWhenReviewerMissing()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "local_admin/propr", "local_admin", "local_admin/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "9009", 9);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/9" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            id = 9009,
                            number = 9,
                            title = "Honor assigned local_admin reviewer",
                            html_url = "https://codeberg.example.com/local_admin/propr/pulls/9",
                            state = "open",
                            draft = false,
                            merged = false,
                            head = new { @ref = "feature/providers", sha = "head-sha" },
                            @base = new { @ref = "main", sha = "base-sha" },
                            requested_reviewers = Array.Empty<object>(),
                            assignees = new object[]
                            {
                                new { id = 17, login = "local_admin", full_name = "Local Admin" },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoCodeReviewQueryService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewAsync(clientId, review);

        Assert.NotNull(result);
        Assert.Equal(CodeReviewState.Open, result!.ReviewState);
        Assert.Equal("local_admin", result.RequestedReviewerIdentity!.Login);
        Assert.Equal("17", result.RequestedReviewerIdentity.ExternalUserId);
    }
}

public sealed class ForgejoPullRequestFetcherTests
{
    [Fact]
    public async Task FetchAsync_ReturnsChangedFilesAndThreads()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repositories/101" => ForgejoTestHelpers.CreateJsonResponse(new { full_name = "acme/propr" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            title = "Add provider-neutral fetchers",
                            body = "Fetch Forgejo pull requests without Azure-only code.",
                            state = "open",
                            merged = false,
                            head = new { @ref = "feature/providers", sha = "head-sha" },
                            @base = new { @ref = "main", sha = "base-sha" },
                            user = new { id = 88, login = "octo-dev", full_name = "Octo Dev" },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/files?limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                filename = "src/NewProvider.cs", status = "renamed",
                                previous_filename = "src/LegacyProvider.cs", patch = "rename diff",
                            },
                            new
                            {
                                filename = "src/Fetcher.cs", status = "added", previous_filename = (string?)null,
                                patch = "+class Fetcher",
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FNewProvider.cs?ref=head-sha" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("public class NewProvider {}")),
                            encoding = "base64",
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FLegacyProvider.cs?ref=base-sha" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("public class LegacyProvider {}")),
                            encoding = "base64",
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FFetcher.cs?ref=head-sha" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("public class Fetcher {}")),
                            encoding = "base64",
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new { id = 7001, state = "COMMENT" },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews/7001/comments" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 501, body = "Please handle null.", path = "src/Fetcher.cs", position = 18,
                                original_position = (int?)null, created_at = "2026-04-17T10:00:00Z",
                                user = new { id = 99, login = "meister-review-bot" },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoPullRequestFetcher(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://codeberg.example.com",
            "acme",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("Add provider-neutral fetchers", result.Title);
        Assert.Equal("feature/providers", result.SourceBranch);
        Assert.Equal(2, result.ChangedFiles.Count);
        Assert.Equal(ChangeType.Rename, result.ChangedFiles[0].ChangeType);
        Assert.Equal("src/LegacyProvider.cs", result.ChangedFiles[0].OriginalPath);
        Assert.Equal("src/Fetcher.cs", result.ChangedFiles[1].Path);
        var thread = Assert.Single(result.ExistingThreads!);

        // Forgejo groups review comments client-side and exposes no thread object, so the thread carries no
        // identifier rather than the first comment's.
        Assert.Null(thread.ThreadId);
        Assert.Equal("src/Fetcher.cs", thread.FilePath);

        // The comment author's numeric account id, in the same form the pull-request payload states it, so one
        // person is one identifier across both reads. The derived identifier beside it is a different value.
        var comment = Assert.Single(thread.Comments);
        Assert.Equal("99", comment.AuthorNativeId);
        Assert.NotEqual("99", comment.AuthorId?.ToString());
        Assert.NotNull(result.Author);
        Assert.Equal(ScmProvider.Forgejo, result.Author!.Host.Provider);
        Assert.Equal("https://codeberg.example.com", result.Author.Host.HostBaseUrl);
        Assert.Equal("88", result.Author.ExternalUserId);
        Assert.Equal("octo-dev", result.Author.Login);
        Assert.Equal("Octo Dev", result.Author.DisplayName);

        // Forgejo states nothing about a bot on this payload, so the signal stays unset.
        Assert.Null(result.Author.IsBot);
    }

    [Fact]
    public async Task FetchAsync_DeltaReview_ReturnsOnlyComparedFilesAndPreservesFullManifest()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var baselineRevision = new ReviewRevision("old-head", "base-sha", "base-sha", "old-head", "base-sha...old-head");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repositories/101" => ForgejoTestHelpers.CreateJsonResponse(new { full_name = "acme/propr" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            title = "Add provider-neutral fetchers",
                            body = "Fetch Forgejo pull requests without Azure-only code.",
                            state = "open",
                            merged = false,
                            head = new { @ref = "feature/providers", sha = "new-head" },
                            @base = new { @ref = "main", sha = "base-sha" },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/files?limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                filename = "src/NewProvider.cs", status = "renamed",
                                previous_filename = "src/LegacyProvider.cs", patch = "rename diff",
                            },
                            new
                            {
                                filename = "src/Fetcher.cs", status = "added", previous_filename = (string?)null,
                                patch = "+class Fetcher",
                            },
                            new
                            {
                                filename = "src/Stable.cs", status = "modified", previous_filename = (string?)null,
                                patch = "stable diff",
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/compare/old-head...new-head" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            files = new object[]
                            {
                                new
                                {
                                    filename = "src/NewProvider.cs", status = "renamed",
                                    previous_filename = "src/LegacyProvider.cs", patch = "rename diff",
                                },
                                new
                                {
                                    filename = "src/Fetcher.cs", status = "added", previous_filename = (string?)null,
                                    patch = "+class Fetcher",
                                },
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FNewProvider.cs?ref=new-head" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("public class NewProvider {}")),
                            encoding = "base64",
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FLegacyProvider.cs?ref=base-sha" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("public class LegacyProvider {}")),
                            encoding = "base64",
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FFetcher.cs?ref=new-head" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new
                        {
                            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("public class Fetcher {}")),
                            encoding = "base64",
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoPullRequestFetcher(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://codeberg.example.com",
            "acme",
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
    // and the current head does not contain it when it did not change, so the fetcher takes it from the listing
    // of the whole pull request and reads its content like a file of the delta. A requested file that the pull
    // request no longer contains adds nothing.
    [Fact]
    public async Task FetchAsync_DeltaReview_AddsTheRequestedFilesFromTheFullListing()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var baselineRevision = new ReviewRevision("old-head", "base-sha", "base-sha", "old-head", "base-sha...old-head");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repositories/101" => ForgejoTestHelpers.CreateJsonResponse(new { full_name = "acme/propr" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42" => ForgejoTestHelpers.CreateJsonResponse(
                    new
                    {
                        title = "Add provider-neutral fetchers",
                        body = (string?)null,
                        state = "open",
                        merged = false,
                        head = new { @ref = "feature/providers", sha = "new-head" },
                        @base = new { @ref = "main", sha = "base-sha" },
                    }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/files?limit=100" => ForgejoTestHelpers.CreateJsonResponse(
                    new object[]
                    {
                        new { filename = "src/Fetcher.cs", status = "modified", previous_filename = (string?)null, patch = "fetcher diff" },
                        new { filename = "src/Stable.cs", status = "modified", previous_filename = (string?)null, patch = "stable diff" },
                        new { filename = "src/Other.cs", status = "modified", previous_filename = (string?)null, patch = "other diff" },
                    }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/compare/old-head...new-head" => ForgejoTestHelpers.CreateJsonResponse(
                    new
                    {
                        files = new object[]
                        {
                            new { filename = "src/Fetcher.cs", status = "modified", previous_filename = (string?)null, patch = "fetcher delta" },
                        },
                    }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FFetcher.cs?ref=new-head" => Base64Content("class Fetcher { }"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FFetcher.cs?ref=base-sha" => Base64Content("class Fetcher;"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FStable.cs?ref=new-head" => Base64Content("class Stable { }"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/src%2FStable.cs?ref=base-sha" => Base64Content("class Stable;"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoPullRequestFetcher(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://codeberg.example.com",
            "acme",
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

        static HttpResponseMessage Base64Content(string content) => ForgejoTestHelpers.CreateJsonResponse(
            new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)), encoding = "base64" });
    }

    // Forgejo lists a renamed file without a patch, so the fetcher builds the diff from the content at the old and
    // the new path. A file counts as only moved when Forgejo reports no added and no deleted line and both contents
    // were read and are equal. A rename whose contents could not be read, and a rename that only adds the final
    // newline, which the built diff does not show, are reviewed. A file that was moved and changed keeps its
    // changed lines.
    [Fact]
    public async Task FetchAsync_RenamedFileWithTheSameContent_IsAnUnchangedMove()
    {
        static HttpResponseMessage Content(string text) => ForgejoTestHelpers.CreateJsonResponse(
            new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), encoding = "base64" });

        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42" => ForgejoTestHelpers.CreateJsonResponse(
                    new
                    {
                        title = "Move the packages",
                        state = "open",
                        merged = false,
                        head = new { @ref = "feature/move", sha = "head-sha" },
                        @base = new { @ref = "main", sha = "base-sha" },
                    }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/files?limit=100" => ForgejoTestHelpers.CreateJsonResponse(
                    new object[]
                    {
                        new { filename = "packages/core/Moved.ts", status = "renamed", previous_filename = "core/Moved.ts", additions = 0, deletions = 0 },
                        new { filename = "packages/core/Changed.ts", status = "renamed", previous_filename = "core/Changed.ts", additions = 1, deletions = 1 },
                        new
                        {
                            filename = "packages/core/Unreadable.ts", status = "renamed", previous_filename = "core/Unreadable.ts", additions = 0, deletions = 0
                        },
                        new { filename = "packages/core/Newline.ts", status = "renamed", previous_filename = "core/Newline.ts", additions = 1, deletions = 1 },
                    }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/packages%2Fcore%2FMoved.ts?ref=head-sha" =>
                    Content("export const moved = 1;\n"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/core%2FMoved.ts?ref=base-sha" =>
                    Content("export const moved = 1;\n"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/packages%2Fcore%2FChanged.ts?ref=head-sha" =>
                    Content("export const changed = 2;\n"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/core%2FChanged.ts?ref=base-sha" =>
                    Content("export const changed = 1;\n"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/packages%2Fcore%2FNewline.ts?ref=head-sha" =>
                    Content("export const newline = 1;\n"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/contents/core%2FNewline.ts?ref=base-sha" =>
                    Content("export const newline = 1;"),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoPullRequestFetcher(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://codeberg.example.com",
            "acme",
            "acme/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        var moved = Assert.Single(result.ChangedFiles, file => file.Path == "packages/core/Moved.ts");
        Assert.True(moved.ContentUnchanged);
        Assert.True(ReviewFileSelectionService.IsUnchangedMove(moved));

        var changed = Assert.Single(result.ChangedFiles, file => file.Path == "packages/core/Changed.ts");
        Assert.Equal(ChangeType.Rename, changed.ChangeType);
        Assert.Equal("core/Changed.ts", changed.OriginalPath);
        Assert.Contains("-export const changed = 1;", changed.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+export const changed = 2;", changed.UnifiedDiff, StringComparison.Ordinal);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(changed));

        var unreadable = Assert.Single(result.ChangedFiles, file => file.Path == "packages/core/Unreadable.ts");
        Assert.False(unreadable.ContentUnchanged);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(unreadable));

        var newline = Assert.Single(result.ChangedFiles, file => file.Path == "packages/core/Newline.ts");
        Assert.False(newline.ContentUnchanged);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(newline));
    }

    [Fact]
    public async Task FetchAsync_PathBasedRepositoryIdentifier_SkipsRepositoryLookup()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/42" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Fetch path-based Forgejo identifiers",
                            body = "Support owner/repo identifiers without numeric repository ids.",
                            state = "open",
                            merged = false,
                            head = new { @ref = "feature/providers", sha = "head-sha" },
                            @base = new { @ref = "main", sha = "base-sha" },
                        }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/42/files?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/42/reviews?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoPullRequestFetcher(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://codeberg.example.com",
            "local_admin",
            "local_admin/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("Fetch path-based Forgejo identifiers", result.Title);
        Assert.Equal("feature/providers", result.SourceBranch);
        Assert.Empty(result.ChangedFiles);
    }

    [Fact]
    public async Task FetchAsync_PayloadWithoutUser_YieldsNoAuthor()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new
                        {
                            title = "Add provider-neutral fetchers",
                            body = "Fetch Forgejo pull requests without Azure-only code.",
                            state = "open",
                            merged = false,
                            head = new { @ref = "feature/providers", sha = "head-sha" },
                            @base = new { @ref = "main", sha = "base-sha" },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/files?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoPullRequestFetcher(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://codeberg.example.com",
            "acme",
            "acme/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Null(result.Author);
    }
}

public sealed class ForgejoCodeReviewPublicationServiceTests
{
    [Fact]
    public async Task PublishReviewAsync_PostsOneReviewWithSummaryAndInlineComments()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision(
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233",
            "00112233445566778899aabbccddeeff00112233",
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233...aabbccddeeff00112233445566778899aabbccdd");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [
                new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard this null case."),
                new ReviewComment(null, null, CommentSeverity.Info, "No blocking issues found."),
            ]);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);

        string? postedBody = null;
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://codeberg.example.com/api/v1/user")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100")
            {
                return ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>());
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews")
            {
                postedBody = await request.Content!.ReadAsStringAsync();
                return ForgejoTestHelpers.CreateJsonResponse(new { id = 9001 });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new ForgejoCodeReviewPublicationService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.NotNull(postedBody);
        using var document = JsonDocument.Parse(postedBody);
        Assert.Equal(
            "aabbccddeeff00112233445566778899aabbccdd",
            document.RootElement.GetProperty("commit_id").GetString());
        Assert.Equal("COMMENT", document.RootElement.GetProperty("event").GetString());
        var summary = document.RootElement.GetProperty("body").GetString();
        Assert.Contains("Looks solid overall.", summary, StringComparison.Ordinal);
        Assert.Contains("No blocking issues found.", summary, StringComparison.Ordinal);
        TestPostedCommentComposer.AssertMarkedOnce(summary, TestPostedCommentComposer.DistinctiveMarker);
        var comments = document.RootElement.GetProperty("comments");
        Assert.Equal(1, comments.GetArrayLength());
        Assert.Equal("src/file.ts", comments[0].GetProperty("path").GetString());
        Assert.Equal(18, comments[0].GetProperty("new_position").GetInt32());
        Assert.Equal(
            "![Severity: Warning](https://img.shields.io/badge/Severity-Warning-64748b?style=flat-square)\n\nGuard this null case.\n\n" +
            TestPostedCommentComposer.DistinctiveMarker,
            comments[0].GetProperty("body").GetString());
    }

    [Fact]
    public async Task PublishReviewAsync_NormalizesInlineCommentPathBeforePosting()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision(
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233",
            "00112233445566778899aabbccddeeff00112233",
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233...aabbccddeeff00112233445566778899aabbccdd");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [new ReviewComment("  /src/file.ts  ", 18, CommentSeverity.Warning, "Guard this null case.")]);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);

        string? postedBody = null;
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://codeberg.example.com/api/v1/user")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100")
            {
                return ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>());
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews")
            {
                postedBody = await request.Content!.ReadAsStringAsync();
                return ForgejoTestHelpers.CreateJsonResponse(new { id = 9001 });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new ForgejoCodeReviewPublicationService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.NotNull(postedBody);
        using var document = JsonDocument.Parse(postedBody);
        var comments = document.RootElement.GetProperty("comments");
        Assert.Equal(1, comments.GetArrayLength());
        Assert.Equal("src/file.ts", comments[0].GetProperty("path").GetString());
        TestPostedCommentComposer.AssertMarkedOnce(
            comments[0].GetProperty("body").GetString(),
            TestPostedCommentComposer.DistinctiveMarker);
    }

    [Fact]
    public async Task PublishReviewAsync_WithInvalidRevision_OmitsCommitIdFromPayload()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision(
            "review_requested-head-sha",
            "base-sha",
            "base-sha",
            "review_requested-head-sha",
            "base-sha...review_requested-head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard this null case.")]);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);

        string? postedBody = null;
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://codeberg.example.com/api/v1/user")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100")
            {
                return ForgejoTestHelpers.CreateJsonResponse(Array.Empty<object>());
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews")
            {
                postedBody = await request.Content!.ReadAsStringAsync();
                return ForgejoTestHelpers.CreateJsonResponse(new { id = 9001 });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new ForgejoCodeReviewPublicationService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.NotNull(postedBody);
        using var document = JsonDocument.Parse(postedBody);
        Assert.False(document.RootElement.TryGetProperty("commit_id", out _));
        Assert.Equal("COMMENT", document.RootElement.GetProperty("event").GetString());
    }

    [Fact]
    public async Task PublishReviewAsync_WithExistingPendingReview_DeletesPendingReviewBeforePosting()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision(
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233",
            "00112233445566778899aabbccddeeff00112233",
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233...aabbccddeeff00112233445566778899aabbccdd");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard this null case.")]);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);

        var requests = new List<string>();
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(async request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");

            if (request.RequestUri!.AbsoluteUri == "https://codeberg.example.com/api/v1/user")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" });
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100")
            {
                return ForgejoTestHelpers.CreateJsonResponse(
                    new object[]
                    {
                        new { id = 7001, state = "PENDING", user = new { id = 99, login = "meister-review-bot" } },
                        new { id = 7002, state = "COMMENT", user = new { id = 99, login = "meister-review-bot" } },
                    });
            }

            if (request.Method == HttpMethod.Delete && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews/7001")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { id = 9001 });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var sut = new ForgejoCodeReviewPublicationService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer);

        Assert.Equal(
            [
                "GET https://codeberg.example.com/api/v1/user",
                "GET https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100",
                "DELETE https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews/7001",
                "POST https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews",

                // Best-effort follow-up read that captures the created comment ids for posted-comment provenance.
                "GET https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews/9001/comments",
            ],
            requests);
    }

    [Fact]
    public async Task PublishReviewAsync_FailureIncludesResponseBody()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "4201", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "base-sha", "head-sha", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var result = new ReviewResult(
            "Looks solid overall.",
            [new ReviewComment("src/file.ts", 18, CommentSeverity.Warning, "Guard this null case.")]);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);

        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(Array.Empty<object>()),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews" => new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("invalid line anchor for diff"),
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        var sut = new ForgejoCodeReviewPublicationService(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory,
            TestPostedCommentComposer.Distinctive);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.PublishReviewAsync(clientId, review, revision, result, reviewer));

        Assert.Contains("500", error.Message, StringComparison.Ordinal);
        Assert.Contains("invalid line anchor for diff", error.Message, StringComparison.Ordinal);
    }
}

public sealed class ForgejoReviewDiscoveryProviderTests
{
    [Fact]
    public async Task ListOpenReviewsAsync_WithRequestedReviewer_FiltersToMatchingReviews()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var reviewer = new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls?state=open&limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 4201,
                                number = 42,
                                title = "Provider neutral adapters",
                                html_url = "https://codeberg.example.com/acme/propr/pulls/42",
                                state = "open",
                                merged = false,
                                head = new { @ref = "feature/providers", sha = "head-sha" },
                                @base = new { @ref = "main", sha = "base-sha" },
                                requested_reviewers = new object[]
                                {
                                    new { id = 99, login = "meister-review-bot", full_name = "Meister Review Bot" },
                                },
                            },
                            new
                            {
                                id = 4301,
                                number = 43,
                                title = "Unassigned review",
                                html_url = "https://codeberg.example.com/acme/propr/pulls/43",
                                state = "open",
                                merged = false,
                                head = new { @ref = "feature/other", sha = "head-sha-2" },
                                @base = new { @ref = "main", sha = "base-sha-2" },
                                requested_reviewers = new object[]
                                {
                                    new { id = 12, login = "other-reviewer", full_name = "Other Reviewer" },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoReviewDiscoveryProvider(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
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
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls?state=open&limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 4201,
                                number = 42,
                                title = "Provider neutral adapters",
                                html_url = "https://codeberg.example.com/acme/propr/pulls/42",
                                state = "open",
                                merged = false,
                                head = new { @ref = "feature/providers", sha = "head-sha" },
                                @base = new { @ref = "main", sha = "base-sha" },
                                requested_reviewers = new object[]
                                {
                                    new { id = 99, login = "meister-review-bot", full_name = "Meister Review Bot" },
                                },
                            },
                            new
                            {
                                id = 4301,
                                number = 43,
                                title = "Unassigned review",
                                html_url = "https://codeberg.example.com/acme/propr/pulls/43",
                                state = "open",
                                merged = false,
                                head = new { @ref = "feature/other", sha = "head-sha-2" },
                                @base = new { @ref = "main", sha = "base-sha-2" },
                                requested_reviewers = new object[]
                                {
                                    new { id = 12, login = "other-reviewer", full_name = "Other Reviewer" },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoReviewDiscoveryProvider(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.ListOpenReviewsAsync(clientId, repository, null);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, item => item.CodeReview.Number == 42);
        Assert.Contains(result, item => item.CodeReview.Number == 43);
    }

    [Fact]
    public async Task ListOpenReviewsAsync_FallsBackToAssigneeWhenRequestedReviewerMissing()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var repository = new RepositoryRef(host, "local_admin/propr", "local_admin", "local_admin/propr");
        var reviewer = new ReviewerIdentity(host, "17", "local_admin", "Local Admin", false);
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls?state=open&limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 9009,
                                number = 9,
                                title = "Honor local_admin assignee",
                                html_url = "https://codeberg.example.com/local_admin/propr/pulls/9",
                                state = "open",
                                merged = false,
                                head = new { @ref = "feature/providers", sha = "head-sha" },
                                @base = new { @ref = "main", sha = "base-sha" },
                                requested_reviewers = Array.Empty<object>(),
                                assignees = new object[]
                                {
                                    new { id = 17, login = "local_admin", full_name = "Local Admin" },
                                },
                            },
                            new
                            {
                                id = 9010,
                                number = 10,
                                title = "Assigned to someone else",
                                html_url = "https://codeberg.example.com/local_admin/propr/pulls/10",
                                state = "open",
                                merged = false,
                                head = new { @ref = "feature/other", sha = "head-sha-2" },
                                @base = new { @ref = "main", sha = "base-sha-2" },
                                requested_reviewers = Array.Empty<object>(),
                                assignees = new object[]
                                {
                                    new { id = 21, login = "other-reviewer", full_name = "Other Reviewer" },
                                },
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoReviewDiscoveryProvider(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.ListOpenReviewsAsync(clientId, repository, reviewer);

        var item = Assert.Single(result);
        Assert.Equal(9, item.CodeReview.Number);
        Assert.Equal("local_admin", item.RequestedReviewerIdentity!.Login);
        Assert.Equal("17", item.RequestedReviewerIdentity.ExternalUserId);
    }
}

public sealed class ForgejoReviewThreadStatusProviderTests
{
    [Fact]
    public async Task GetReviewerThreadStatusesAsync_ReviewerOwnedAnchors_ReturnsHistoryAndReplyCounts()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repositories/101" => ForgejoTestHelpers.CreateJsonResponse(new { full_name = "acme/propr" }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews?limit=100" => ForgejoTestHelpers
                    .CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 7001, state = "COMMENT",
                                user = new { id = 99, login = "meister-dev", full_name = "Meister Dev" },
                            },
                            new
                            {
                                id = 7002, state = "COMMENT",
                                user = new { id = 7, login = "octocat", full_name = "Octocat" },
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews/7001/comments" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 501, body = "Please handle null.", path = "src/feature.ts", position = 18,
                                user = new { id = 99, login = "meister-dev", full_name = "Meister Dev" },
                                created_at = "2026-04-14T08:00:00Z",
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/acme/propr/pulls/42/reviews/7002/comments" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 502, body = "Done.", path = "src/feature.ts", position = 18,
                                user = new { id = 7, login = "octocat", full_name = "Octocat" },
                                created_at = "2026-04-14T08:01:00Z",
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoReviewThreadStatusProvider(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://codeberg.example.com",
            "acme",
            "101",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Null(entry.ThreadId);
        Assert.Equal("Active", entry.Status);
        Assert.Equal("src/feature.ts", entry.FilePath);
        Assert.Equal(1, entry.NonReviewerReplyCount);
        Assert.Contains("meister-dev: Please handle null.", entry.CommentHistory);
        Assert.Contains("octocat: Done.", entry.CommentHistory);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_PathBasedRepositoryIdentifier_SkipsRepositoryLookup()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com");
        var connectionRepository = ForgejoTestHelpers.CreateConnectionRepository(clientId, host);
        var httpClientFactory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri switch
            {
                "https://codeberg.example.com/api/v1/user" => ForgejoTestHelpers.CreateJsonResponse(new { login = "meister-dev" }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/42/reviews?limit=100" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 7001, state = "COMMENT",
                                user = new { id = 99, login = "meister-dev", full_name = "Meister Dev" },
                            },
                            new
                            {
                                id = 7002, state = "COMMENT",
                                user = new { id = 7, login = "octocat", full_name = "Octocat" },
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/42/reviews/7001/comments" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 501, body = "Please handle null.", path = "src/feature.ts", position = 18,
                                user = new { id = 99, login = "meister-dev", full_name = "Meister Dev" },
                                created_at = "2026-04-14T08:00:00Z",
                            },
                        }),
                "https://codeberg.example.com/api/v1/repos/local_admin/propr/pulls/42/reviews/7002/comments" =>
                    ForgejoTestHelpers.CreateJsonResponse(
                        new object[]
                        {
                            new
                            {
                                id = 502, body = "Done.", path = "src/feature.ts", position = 18,
                                user = new { id = 7, login = "octocat", full_name = "Octocat" },
                                created_at = "2026-04-14T08:01:00Z",
                            },
                        }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        var sut = new ForgejoReviewThreadStatusProvider(
            new ForgejoConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://codeberg.example.com",
            "local_admin",
            "local_admin/propr",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Null(entry.ThreadId);
        Assert.Equal("src/feature.ts", entry.FilePath);
        Assert.Equal(1, entry.NonReviewerReplyCount);
    }
}

internal static class ForgejoTestHelpers
{
    public static IClientScmConnectionRepository CreateConnectionRepository(
        Guid clientId,
        ProviderHostRef host,
        string secret = "forgejo-token")
    {
        var repository = Substitute.For<IClientScmConnectionRepository>();
        repository.GetOperationalConnectionAsync(clientId, host, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.Forgejo,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken,
                    "Forgejo",
                    secret,
                    true));
        return repository;
    }

    public static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("ForgejoProvider")
            .Returns(new HttpClient(new StubHttpMessageHandler(request => Task.FromResult(responder(request)))));
        return factory;
    }

    public static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("ForgejoProvider").Returns(new HttpClient(new StubHttpMessageHandler(responder)));
        return factory;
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
