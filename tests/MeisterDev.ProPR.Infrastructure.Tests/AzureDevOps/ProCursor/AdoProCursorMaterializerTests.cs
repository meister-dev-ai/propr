// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.AzureDevOps.ProCursor;
using MeisterDev.ProPR.ProCursor.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.TeamFoundation.Wiki.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps.ProCursor;

/// <summary>
///     Tests the Azure DevOps-backed ProCursor materializers against a controlled in-memory source state.
/// </summary>
/// <remarks>
///     The materializers write each workspace below the local application data directory of the user, in a
///     directory per source and tracked branch, and leave the directories of the source and the branch in place.
///     Every test uses a source of its own, so disposing the test deletes the directory of each source it
///     created, whether the test passed or failed.
/// </remarks>
public sealed class AdoProCursorMaterializerTests : IDisposable
{
    private static readonly Guid ClientId = Guid.Parse("20000000-0000-0000-0000-000000000001");

    private readonly List<Guid> _sourceIds = [];

    public void Dispose()
    {
        foreach (var sourceId in this._sourceIds)
        {
            DeleteDirectory(SourceWorkspaceRoot(sourceId));
        }
    }

    [Fact]
    public async Task RepositoryMaterializer_MaterializeAsync_WritesScopedTextFiles()
    {
        var source = this.CreateSource(ProCursorSourceKind.Repository, "refs/heads/main", "/src");
        var trackedBranch = source.TrackedBranches.Single();
        var materializer = new TestableRepositoryMaterializer();

        materializer.SetBranchHead("main", "commit-head");
        materializer.SetTree(
            "commit-head",
            "/src/App/Program.cs",
            "/src/Docs/Runbook.md",
            "/src/Images/logo.png",
            "/tests/AppTests.cs");
        materializer.SetContent(
            "commit-head",
            "/src/App/Program.cs",
            "namespace App;\ninternal sealed class Program;\n");
        materializer.SetContent(
            "commit-head",
            "/src/Docs/Runbook.md",
            "# Runbook\nRestart the worker after changing tokens.\n");

        var result = await materializer.MaterializeAsync(source, trackedBranch, null, CancellationToken.None);

        Assert.Equal("commit-head", result.CommitSha);
        Assert.Equal(new[] { "/src/App/Program.cs", "/src/Docs/Runbook.md" }, result.MaterializedPaths);
        Assert.True(File.Exists(Path.Combine(result.RootDirectory, "src", "App", "Program.cs")));
        Assert.True(File.Exists(Path.Combine(result.RootDirectory, "src", "Docs", "Runbook.md")));
        Assert.False(File.Exists(Path.Combine(result.RootDirectory, "tests", "AppTests.cs")));
        Assert.False(File.Exists(Path.Combine(result.RootDirectory, "src", "Images", "logo.png")));
    }

    [Fact]
    public async Task RepositoryMaterializer_MaterializeAsync_UsesRequestedCommitWhenProvided()
    {
        var source = this.CreateSource(ProCursorSourceKind.Repository, "main", null);
        var trackedBranch = source.TrackedBranches.Single();
        var materializer = new TestableRepositoryMaterializer();

        materializer.SetBranchHead("main", "head-commit");
        materializer.SetTree("requested-commit", "/README.md");
        materializer.SetContent("requested-commit", "/README.md", "# Requested\nPinned commit content.\n");

        var result = await materializer.MaterializeAsync(
            source,
            trackedBranch,
            "requested-commit",
            CancellationToken.None);

        Assert.Equal("requested-commit", result.CommitSha);
        Assert.Equal(new[] { "/README.md" }, result.MaterializedPaths);
        Assert.True(File.Exists(Path.Combine(result.RootDirectory, "README.md")));
    }

