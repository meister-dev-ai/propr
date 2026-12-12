// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

public sealed class GitHubCodeReviewQueryServiceTests
{
    [Fact]
    public async Task GetReviewAsync_ReturnsNormalizedReviewMetadataAndRevision()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);

        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetOperationalConnectionAsync(clientId, host, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.GitHub,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken,
                    "GitHub",
                    "ghp_test",
                    true));

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("GitHubProvider")
            .Returns(
                new HttpClient(
                    new StubHttpMessageHandler(request => request.RequestUri!.AbsoluteUri switch
                    {
                        "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
                        "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                            new
                            {
                                title = "Add provider-neutral adapters",
                                html_url = "https://github.com/acme/propr/pull/42",
                                state = "open",
                                merged_at = (string?)null,
                                head = new { @ref = "feature/providers", sha = "head-sha" },
                                @base = new { @ref = "main", sha = "base-sha", repo = new { id = 101, full_name = "acme/propr" } },
                                requested_reviewers = new object[]
                                {
                                    new
                                    {
                                        id = 99, login = "meister-review-bot[bot]", name = "Meister Review Bot",
                                        type = "Bot",
                                    },
                                },
                            }),
                        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                    })));

        var sut = new GitHubCodeReviewQueryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewAsync(clientId, review);

        Assert.NotNull(result);
        Assert.Equal(CodeReviewState.Open, result!.ReviewState);
        Assert.Equal("Add provider-neutral adapters", result.Title);
        Assert.Equal("feature/providers", result.SourceBranch);
        Assert.Equal("main", result.TargetBranch);
        Assert.Equal("head-sha", result.ReviewRevision!.HeadSha);
        Assert.Equal("base-sha", result.ReviewRevision.BaseSha);
        Assert.Equal("meister-review-bot[bot]", result.RequestedReviewerIdentity!.Login);
        Assert.Equal("101", result.ProviderRepositoryId);
    }

    [Fact]
    public async Task GetReviewAsync_AppInstallation_UsesInstallationTokenForPullRequestLookup()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);

        var connectionRepository = GitHubAppTestHelpers.CreateAppInstallationConnectionRepository(clientId, host);
        var seenAuthorizationHeaders = new List<string?>();
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("GitHubProvider")
            .Returns(
                new HttpClient(
                    new StubHttpMessageHandler(request =>
                    {
                        seenAuthorizationHeaders.Add(request.Headers.Authorization?.Parameter);
                        return request.RequestUri!.AbsoluteUri switch
                        {
                            "https://api.github.com/app/installations/789012" => CreateJsonResponse(new { account = new { login = "acme-platform" } }),
                            "https://api.github.com/app/installations/789012/access_tokens" => CreateJsonResponse(
                                new
                                {
                                    token = "installation-token",
                                    expires_at = DateTimeOffset.UtcNow.AddHours(1),
                                }),
                            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                                new
                                {
                                    title = "Add provider-neutral adapters",
                                    html_url = "https://github.com/acme/propr/pull/42",
                                    state = "open",
                                    merged_at = (string?)null,
                                    head = new { @ref = "feature/providers", sha = "head-sha" },
                                    @base = new { @ref = "main", sha = "base-sha" },
                                    requested_reviewers = Array.Empty<object>(),
                                }),
                            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                        };
                    })));

        var sut = new GitHubCodeReviewQueryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewAsync(clientId, review);

        Assert.NotNull(result);
        Assert.Contains("installation-token", seenAuthorizationHeaders);
    }

    [Fact]
    public async Task GetReviewAsync_AppInstallationPermissionLoss_ThrowsActionableInvalidOperationException()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);

        var connectionRepository = GitHubAppTestHelpers.CreateAppInstallationConnectionRepository(clientId, host);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("GitHubProvider")
            .Returns(
                new HttpClient(
                    new StubHttpMessageHandler(request => request.RequestUri!.AbsoluteUri switch
                    {
                        "https://api.github.com/app/installations/789012" => CreateJsonResponse(new { account = new { login = "acme-platform" } }),
                        "https://api.github.com/app/installations/789012/access_tokens" => CreateJsonResponse(
                            new
                            {
                                token = "installation-token",
                                expires_at = DateTimeOffset.UtcNow.AddHours(1),
                            }),
                        "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                            new { message = "Resource not accessible by integration" },
                            HttpStatusCode.Forbidden),
                        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                    })));

        var sut = new GitHubCodeReviewQueryService(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.GetReviewAsync(clientId, review));

        Assert.Contains("no longer has permission", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Resource not accessible by integration", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // GitHub counts the added and deleted lines of each file. A rename counts as only moved when GitHub reports no
    // added and no deleted line and both contents were read and are equal. A rename whose contents could not be read
    // is reviewed, and a rename with changed lines keeps its patch.
    [Fact]
    public async Task PullRequestFetcher_TakesAnUnchangedMoveFromZeroCountsAndEqualContents_AndNeverFromAFailedRead()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        const string changedPatch = "@@ -1 +1 @@\n-public class Before {}\n+public class After {}";
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Move the providers",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/move", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(
                new object[]
                {
                    new { filename = "src/moved/Moved.cs", status = "renamed", previous_filename = "src/Moved.cs", additions = 0, deletions = 0 },
                    new { filename = "src/moved/Unreadable.cs", status = "renamed", previous_filename = "src/Unreadable.cs", additions = 0, deletions = 0 },
                    new
                    {
                        filename = "src/moved/Changed.cs", status = "renamed", previous_filename = "src/Changed.cs", additions = 1, deletions = 1,
                        patch = changedPatch,
                    },
                }),
            "https://api.github.com/repos/acme/propr/contents/src%2Fmoved%2FMoved.cs?ref=head-sha" => CreateContentResponse("public class Moved {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2FMoved.cs?ref=base-sha" => CreateContentResponse("public class Moved {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2Fmoved%2FChanged.cs?ref=head-sha" => CreateContentResponse("public class After {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2FChanged.cs?ref=base-sha" => CreateContentResponse("public class Before {}"),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new { data = new { repository = new { pullRequest = new { reviewThreads = new { nodes = Array.Empty<object>() } } } } }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "acme",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        var moved = Assert.Single(result.ChangedFiles, file => file.Path == "src/moved/Moved.cs");
        Assert.True(moved.ContentUnchanged);
        Assert.True(ReviewFileSelectionService.IsUnchangedMove(moved));

        var unreadable = Assert.Single(result.ChangedFiles, file => file.Path == "src/moved/Unreadable.cs");
        Assert.False(unreadable.ContentUnchanged);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(unreadable));

        var changed = Assert.Single(result.ChangedFiles, file => file.Path == "src/moved/Changed.cs");
        Assert.Equal(ChangeType.Rename, changed.ChangeType);
        Assert.Equal("src/Changed.cs", changed.OriginalPath);
        Assert.Equal(changedPatch, changed.UnifiedDiff);
        Assert.False(ReviewFileSelectionService.IsUnchangedMove(changed));
    }

    [Fact]
    public async Task PullRequestFetcher_ReturnsChangedFilesAndThreads()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = "Fetch GitHub pull requests without Azure-only code.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                    user = new { id = 4242, login = "octo-dev", name = "Octo Dev", type = "User" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(
                new object[]
                {
                    new
                    {
                        filename = "src/OldProvider.cs", status = "renamed",
                        previous_filename = "src/LegacyProvider.cs", patch = "rename diff",
                    },
                    new
                    {
                        filename = "src/Fetcher.cs", status = "added", previous_filename = (string?)null,
                        patch = "+class Fetcher",
                    },
                }),
            "https://api.github.com/repos/acme/propr/contents/src%2FOldProvider.cs?ref=head-sha" =>
                CreateContentResponse("public class OldProvider {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2FLegacyProvider.cs?ref=base-sha" =>
                CreateContentResponse("public class LegacyProvider {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2FFetcher.cs?ref=head-sha" => CreateContentResponse("public class Fetcher {}"),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new
                            {
                                reviewThreads = new
                                {
                                    nodes = new object[]
                                    {
                                        new
                                        {
                                            id = "PRRT_501",
                                            isResolved = false,
                                            path = "src/Fetcher.cs",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501,
                                                        body = "Please handle null.",
                                                        createdAt = "2026-04-17T10:00:00Z",
                                                        author = new
                                                            { login = "meister-review-bot[bot]", databaseId = 99 },
                                                    },
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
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
        Assert.Equal("PRRT_501", thread.ThreadId);
        Assert.Equal("src/Fetcher.cs", thread.FilePath);

        // The comment author's numeric account id, in the same form the pull-request payload states it, so one
        // person is one identifier across both reads. The derived identifier beside it is a different value.
        var comment = Assert.Single(thread.Comments);
        Assert.Equal("99", comment.AuthorNativeId);
        Assert.NotEqual("99", comment.AuthorId?.ToString());
        Assert.NotNull(result.Author);
        Assert.Equal(ScmProvider.GitHub, result.Author!.Host.Provider);
        Assert.Equal("https://github.com", result.Author.Host.HostBaseUrl);
        Assert.Equal("4242", result.Author.ExternalUserId);
        Assert.Equal("octo-dev", result.Author.Login);
        Assert.Equal("Octo Dev", result.Author.DisplayName);
        Assert.False(result.Author.IsBot);
    }

    [Fact]
    public async Task PullRequestFetcher_AuthorTypedAsBot_ReportsTheBotSignal()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Bump dependencies",
                    body = "Automated dependency update.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "dependabot/nuget", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                    user = new { id = 49699333, login = "dependabot[bot]", type = "Bot" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(Array.Empty<object>()),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new { reviewThreads = new { nodes = Array.Empty<object>() } },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "acme",
            "acme/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("49699333", result.Author!.ExternalUserId);
        Assert.True(result.Author.IsBot);

        // GitHub does not usually populate "name" on this response, so the display name is often absent.
        Assert.Null(result.Author.DisplayName);
    }

    [Fact]
    public async Task PullRequestFetcher_PayloadWithoutUser_YieldsNoAuthor()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = "Fetch GitHub pull requests without Azure-only code.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(Array.Empty<object>()),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new { reviewThreads = new { nodes = Array.Empty<object>() } },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "acme",
            "acme/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Null(result.Author);
    }

    [Fact]
    public async Task ThreadContextFetch_ReportsTheSameAuthorAsTheReviewFetch()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = "Fetch GitHub pull requests without Azure-only code.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                    user = new { id = 4242, login = "octo-dev", name = "Octo Dev", type = "User" },
                }),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new { reviewThreads = new { nodes = Array.Empty<object>() } },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchThreadContextAsync(
            "https://github.com",
            "acme",
            "acme/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("4242", result.Author!.ExternalUserId);
        Assert.Equal("octo-dev", result.Author.Login);
        Assert.Equal("Octo Dev", result.Author.DisplayName);
    }

    [Fact]
    public async Task PullRequestFetcher_DeltaReview_ReturnsOnlyComparedFilesAndPreservesFullManifest()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var baselineRevision = new ReviewRevision("old-head", "base-sha", null, "old-head", "base-sha...old-head");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = "Fetch GitHub pull requests without Azure-only code.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "new-head" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(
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
            "https://api.github.com/repos/acme/propr/compare/old-head...new-head?per_page=100" => CreateJsonResponse(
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
            "https://api.github.com/repos/acme/propr/contents/src%2FNewProvider.cs?ref=new-head" =>
                CreateContentResponse("public class NewProvider {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2FLegacyProvider.cs?ref=base-sha" =>
                CreateContentResponse("public class LegacyProvider {}"),
            "https://api.github.com/repos/acme/propr/contents/src%2FFetcher.cs?ref=new-head" =>
                CreateContentResponse("public class Fetcher {}"),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new
                            {
                                reviewThreads = new
                                {
                                    nodes = Array.Empty<object>(),
                                },
                            },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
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
    public async Task PullRequestFetcher_DeltaReview_AddsTheRequestedFilesFromTheFullListing()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var baselineRevision = new ReviewRevision("old-head", "base-sha", null, "old-head", "base-sha...old-head");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = (string?)null,
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "new-head" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(
                new object[]
                {
                    new { filename = "src/Fetcher.cs", status = "modified", previous_filename = (string?)null, patch = "fetcher diff" },
                    new { filename = "src/Stable.cs", status = "modified", previous_filename = (string?)null, patch = "stable diff" },
                    new { filename = "src/Other.cs", status = "modified", previous_filename = (string?)null, patch = "other diff" },
                }),
            "https://api.github.com/repos/acme/propr/compare/old-head...new-head?per_page=100" => CreateJsonResponse(
                new
                {
                    files = new object[]
                    {
                        new { filename = "src/Fetcher.cs", status = "modified", previous_filename = (string?)null, patch = "fetcher delta" },
                    },
                }),
            "https://api.github.com/repos/acme/propr/contents/src%2FFetcher.cs?ref=new-head" => CreateContentResponse("class Fetcher { }"),
            "https://api.github.com/repos/acme/propr/contents/src%2FFetcher.cs?ref=base-sha" => CreateContentResponse("class Fetcher;"),
            "https://api.github.com/repos/acme/propr/contents/src%2FStable.cs?ref=new-head" => CreateContentResponse("class Stable { }"),
            "https://api.github.com/repos/acme/propr/contents/src%2FStable.cs?ref=base-sha" => CreateContentResponse("class Stable;"),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new { data = new { repository = new { pullRequest = new { reviewThreads = new { nodes = Array.Empty<object>() } } } } }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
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
    }

    [Fact]
    public async Task PullRequestFetcher_AppInstallation_UsesInstallationTokenAcrossRuntimeCalls()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = GitHubAppTestHelpers.CreateAppInstallationConnectionRepository(clientId, host);
        var seenAuthorizationHeaders = new List<string?>();
        var httpClientFactory = CreateHttpClientFactory(request =>
        {
            seenAuthorizationHeaders.Add(request.Headers.Authorization?.Parameter);
            return request.RequestUri!.AbsoluteUri switch
            {
                "https://api.github.com/app/installations/789012" => CreateJsonResponse(new { account = new { login = "acme-platform" } }),
                "https://api.github.com/app/installations/789012/access_tokens" => CreateJsonResponse(
                    new
                    {
                        token = "installation-token",
                        expires_at = DateTimeOffset.UtcNow.AddHours(1),
                    }),
                "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                    new
                    {
                        title = "Add provider-neutral fetchers",
                        body = "Fetch GitHub pull requests without Azure-only code.",
                        state = "open",
                        merged_at = (string?)null,
                        head = new { @ref = "feature/providers", sha = "head-sha" },
                        @base = new { @ref = "main", sha = "base-sha" },
                    }),
                "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(Array.Empty<object>()),
                "https://api.github.com/graphql" => CreateJsonResponse(
                    new
                    {
                        data = new
                        {
                            repository = new
                            {
                                pullRequest = new
                                {
                                    reviewThreads = new
                                    {
                                        nodes = Array.Empty<object>(),
                                    },
                                },
                            },
                        },
                    }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "acme",
            "acme/propr",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("Add provider-neutral fetchers", result.Title);
        Assert.Contains("installation-token", seenAuthorizationHeaders);
    }

    [Fact]
    public async Task PullRequestFetcher_AcceptsOwnerRepoRepositoryIdWithoutNumericLookup()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repos/meister-dev-ai/propr/pulls/8" => CreateJsonResponse(
                new
                {
                    title = "GitHub webhook repro",
                    body = "Exercises repository path fallback.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/meister-dev-ai/propr/pulls/8/files?per_page=100" => CreateJsonResponse(Array.Empty<object>()),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new
                            {
                                reviewThreads = new
                                {
                                    nodes = Array.Empty<object>(),
                                },
                            },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "meister-dev-ai",
            "meister-dev-ai/propr",
            8,
            1,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        Assert.Equal("GitHub webhook repro", result.Title);
        Assert.Equal("propr", result.RepositoryName);
        Assert.Empty(result.ChangedFiles);
    }

    [Fact]
    public async Task PullRequestFetcher_NullCommentDatabaseIds_StillCarriesTheThreadNodeId()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = "Fetch GitHub pull requests without Azure-only code.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(Array.Empty<object>()),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new
                            {
                                reviewThreads = new
                                {
                                    nodes = new object[]
                                    {
                                        new
                                        {
                                            id = "PRRT_n2",
                                            isResolved = false,
                                            path = "src/Fetcher.cs",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = (int?)null,
                                                        body = "Please handle null.",
                                                        createdAt = "2026-04-17T10:00:00Z",
                                                        author = new { login = "meister-review-bot[bot]", databaseId = 99 },
                                                    },
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "acme",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        var thread = Assert.Single(result.ExistingThreads!);
        Assert.Equal("PRRT_n2", thread.ThreadId);
        Assert.Equal(0, Assert.Single(thread.Comments).CommentId);
    }

    [Fact]
    public async Task PullRequestFetcher_LargeCommentDatabaseIds_StillCarriesTheThreadNodeId()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
            "https://api.github.com/repos/acme/propr/pulls/42" => CreateJsonResponse(
                new
                {
                    title = "Add provider-neutral fetchers",
                    body = "Fetch GitHub pull requests without Azure-only code.",
                    state = "open",
                    merged_at = (string?)null,
                    head = new { @ref = "feature/providers", sha = "head-sha" },
                    @base = new { @ref = "main", sha = "base-sha" },
                }),
            "https://api.github.com/repos/acme/propr/pulls/42/files?per_page=100" => CreateJsonResponse(Array.Empty<object>()),
            "https://api.github.com/graphql" => CreateJsonResponse(
                new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new
                            {
                                reviewThreads = new
                                {
                                    nodes = new object[]
                                    {
                                        new
                                        {
                                            id = "PRRT_3197004556",
                                            isResolved = false,
                                            path = "src/Fetcher.cs",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 3197004556L,
                                                        body = "Please handle null.",
                                                        createdAt = "2026-04-17T10:00:00Z",
                                                        author = new { login = "meister-review-bot[bot]", databaseId = 223894421L },
                                                    },
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var sut = new GitHubPullRequestFetcher(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.FetchAsync(
            "https://github.com",
            "acme",
            "101",
            42,
            7,
            clientId: clientId,
            cancellationToken: CancellationToken.None);

        var thread = Assert.Single(result.ExistingThreads!);
        Assert.Equal("PRRT_3197004556", thread.ThreadId);
        Assert.Equal(3197004556L, Assert.Single(thread.Comments).CommentId);
    }

    private static IClientScmConnectionRepository CreateConnectionRepository(Guid clientId, ProviderHostRef host)
    {
        var repository = Substitute.For<IClientScmConnectionRepository>();
        repository.GetOperationalConnectionAsync(clientId, host, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    Guid.NewGuid(),
                    clientId,
                    ScmProvider.GitHub,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken,
                    "GitHub",
                    "ghp_test",
                    true));
        return repository;
    }

    private static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("GitHubProvider")
            .Returns(new HttpClient(new StubHttpMessageHandler(request => responder(request))));
        return factory;
    }

    private static HttpResponseMessage CreateContentResponse(string content)
    {
        return CreateJsonResponse(
            new
            {
                content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
                encoding = "base64",
            });
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T payload, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload)),
        };
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
