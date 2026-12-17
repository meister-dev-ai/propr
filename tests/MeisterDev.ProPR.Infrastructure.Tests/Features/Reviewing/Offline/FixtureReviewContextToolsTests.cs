// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Offline;

public sealed class FixtureReviewContextToolsTests
{
    [Fact]
    public async Task FixtureReviewContextTools_ExposeChangedFilesTreeAndFileContentFromFixture()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "test-review-eval-jwt-secret-32!",
                })
            .Build();

        services.AddLogging();
        services.AddReviewEvalHarness(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var fixture = CreateFixture();
        var accessor = scope.ServiceProvider.GetRequiredService<IReviewEvaluationFixtureAccessor>();
        accessor.Fixture = fixture;

        var toolsFactory = scope.ServiceProvider.GetRequiredService<IReviewContextToolsFactory>();
        var tools = toolsFactory.Create(
            new ReviewContextToolsRequest(
                fixture.PullRequestSnapshot.CodeReview,
                fixture.PullRequestSnapshot.SourceBranch,
                1,
                null));

        var changedFiles = await tools.GetChangedFilesAsync(CancellationToken.None);
        var fileTree = await tools.GetFileTreeAsync("feature/offline-review", CancellationToken.None);
        var fileContent = await tools.GetFileContentAsync(
            "src/Example.cs",
            "feature/offline-review",
            1,
            4,
            CancellationToken.None);

        var changedFile = Assert.Single(changedFiles);
        Assert.Equal("src/Example.cs", changedFile.Path);
        Assert.Equal(ChangeType.Add, changedFile.ChangeType);
        Assert.Contains(".meister-propr/exclude", fileTree);
        Assert.Contains(".meister-propr/instructions-csharp.md", fileTree);
        Assert.Contains("public class Example", fileContent);
        Assert.Contains("public string Greet", fileContent);
    }

    [Fact]
    public async Task FixtureReviewContextTools_WhenScenarioOverlayIsActive_UsesOverlayFiles()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "test-review-eval-jwt-secret-32!",
                })
            .Build();

        services.AddLogging();
        services.AddReviewEvalHarness(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var fixture = CreateFixture() with
        {
            Scenarios =
            [
                new FixtureScenario(
                    "instructions-good",
                    RepositoryOverlay: new FixtureRepositoryOverlay(
                    [
                        new RepositoryFileEntry(
                            ".meister-propr/instructions-csharp.md",
                            "Prefer behavioral regressions over style nits. Sitemap coverage must include article routes."),
                    ])),
            ],
        };
        var accessor = scope.ServiceProvider.GetRequiredService<IReviewEvaluationFixtureAccessor>();
        accessor.Fixture = fixture.WithScenario("instructions-good");
        accessor.ScenarioId = "instructions-good";

        var toolsFactory = scope.ServiceProvider.GetRequiredService<IReviewContextToolsFactory>();
        var tools = toolsFactory.Create(
            new ReviewContextToolsRequest(
                fixture.PullRequestSnapshot.CodeReview,
                fixture.PullRequestSnapshot.SourceBranch,
                1,
                null));

        var fileContent = await tools.GetFileContentAsync(
            ".meister-propr/instructions-csharp.md",
            "feature/offline-review",
            1,
            20,
            CancellationToken.None);

        Assert.Contains("Sitemap coverage must include article routes", fileContent);
    }

    [Fact]
    public async Task FixtureReviewContextTools_SearchTools_CanSearchSourceAndTargetScopes()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "test-review-eval-jwt-secret-32!",
                })
            .Build();

        services.AddLogging();
        services.AddReviewEvalHarness(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var fixture = CreateFixture() with
        {
            RepositorySnapshot = CreateFixture().RepositorySnapshot with
            {
                Files =
                [
                    new RepositoryFileEntry(
                        "src/Example.cs",
                        "public class Example\n{\n    public string Greet(string name)\n    {\n        return BuildGreeting(name);\n    }\n\n    private static string BuildGreeting(string name) => $\"Hello, {name}!\";\n}"),
                    new RepositoryFileEntry("src/Shared.cs", "public static class Shared\n{\n    public const string GreetingPrefix = \"Hello\";\n}"),
                ],
                TargetFiles =
                [
                    new RepositoryFileEntry(
                        "src/Example.cs",
                        "public class Example\n{\n    public string Greet(string name)\n    {\n        return Shared.GreetingPrefix + name;\n    }\n}"),
                    new RepositoryFileEntry("src/Shared.cs", "public static class Shared\n{\n    public const string GreetingPrefix = \"Hi \";\n}"),
                ],
            },
            PullRequestSnapshot = CreateFixture().PullRequestSnapshot with
            {
                ChangedFiles =
                [
                    new FixtureChangedFile(
                        "src/Example.cs",
                        ChangeType.Edit,
                        "@@ -1,6 +1,8 @@",
                        "public class Example\n{\n    public string Greet(string name)\n    {\n        return BuildGreeting(name);\n    }\n\n    private static string BuildGreeting(string name) => $\"Hello, {name}!\";\n}"),
                ],
            },
        };

        var accessor = scope.ServiceProvider.GetRequiredService<IReviewEvaluationFixtureAccessor>();
        accessor.Fixture = fixture;

        var toolsFactory = scope.ServiceProvider.GetRequiredService<IReviewContextToolsFactory>();
        var tools = toolsFactory.Create(
            new ReviewContextToolsRequest(
                fixture.PullRequestSnapshot.CodeReview,
                fixture.PullRequestSnapshot.SourceBranch,
                1,
                null,
                TargetBranch: fixture.PullRequestSnapshot.TargetBranch,
                ChangedPathSnapshots: fixture.PullRequestSnapshot.ChangedFiles
                    .Select(ChangedPathSnapshot.FromFixtureChangedFile)
                    .ToList()
                    .AsReadOnly()));

        var sourceRepo = await tools.SearchSourceRepoAsync("BuildGreeting", "**/*.cs", CancellationToken.None);
        var sourceChanged = await tools.SearchSourceChangedFilesAsync("BuildGreeting", "**/*.cs", CancellationToken.None);
        var targetRepo = await tools.SearchTargetRepoAsync("GreetingPrefix", "**/*.cs", CancellationToken.None);
        var targetChanged = await tools.SearchTargetChangedFilesAsync("GreetingPrefix", "**/*.cs", CancellationToken.None);

        Assert.Equal(RepositorySearchStatuses.Success, sourceRepo.Status);
        Assert.Contains(sourceRepo.Matches, match => match.FilePath == "src/Example.cs");
        Assert.Equal(RepositorySearchStatuses.Success, sourceChanged.Status);
        Assert.All(sourceChanged.Matches, match => Assert.Equal("src/Example.cs", match.FilePath));
        Assert.Equal(RepositorySearchStatuses.Success, targetRepo.Status);
        Assert.Contains(targetRepo.Matches, match => match.FilePath == "src/Example.cs");
        Assert.Equal(RepositorySearchStatuses.Success, targetChanged.Status);
        Assert.All(targetChanged.Matches, match => Assert.Equal("src/Example.cs", match.FilePath));
    }

    [Fact]
    public async Task FixtureReviewContextTools_DiscoveryTools_MatchLiveProviderShapes()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "test-review-eval-jwt-secret-32!",
                })
            .Build();

        services.AddLogging();
        services.AddReviewEvalHarness(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var fixture = CreateFixture() with
        {
            RepositorySnapshot = CreateFixture().RepositorySnapshot with
            {
                Files =
                [
                    new RepositoryFileEntry("src/Example.cs", "public class Example { public string Greet() => BuildGreeting(); }"),
                    new RepositoryFileEntry("src/App/App.csproj", "<Project />"),
                    new RepositoryFileEntry("tests/ExampleTests.cs", "public class ExampleTests"),
                    new RepositoryFileEntry("docs/architecture.md", "Architecture"),
                ],
            },
        };
        var accessor = scope.ServiceProvider.GetRequiredService<IReviewEvaluationFixtureAccessor>();
        accessor.Fixture = fixture;

        var toolsFactory = scope.ServiceProvider.GetRequiredService<IReviewContextToolsFactory>();
        var tools = toolsFactory.Create(
            new ReviewContextToolsRequest(
                fixture.PullRequestSnapshot.CodeReview,
                fixture.PullRequestSnapshot.SourceBranch,
                1,
                null,
                TargetBranch: fixture.PullRequestSnapshot.TargetBranch,
                ChangedPathSnapshots: fixture.PullRequestSnapshot.ChangedFiles
                    .Select(ChangedPathSnapshot.FromFixtureChangedFile)
                    .ToList()
                    .AsReadOnly()));

        var codeSearch = await tools.SearchCodeAsync(
            new CodeSearchRequest(
                "BuildGreeting",
                CodeSearchModes.ExactIdentifier,
                RepositorySearchBranchSides.Source,
                RepositorySearchPathScopes.Repository,
                new CodeSearchFilterSet("csharp")),
            CancellationToken.None);
        var pathSearch = await tools.SearchPathsAsync(
            new PathSearchRequest(
                "Example",
                PathSearchModes.Contains,
                RepositorySearchBranchSides.Source,
                RepositorySearchPathScopes.Repository,
                new CodeSearchFilterSet("csharp", ExcludeTests: true)),
            CancellationToken.None);
        var overview = await tools.GetRepositoryOverviewAsync(RepositorySearchBranchSides.Source, CancellationToken.None);
        var neighborhood = await tools.GetFileNeighborhoodAsync("src/Example.cs", RepositorySearchBranchSides.Source, CancellationToken.None);

        Assert.Equal(RepositorySearchStatuses.Partial, codeSearch.Status);
        Assert.Contains(codeSearch.Matches, match => match.FilePath == "src/Example.cs");
        Assert.Equal(RepositorySearchStatuses.Partial, pathSearch.Status);
        Assert.Contains(pathSearch.Paths, match => match.FilePath == "src/Example.cs");
        Assert.Equal(RepositorySearchStatuses.Success, overview.Status);
        Assert.Contains("src/App/App.csproj", overview.Projects.Paths);
        Assert.Equal(RepositorySearchStatuses.Success, neighborhood.Status);
        Assert.Equal("src/App/App.csproj", neighborhood.OwningProjectOrModule);
    }

    [Fact]
    public async Task FixtureReviewContextTools_ParallelDiscoveryCalls_UseThreadSafeCaches()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "test-review-eval-jwt-secret-32!",
                })
            .Build();

        services.AddLogging();
        services.AddReviewEvalHarness(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var fixture = CreateFixture();
        var accessor = scope.ServiceProvider.GetRequiredService<IReviewEvaluationFixtureAccessor>();
        accessor.Fixture = fixture;

        var toolsFactory = scope.ServiceProvider.GetRequiredService<IReviewContextToolsFactory>();
        var tools = toolsFactory.Create(
            new ReviewContextToolsRequest(
                fixture.PullRequestSnapshot.CodeReview,
                fixture.PullRequestSnapshot.SourceBranch,
                1,
                null,
                TargetBranch: fixture.PullRequestSnapshot.TargetBranch,
                ChangedPathSnapshots: fixture.PullRequestSnapshot.ChangedFiles
                    .Select(ChangedPathSnapshot.FromFixtureChangedFile)
                    .ToList()
                    .AsReadOnly()));

        var overviewTasks = Enumerable.Range(0, 8)
            .Select(_ => tools.GetRepositoryOverviewAsync(RepositorySearchBranchSides.Source, CancellationToken.None));
        var neighborhoodTasks = Enumerable.Range(0, 8)
            .Select(_ => tools.GetFileNeighborhoodAsync("src/Example.cs", RepositorySearchBranchSides.Source, CancellationToken.None));

        var overviews = await Task.WhenAll(overviewTasks);
        var neighborhoods = await Task.WhenAll(neighborhoodTasks);

        Assert.All(overviews, overview => Assert.Equal(RepositorySearchStatuses.Success, overview.Status));
        Assert.All(neighborhoods, neighborhood => Assert.Equal(RepositorySearchStatuses.Success, neighborhood.Status));
    }

    [Fact]
    public void AddReviewEvalHarness_RegistersSharedDispatcherSeamForOfflineExecution()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "test-review-eval-jwt-secret-32!",
                })
            .Build();

        services.AddLogging();
        services.AddReviewEvalHarness(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IFileByFileReviewOrchestrator>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IReviewPipelineProfileProvider>());
    }

    private static ReviewEvaluationFixture CreateFixture()
    {
        return new ReviewEvaluationFixture(
            "fixture-sample",
            "1.0",
            new FixtureProvenance("synthetic"),
            new RepositorySnapshot(
                "feature/offline-review",
                "main",
                [
                    new RepositoryFileEntry(
                        "src/Example.cs",
                        "public class Example\n{\n    public string Greet(string name)\n    {\n        return \"Hello, \" + name + \"!\";\n    }\n}"),
                    new RepositoryFileEntry(
                        ".meister-propr/instructions-csharp.md",
                        "\"\"\"\ndescription: Review C# changes\nwhen-to-use: Apply when C# files are changed\n\"\"\"\nPrefer explicit string formatting when a change introduces user-facing text."),
                    new RepositoryFileEntry(
                        ".meister-propr/exclude",
                        "# Ignore generated files\ngenerated/**"),
                ],
                "sample-repository"),
            new PullRequestSnapshot(
                new CodeReviewRef(
                    new RepositoryRef(
                        new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com/example"),
                        "sample-repository",
                        "sample-project",
                        "sample-project"),
                    CodeReviewPlatformKind.PullRequest,
                    "42",
                    42),
                new ReviewRevision("head-sha", "base-sha", null, null, null),
                "Sample review",
                "Offline review fixture",
                "feature/offline-review",
                "main",
                [
                    new FixtureChangedFile(
                        "src/Example.cs",
                        ChangeType.Add,
                        "+++ b/src/Example.cs\n@@ -0,0 +1,7 @@\n+public class Example\n+{\n+    public string Greet(string name)\n+    {\n+        return \"Hello, \" + name + \"!\";\n+    }\n+}",
                        "public class Example\n{\n    public string Greet(string name)\n    {\n        return \"Hello, \" + name + \"!\";\n    }\n}"),
                ]),
            ProRVPrefilterExpectations: new FixtureProRVPrefilterExpectations([]));
    }
}