    [Fact]
    public async Task WikiMaterializer_MaterializeAsync_SkipsBinaryAttachments()
    {
        var source = this.CreateSource(ProCursorSourceKind.AdoWiki, "refs/heads/wikiMain", "/wiki");
        var trackedBranch = source.TrackedBranches.Single();
        var materializer = new TestableWikiMaterializer();

        materializer.SetBranchHead("wikiMain", "wiki-commit");
        materializer.SetTree(
            "wiki-commit",
            "/wiki/Home.md",
            "/wiki/Operations/Token-Caching.md",
            "/wiki/.attachments/diagram.png",
            "/docs/Other.md");
        materializer.SetContent("wiki-commit", "/wiki/Home.md", "# Home\nWelcome to the wiki.\n");
        materializer.SetContent(
            "wiki-commit",
            "/wiki/Operations/Token-Caching.md",
            "# Token caching\nReuse the active token until it expires.\n");

        var result = await materializer.MaterializeAsync(source, trackedBranch, null, CancellationToken.None);

        Assert.Equal("wiki-commit", result.CommitSha);
        Assert.Equal(new[] { "/wiki/Home.md", "/wiki/Operations/Token-Caching.md" }, result.MaterializedPaths);
        Assert.True(File.Exists(Path.Combine(result.RootDirectory, "wiki", "Home.md")));
        Assert.True(File.Exists(Path.Combine(result.RootDirectory, "wiki", "Operations", "Token-Caching.md")));
        Assert.False(File.Exists(Path.Combine(result.RootDirectory, "wiki", ".attachments", "diagram.png")));
        Assert.False(File.Exists(Path.Combine(result.RootDirectory, "docs", "Other.md")));
    }

    [Fact]
    public async Task WikiMaterializer_ResolveRepositoryIdAsync_UsesCanonicalWikiIdentifier()
    {
        var source = this.CreateSource(ProCursorSourceKind.AdoWiki, "refs/heads/wikiMain", "/wiki");
        var wikiId = Guid.Parse("30000000-0000-0000-0000-000000000071");
        var repositoryId = Guid.Parse("30000000-0000-0000-0000-000000000072");

        source.UpdateDefinition(
            source.DisplayName,
            source.ProviderScopePath,
            source.ProviderProjectKey,
            "legacy-repository-id",
            source.DefaultBranch,
            source.RootPath,
            source.IsEnabled,
            source.SymbolMode,
            source.OrganizationScopeId,
            "azureDevOps",
            wikiId.ToString(),
            "Engineering Wiki");

        var materializer = new TestableWikiMaterializer();
        materializer.SetWikiRepository(wikiId, repositoryId);

        var resolvedRepositoryId = await materializer.ResolveRepositoryIdPublicAsync(source, CancellationToken.None);

        Assert.Equal(repositoryId.ToString(), resolvedRepositoryId);
    }

    [Fact]
    public async Task WikiMaterializer_ResolveRepositoryIdAsync_UsesLegacyDisplayNameWhenCanonicalMetadataIsMissing()
    {
        var source = this.CreateSource(ProCursorSourceKind.AdoWiki, "refs/heads/wikiMain", "/wiki");
        var repositoryId = Guid.Parse("30000000-0000-0000-0000-000000000073");

        source.UpdateDefinition(
            "Meister DEV Wiki",
            source.ProviderScopePath,
            source.ProviderProjectKey,
            "2",
            source.DefaultBranch,
            source.RootPath,
            source.IsEnabled,
            source.SymbolMode,
            source.OrganizationScopeId);

        var materializer = new TestableWikiMaterializer();
        materializer.SetWikiRepository(
            Guid.Parse("30000000-0000-0000-0000-000000000074"),
            repositoryId,
            "Meister DEV Wiki");

        var resolvedRepositoryId = await materializer.ResolveRepositoryIdPublicAsync(source, CancellationToken.None);

        Assert.Equal(repositoryId.ToString(), resolvedRepositoryId);
    }

