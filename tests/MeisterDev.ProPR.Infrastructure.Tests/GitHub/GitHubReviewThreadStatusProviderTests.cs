// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

public sealed class GitHubReviewThreadStatusProviderTests
{
    [Theory]
    [InlineData("RIGHT", true, true)]
    [InlineData("LEFT", true, false)]
    [InlineData("RIGHT", false, false)]
    public async Task ConcernAnchorUsesTheNativeOriginalRootPositionAndNullablePublicationTime(string side, bool published, bool known)
    {
        var client = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var origin = DateTimeOffset.Parse("2026-10-01T12:00:00Z");
        var factory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri == "https://api.github.com/user"
            ? CreateJsonResponse(new { login = "meister-dev" })
            : CreateJsonResponse(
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
                                    pageInfo = new { hasNextPage = false }, nodes = new[]
                                    {
                                        new
                                        {
                                            id = "T", isResolved = true,
                                            path = "renamed.cs", line = 99, originalLine = 12, diffSide = side, subjectType = "LINE",
                                            comments = new
                                            {
                                                pageInfo = new { hasNextPage = false }, nodes = new[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501, body = "Verified concern", author = new { login = "human" }, path = "original.cs",
                                                        originalLine = 12, originalCommit = new { oid = "original-head" },
                                                        publishedAt = published ? (DateTimeOffset?)origin : null,
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }));
        var sut = new GitHubReviewThreadStatusProvider(new GitHubConnectionVerifier(CreateConnectionRepository(client, host), factory), factory);
        var snapshot = await sut.ReadSnapshotAsync("https://github.com", "acme", "acme/propr", 42, ThreadOwnershipResolver.None, client);
        var anchor = Assert.Single(snapshot.Threads).ConcernAnchor;
        Assert.NotNull(anchor);
        Assert.Equal(known, anchor.IsKnown);
        Assert.Equal("original.cs", anchor.FilePath);
        Assert.Equal(12, anchor.StartLine);
        Assert.Equal(published ? origin : null, anchor.OriginAt);
        Assert.Equal(side == "RIGHT" ? "original-head" : null, anchor.CommitSha);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_ReviewerOwnedThreads_ReturnsHistoryAndReplyCounts()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(async request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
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
                                            path = "src/feature.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501, body = "Please handle null.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "meister-dev" },
                                                    },
                                                    new
                                                    {
                                                        databaseId = 502, body = "Done.",
                                                        createdAt = "2026-04-14T08:01:00Z",
                                                        author = new { login = "octocat" },
                                                    },
                                                },
                                            },
                                        },
                                        new
                                        {
                                            id = "PRRT_601",
                                            isResolved = true,
                                            path = "src/ignore.ts",
                                            line = 10,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 601, body = "User thread.",
                                                        createdAt = "2026-04-14T08:02:00Z",
                                                        author = new { login = "octocat" },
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
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "acme",
            "101",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("PRRT_501", entry.ThreadId);
        Assert.Equal("Active", entry.Status);
        Assert.Equal("src/feature.ts", entry.FilePath);
        Assert.Equal(1, entry.NonReviewerReplyCount);
        Assert.Contains("meister-dev: Please handle null.", entry.CommentHistory);
        Assert.Contains("octocat: Done.", entry.CommentHistory);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_ResolvedThread_MapsToFixedStatus()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
            "https://api.github.com/repositories/101" => CreateJsonResponse(new { full_name = "acme/propr" }),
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
                                            isResolved = true,
                                            path = "src/feature.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501, body = "Please handle null.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "meister-dev" },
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
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "acme",
            "101",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("Fixed", entry.Status);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_AcceptsOwnerRepoRepositoryIdWithoutNumericLookup()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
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
                                            path = "src/feature.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501, body = "Please handle null.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "meister-dev" },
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
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "meister-dev-ai",
            "meister-dev-ai/propr",
            8,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("PRRT_501", entry.ThreadId);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_NullCommentDatabaseIds_StillCarriesTheThreadNodeId()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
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
                                            id = "PRRT_n5",
                                            isResolved = false,
                                            path = "src/feature.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = (int?)null,
                                                        body = "Please handle null.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "meister-dev" },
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
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "meister-dev-ai",
            "meister-dev-ai/propr",
            8,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("PRRT_n5", entry.ThreadId);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_LargeCommentDatabaseIds_StillCarriesTheThreadNodeId()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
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
                                            path = "src/feature.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 3197004556L,
                                                        body = "Please handle null.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "meister-dev" },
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
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "meister-dev-ai",
            "meister-dev-ai/propr",
            8,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        var entry = Assert.Single(result);
        Assert.Equal("PRRT_3197004556", entry.ThreadId);
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_AppInstallation_UsesInstallationTokenForGraphQlLookup()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = GitHubAppTestHelpers.CreateAppInstallationConnectionRepository(clientId, host);
        string? graphQlAuthorization = null;
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/app/installations/789012" => CreateJsonResponse(
                new { account = new { login = "acme-platform" }, app_slug = "propr-review" }),
            "https://api.github.com/app/installations/789012/access_tokens" => CreateJsonResponse(
                new
                {
                    token = "installation-token",
                    expires_at = DateTimeOffset.UtcNow.AddHours(1),
                }),
            "https://api.github.com/graphql" => CaptureGraphQl(request),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "acme",
            "acme/propr",
            42,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("installation-token", graphQlAuthorization);
        return;

        HttpResponseMessage CaptureGraphQl(HttpRequestMessage request)
        {
            graphQlAuthorization = request.Headers.Authorization?.Parameter;
            return CreateJsonResponse(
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
                                            path = "src/feature.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501,
                                                        body = "Please handle null.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "propr-review[bot]" },
                                                    },
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                });
        }
    }

    [Fact]
    public async Task GetReviewerThreadStatusesAsync_OutdatedThread_ReportsUnknownRatherThanChanged()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var connectionRepository = CreateConnectionRepository(clientId, host);
        var httpClientFactory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://api.github.com/user" => CreateJsonResponse(new { login = "meister-dev" }),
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
                                            isResolved = true,
                                            isOutdated = true,
                                            path = "src/changed.ts",
                                            line = 18,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501, body = "Fix this.",
                                                        createdAt = "2026-04-14T08:00:00Z",
                                                        author = new { login = "meister-dev" },
                                                    },
                                                },
                                            },
                                        },
                                        new
                                        {
                                            id = "PRRT_601",
                                            isResolved = true,
                                            isOutdated = false,
                                            path = "src/untouched.ts",
                                            line = 10,
                                            comments = new
                                            {
                                                nodes = new object[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 601, body = "Fix this too.",
                                                        createdAt = "2026-04-14T08:02:00Z",
                                                        author = new { login = "meister-dev" },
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
        var sut = new GitHubReviewThreadStatusProvider(
            new GitHubConnectionVerifier(connectionRepository, httpClientFactory),
            httpClientFactory);

        var result = await sut.GetReviewerThreadStatusesAsync(
            "https://github.com",
            "meister-dev-ai",
            "meister-dev-ai/propr",
            8,
            ThreadOwnershipResolver.None,
            clientId,
            CancellationToken.None);

        Assert.Equal(2, result.Count);

        // An outdated thread is undetermined, not a corroborated code change: isOutdated is too weak a
        // signal to trust a claimed fix as grounded (it fires on rebases/unrelated churn too).
        Assert.Equal(
            ThreadAnchorCodeChange.Unknown,
            result.Single(entry => entry.ThreadId == "PRRT_501").CodeChangedSinceRaised);

        // A thread that is still current genuinely has an unchanged anchor.
        Assert.Equal(
            ThreadAnchorCodeChange.Unchanged,
            result.Single(entry => entry.ThreadId == "PRRT_601").CodeChangedSinceRaised);
    }

    [Theory]
    [InlineData(false, "{\"errors\":[{\"message\":\"Denied\"}]} ")]
    [InlineData(false, "{\"data\":{\"repository\":null}}")]
    [InlineData(
        false,
        "{\"data\":{\"repository\":{\"pullRequest\":{\"reviewThreads\":{\"nodes\":[{\"id\":\"T\",\"comments\":{\"nodes\":[],\"pageInfo\":{\"hasNextPage\":true,\"endCursor\":\"next\"}}}],\"pageInfo\":{\"hasNextPage\":false}}}}}}")]
    [InlineData(true, "{\"errors\":[{\"message\":\"Denied\"}]} ")]
    [InlineData(true, "{\"data\":{\"repository\":null}}")]
    [InlineData(
        true,
        "{\"data\":{\"repository\":{\"pullRequest\":{\"reviewThreads\":{\"nodes\":[{\"id\":\"T\",\"comments\":{\"nodes\":[],\"pageInfo\":{\"hasNextPage\":true,\"endCursor\":\"next\"}}}],\"pageInfo\":{\"hasNextPage\":false}}}}}}")]
    public async Task HistoricalFeedbackRejectsUnavailableOrIncompleteGraphQl(bool threadReader, string graphQl)
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var factory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri == "https://api.github.com/user"
            ? CreateJsonResponse(new { login = "meister-dev" })
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(graphQl) });
        IProviderReviewerThreadStatusFetcher sut =
            new GitHubReviewThreadStatusProvider(new GitHubConnectionVerifier(CreateConnectionRepository(clientId, host), factory), factory);
        if (threadReader)
        {
            IProviderPullRequestFetcher fetcher =
                new GitHubPullRequestFetcher(new GitHubConnectionVerifier(CreateConnectionRepository(clientId, host), factory), factory);
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => fetcher.FetchFeedbackThreadsAsync(
                "https://github.com", "acme", "acme/propr", 42, clientId));
            return;
        }

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => sut.GetFeedbackStatusesAsync(
            "https://github.com", "acme", "acme/propr",
            42, ThreadOwnershipResolver.None, clientId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task AuthoritativeSnapshotRejectsMissingOrInvalidNativeCommentIdentity(long? commentId)
    {
        var client = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var factory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri == "https://api.github.com/user"
            ? CreateJsonResponse(new { login = "bot" })
            : CreateJsonResponse(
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
                                    pageInfo = new { hasNextPage = false }, nodes = new[]
                                    {
                                        new
                                        {
                                            id = "thread", isResolved = false, isOutdated = false, path = "file.cs", line = 1,
                                            comments = new
                                            {
                                                pageInfo = new { hasNextPage = false }, nodes = new[]
                                                {
                                                    new { databaseId = commentId, body = "Concern", author = new { login = "human" } },
                                                }
                                            },
                                        },
                                    },
                                }
                            }
                        }
                    },
                }));
        var sut = new GitHubReviewThreadStatusProvider(new GitHubConnectionVerifier(CreateConnectionRepository(client, host), factory), factory);
        await Assert.ThrowsAsync<CodeInsightIncompleteEnumerationException>(() => sut.ReadSnapshotAsync(
            "https://github.com", "acme", "acme/propr", 42, ThreadOwnershipResolver.None, client));
    }

    [Fact]
    public async Task HistoricalFeedbackDoesNotInferUnchangedCodeFromAMissingOutdatedFlag()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var factory = CreateHttpClientFactory(request => request.RequestUri!.AbsoluteUri == "https://api.github.com/user"
            ? CreateJsonResponse(new { login = "meister-dev" })
            : CreateJsonResponse(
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
                                    pageInfo = new { hasNextPage = false }, nodes = new[]
                                    {
                                        new
                                        {
                                            id = "T", isResolved = true,
                                            comments = new
                                            {
                                                pageInfo = new { hasNextPage = false }, nodes = new[]
                                                {
                                                    new
                                                    {
                                                        databaseId = 501,
                                                        body = "Concern", author = new { login = "meister-dev" },
                                                    },
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                }));
        IProviderReviewerThreadStatusFetcher sut =
            new GitHubReviewThreadStatusProvider(new GitHubConnectionVerifier(CreateConnectionRepository(clientId, host), factory), factory);
        var rows = await sut.GetFeedbackStatusesAsync("https://github.com", "acme", "acme/propr", 42, ThreadOwnershipResolver.None, clientId);
        Assert.Equal(ThreadAnchorCodeChange.Unknown, Assert.Single(rows).CodeChangedSinceRaised);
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
            .Returns(new HttpClient(new StubHttpMessageHandler(request => Task.FromResult(responder(request)))));
        return factory;
    }

    private static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("GitHubProvider").Returns(new HttpClient(new StubHttpMessageHandler(responder)));
        return factory;
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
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