    [Fact]
    public async Task RepositoryMaterializer_MaterializeAsync_RemovesStaleTrackedBranchWorkspaceDirectories()
    {
        var source = this.CreateSource(ProCursorSourceKind.Repository, "main", null);
        var trackedBranch = source.TrackedBranches.Single();
        var materializer = new TestableRepositoryMaterializer(
            Microsoft.Extensions.Options.Options.Create(new ProCursorOptions { TempWorkspaceRetentionMinutes = 1 }));

        materializer.SetBranchHead("main", "commit-head");
        materializer.SetTree("commit-head", "/README.md");
        materializer.SetContent("commit-head", "/README.md", "# Readme\n");

        var trackedBranchWorkspaceRoot = Path.Combine(SourceWorkspaceRoot(source.Id), trackedBranch.Id.ToString("N"));
        var staleWorkspace = Path.Combine(trackedBranchWorkspaceRoot, "stale-workspace");
        var freshWorkspace = Path.Combine(trackedBranchWorkspaceRoot, "fresh-workspace");
        Directory.CreateDirectory(staleWorkspace);
        Directory.CreateDirectory(freshWorkspace);
        Directory.SetLastWriteTimeUtc(staleWorkspace, DateTime.UtcNow.AddMinutes(-10));

        _ = await materializer.MaterializeAsync(source, trackedBranch, null, CancellationToken.None);

        Assert.False(Directory.Exists(staleWorkspace));
        Assert.True(Directory.Exists(freshWorkspace));
    }

    private ProCursorKnowledgeSource CreateSource(
        ProCursorSourceKind sourceKind,
        string branchName,
        string? rootPath)
    {
        var source = new ProCursorKnowledgeSource(
            Guid.NewGuid(),
            ClientId,
            sourceKind == ProCursorSourceKind.Repository ? "Repository" : "Wiki",
            sourceKind,
            "https://dev.azure.com/test-org",
            "test-project",
            sourceKind == ProCursorSourceKind.Repository ? "repo-id" : "wiki-id",
            branchName,
            rootPath,
            true,
            "auto");

        source.AddTrackedBranch(Guid.NewGuid(), branchName, ProCursorRefreshTriggerMode.Manual, true);
        this._sourceIds.Add(source.Id);
        return source;
    }

    private static string SourceWorkspaceRoot(Guid sourceId)
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "meisterpropr-procursor",
            sourceId.ToString("N"));
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }
    }

    private static string NormalizePath(string value)
    {
        var normalized = value.Replace('\\', '/').Trim();
        return normalized.StartsWith('/') ? normalized : $"/{normalized}";
    }

    private sealed class TestableRepositoryMaterializer : AdoRepositoryMaterializer
    {
        private readonly Dictionary<string, string> _branchHeads = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string CommitSha, string Path), string?> _contents = new();
        private readonly Dictionary<string, IReadOnlyList<string>> _trees = new(StringComparer.OrdinalIgnoreCase);

        public TestableRepositoryMaterializer(IOptions<ProCursorOptions>? options = null)
            : base(
                Substitute.For<IProCursorScmBroker>(),
                options ?? Microsoft.Extensions.Options.Options.Create(new ProCursorOptions()),
                NullLogger<AdoRepositoryMaterializer>.Instance)
        {
        }

        public void SetBranchHead(string branchName, string commitSha)
        {
            this._branchHeads[NormalizePath(branchName)] = commitSha;
        }

        public void SetTree(string commitSha, params string[] paths)
        {
            this._trees[commitSha] = paths.Select(NormalizePath).ToList().AsReadOnly();
        }

        public void SetContent(string commitSha, string path, string? content)
        {
            this._contents[(commitSha, NormalizePath(path))] = content;
        }

        protected internal override Task<string> ResolveCommitShaAsync(
            ProCursorKnowledgeSource source,
            ProCursorTrackedBranch trackedBranch,
            string? requestedCommitSha,
            CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(requestedCommitSha))
            {
                return Task.FromResult(requestedCommitSha.Trim());
            }

            var branchKey = NormalizePath(trackedBranch.BranchName.Replace("refs/heads/", string.Empty, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(this._branchHeads[branchKey]);
        }

        protected internal override Task<IReadOnlyList<string>> ListPathsAsync(
            ProCursorKnowledgeSource source,
            string commitSha,
            CancellationToken ct)
        {
            return Task.FromResult(
                this._trees.TryGetValue(commitSha, out var paths)
                    ? paths
                    : (IReadOnlyList<string>)[]);
        }

        protected internal override Task<string?> GetFileContentAsync(
            ProCursorKnowledgeSource source,
            string commitSha,
            string path,
            CancellationToken ct)
        {
            this._contents.TryGetValue((commitSha, NormalizePath(path)), out var content);
            return Task.FromResult(content);
        }
    }

    private sealed class TestableWikiMaterializer : AdoWikiMaterializer
    {
        private readonly Dictionary<string, string> _branchHeads = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string CommitSha, string Path), string?> _contents = new();
        private readonly Dictionary<string, IReadOnlyList<string>> _trees = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, WikiV2> _wikisById = [];

        public TestableWikiMaterializer(IOptions<ProCursorOptions>? options = null)
            : base(
                Substitute.For<IProCursorScmBroker>(),
                options ?? Microsoft.Extensions.Options.Options.Create(new ProCursorOptions()),
                NullLogger<AdoWikiMaterializer>.Instance)
        {
        }

        public void SetBranchHead(string branchName, string commitSha)
        {
            this._branchHeads[NormalizePath(branchName)] = commitSha;
        }

        public void SetTree(string commitSha, params string[] paths)
        {
            this._trees[commitSha] = paths.Select(NormalizePath).ToList().AsReadOnly();
        }

        public void SetContent(string commitSha, string path, string? content)
        {
            this._contents[(commitSha, NormalizePath(path))] = content;
        }

        public void SetWikiRepository(Guid wikiId, Guid repositoryId, string? wikiName = null)
        {
            this._wikisById[wikiId] = new WikiV2
            {
                Id = wikiId,
                Name = wikiName,
                RepositoryId = repositoryId,
            };
        }

        public Task<string> ResolveRepositoryIdPublicAsync(ProCursorKnowledgeSource source, CancellationToken ct)
        {
            return this.ResolveRepositoryIdAsync(source, ct);
        }

        protected internal override Task<string> ResolveCommitShaAsync(
            ProCursorKnowledgeSource source,
            ProCursorTrackedBranch trackedBranch,
            string? requestedCommitSha,
            CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(requestedCommitSha))
            {
                return Task.FromResult(requestedCommitSha.Trim());
            }

            var branchKey = NormalizePath(trackedBranch.BranchName.Replace("refs/heads/", string.Empty, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(this._branchHeads[branchKey]);
        }

        protected internal override Task<IReadOnlyList<string>> ListPathsAsync(
            ProCursorKnowledgeSource source,
            string commitSha,
            CancellationToken ct)
        {
            return Task.FromResult(
                this._trees.TryGetValue(commitSha, out var paths)
                    ? paths
                    : (IReadOnlyList<string>)[]);
        }

        protected internal override Task<string?> GetFileContentAsync(
            ProCursorKnowledgeSource source,
            string commitSha,
            string path,
            CancellationToken ct)
        {
            this._contents.TryGetValue((commitSha, NormalizePath(path)), out var content);
            return Task.FromResult(content);
        }

        protected internal override Task<string> ResolveRepositoryIdAsync(
            ProCursorKnowledgeSource source,
            CancellationToken ct)
        {
            var canonicalWikiId = !string.IsNullOrWhiteSpace(source.CanonicalSourceValue)
                ? source.CanonicalSourceValue.Trim()
                : source.RepositoryId;

            var wiki = this._wikisById.Values.FirstOrDefault(candidate =>
                           string.Equals(candidate.Id.ToString(), canonicalWikiId, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(candidate.RepositoryId.ToString(), canonicalWikiId, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(candidate.Name, canonicalWikiId, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(candidate.Name, source.DisplayName, StringComparison.OrdinalIgnoreCase)
                           || (!string.IsNullOrWhiteSpace(source.SourceDisplayName)
                               && string.Equals(candidate.Name, source.SourceDisplayName, StringComparison.OrdinalIgnoreCase)))
                       ?? throw new InvalidOperationException($"Unable to resolve the backing repository for wiki source {source.Id}.");

            return Task.FromResult(wiki.RepositoryId.ToString());
        }
    }
}
