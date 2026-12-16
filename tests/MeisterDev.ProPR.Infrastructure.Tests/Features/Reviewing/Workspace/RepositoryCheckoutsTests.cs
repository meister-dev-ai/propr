// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Egress;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Egress;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MeisterDev.ProPR.Application.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Workspace;

/// <summary>
///     The checkouts that the chat reads, against a real git repository: which commit a branch, the default branch and a
///     pull request resolve to, that readers share a checkout, when the sweep removes it, and which files the chat reads.
/// </summary>
[Collection("GitCommandLine")]
public sealed class RepositoryCheckoutsTests : IAsyncLifetime
{
    private const int PullRequest = 7;
    private static readonly Guid ClientId = Guid.NewGuid();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "repository-checkouts-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly IClientRegistry _clients = Substitute.For<IClientRegistry>();
    private readonly IHostApplicationLifetime _lifetime = Substitute.For<IHostApplicationLifetime>();
    private ReviewWorkspaceCleanupService _cleanup = null!;
    private GitReviewRepositoryWorkspaceManager _manager = null!;
    private string _originPath = null!;
    private string _mainSha = null!;
    private string _featureSha = null!;
    private int? _maxRepositoryMegabytes;
    private int? _maxFileSizeBytes;
    private bool _pullRequestReferences = true;

    private string CheckoutsRoot => Path.Combine(this._root, "checkouts");

    private string MirrorsRoot => Path.Combine(this._root, "mirrors");

    public async Task InitializeAsync()
    {
        this._originPath = Path.Combine(this._root, "origin");
        Directory.CreateDirectory(this._originPath);
        await GitAsync(this._originPath, "init", "--initial-branch=main");
        await GitAsync(this._originPath, "config", "user.email", "tests@example.invalid");
        await GitAsync(this._originPath, "config", "user.name", "Tests");
        await GitAsync(this._originPath, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(this._originPath, "README.md"), "# Shop\nmain\n");
        this._mainSha = await this.CommitAsync("main");
        await GitAsync(this._originPath, "checkout", "-b", "feature/codes");
        Directory.CreateDirectory(Path.Combine(this._originPath, "src"));
        await File.WriteAllTextAsync(Path.Combine(this._originPath, "src", "cart.ts"), "export class Cart {}\nconst total = 1\n");
        this._featureSha = await this.CommitAsync("feature");
        await GitAsync(this._originPath, "update-ref", $"refs/pull/{PullRequest}/head", this._featureSha);
        await GitAsync(this._originPath, "update-ref", "refs/heads/other/refs/heads/hidden", this._featureSha);
        await GitAsync(this._originPath, "checkout", "main");

        var options = Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions { RootPath = this._root });
        var remotes = Substitute.For<IReviewWorkspaceRemoteResolver>();
        remotes.ResolveAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => this.RemoteOf(call.Arg<ReviewRepositoryWorkspaceRequest>()));
        this._cleanup = new ReviewWorkspaceCleanupService(options, NullLogger<ReviewWorkspaceCleanupService>.Instance);
        this._manager = new GitReviewRepositoryWorkspaceManager(
            options,
            remotes,
            new GitCommandRunner(NullLogger<GitCommandRunner>.Instance),
            this._cleanup,
            new ReviewWorkspacePreparationThrottle(options),
            new OutboundHostGuard(EgressUrlPolicy.Locked, Substitute.For<IOutboundHostResolver>()),
            NullLogger<GitReviewRepositoryWorkspaceManager>.Instance);
        this._clients.GetReviewSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(_ => ClientReviewSettings.Default with
            {
                Admission = ReviewAdmissionPolicy.None with { MaxRepositoryMegabytes = this._maxRepositoryMegabytes },
                Limits = new TenantReviewLimits(this._maxFileSizeBytes, null),
            });
    }

    public Task DisposeAsync()
    {
        try
        {
            Directory.Delete(this._root, true);
        }
        catch (IOException)
        {
            // A directory that stays in the temporary directory does not affect a later test.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task WithoutABranchTheDefaultBranchIsRead()
    {
        using var files = await this.OpenedAsync(null);

        Assert.Equal((this._mainSha, "main"), (files.CommitSha, files.Branch));
        Assert.Equal(["README.md"], await files.ListAsync());
        Assert.Equal("# Shop\nmain\n", (await files.ReadAsync("README.md"))!.Content);
    }

    [Theory]
    [InlineData("feature/codes")]
    [InlineData("refs/heads/feature/codes")]
    public async Task ABranchIsReadAtItsHead(string branch)
    {
        using var files = await this.OpenedAsync(branch);

        Assert.Equal((this._featureSha, "feature/codes"), (files.CommitSha, files.Branch));
        Assert.Equal(["README.md", "src/cart.ts"], await files.ListAsync());
    }

    // Azure DevOps publishes no reference for a pull request, so the source branch stands for its head.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "feature/codes")]
    public async Task APullRequestIsReadAtItsHead(bool references, string? expectedBranch)
    {
        this._pullRequestReferences = references;

        using var files = await this.OpenedAsync(null, PullRequest, "feature/codes");

        Assert.Equal((this._featureSha, expectedBranch), (files.CommitSha, files.Branch));
    }

    // The target repository of a pull request from a fork can hold another branch with the name of the source branch.
    [Fact]
    public async Task ABranchAtAnotherCommitDoesNotStandForTheHeadOfAPullRequest()
    {
        this._pullRequestReferences = false;
        var reader = this.CreateReader(this._manager, new ChatRepositoryPreparations(this._lifetime));
        var request = this.ChatRequest(null, PullRequest, "feature/codes");

        var fork = await reader.OpenAsync(request with { PullRequestHead = this._mainSha });
        using var own = (await reader.OpenAsync(request with { PullRequestHead = this._featureSha })).Files;

        Assert.Equal((null, ChatRepositoryFailure.ReferenceNotFound), (fork.Files, fork.Failure));
        Assert.Equal(this._featureSha, own!.CommitSha);
    }

    // ls-remote reads its argument as a pattern that can match the end of a name. A wildcard, or the end of the branch
    // other/refs/heads/hidden, must not open a branch that the model did not name.
    [Theory]
    [InlineData("missing")]
    [InlineData("feature/*")]
    [InlineData("*")]
    [InlineData("codes")]
    [InlineData("hidden")]
    [InlineData("--upload-pack=touch injected")]
    [InlineData("main..feature/codes")]
    public async Task ANameThatIsNoBranchOpensNothing(string branch)
    {
        var opening = await this.OpenAsync(branch);

        Assert.Equal((null, ChatRepositoryFailure.ReferenceNotFound), (opening.Files, opening.Failure));
        Assert.False(Directory.Exists(this.CheckoutsRoot));
    }

    [Fact]
    public async Task ReadersOfOneCommitShareACheckoutAndAPushOpensANewOne()
    {
        using var first = await this.OpenedAsync("main");
        using var second = await this.OpenedAsync(null);
        Assert.Single(Directory.GetDirectories(this.CheckoutsRoot));

        await File.WriteAllTextAsync(Path.Combine(this._originPath, "README.md"), "# Shop\npushed\n");
        await this.CommitAsync("push");
        using var third = await this.OpenedAsync("main");

        Assert.Equal(2, Directory.GetDirectories(this.CheckoutsRoot).Length);
        Assert.Equal("# Shop\nmain\n", (await first.ReadAsync("README.md"))!.Content);
        Assert.Equal("# Shop\npushed\n", (await third.ReadAsync("README.md"))!.Content);
    }

    // The sweep keeps a checkout that a turn reads and a checkout that was read within the retention period.
    [Fact]
    public async Task TheSweepRemovesACheckoutAfterItsIdleTime()
    {
        var files = await this.OpenedAsync("main");
        var checkout = Assert.Single(Directory.GetDirectories(this.CheckoutsRoot));
        Directory.SetLastWriteTimeUtc(checkout, DateTime.UtcNow.AddMinutes(-61));
        await this._cleanup.RunCleanupAsync(CancellationToken.None);
        Assert.True(Directory.Exists(checkout));

        files.Dispose();
        await this._cleanup.RunCleanupAsync(CancellationToken.None);
        Assert.True(Directory.Exists(checkout));

        Directory.SetLastWriteTimeUtc(checkout, DateTime.UtcNow.AddMinutes(-61));
        await this._cleanup.RunCleanupAsync(CancellationToken.None);
        Assert.False(Directory.Exists(checkout));

        using var again = await this.OpenedAsync("main");
        Assert.Equal(["README.md"], await again.ListAsync());
    }

    // The file list comes from the mirror, which the sweep can remove while a checkout is idle and which a review can create
    // again without the commit. A process that stopped during the copy leaves a checkout without its mark.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AnIncompleteCheckoutIsWrittenAgain(bool mirrorIsLost, bool mirrorIsCreatedAgain)
    {
        (await this.OpenedAsync("main")).Dispose();
        var checkout = Assert.Single(Directory.GetDirectories(this.CheckoutsRoot));
        if (mirrorIsLost)
        {
            var mirror = Assert.Single(Directory.GetDirectories(this.MirrorsRoot));
            Directory.Delete(mirror, true);
            if (mirrorIsCreatedAgain)
            {
                await GitAsync(this._root, "init", "--bare", mirror);
            }
        }
        else
        {
            File.Delete(Path.Combine(checkout, "complete"));
            File.Delete(Path.Combine(checkout, "source", "README.md"));
        }

        using var files = await this.OpenedAsync("main");

        Assert.Equal(["README.md"], await files.ListAsync());
        Assert.Equal("# Shop\nmain\n", (await files.ReadAsync("README.md"))!.Content);
    }

    // Somebody replaces the history of main, so only the checkout still uses the old commit. A repack of the mirror keeps the
    // commit for the checkout, also after the mirror was lost and created again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACheckoutStaysReadableWhenTheMirrorIsRepacked(bool mirrorIsCreatedAgain)
    {
        var target = (await this._manager.ResolveAsync(this.RequestOf("main"), CancellationToken.None)).Target!;
        Assert.Null(await this._manager.PrepareAsync(target, CancellationToken.None));
        if (mirrorIsCreatedAgain)
        {
            Directory.Delete(Assert.Single(Directory.GetDirectories(this.MirrorsRoot)), true);
            (await this.OpenedAsync("feature/codes")).Dispose();
            Assert.Null(await this._manager.PrepareAsync(target, CancellationToken.None));
        }

        await GitAsync(this._originPath, "branch", "-D", "feature/codes");
        await GitAsync(this._originPath, "commit", "--amend", "-m", "replaced");
        (await this.OpenedAsync("main")).Dispose();
        var mirror = Assert.Single(Directory.GetDirectories(this.MirrorsRoot));
        foreach (var branch in (await GitAsync(mirror, "for-each-ref", "--format=%(refname)")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            await GitAsync(mirror, "update-ref", "-d", branch.Trim());
        }

        await GitAsync(mirror, "repack", "-adq");

        using var checkout = await this._manager.TryOpenAsync(target, CancellationToken.None);
        Assert.Equal(["README.md"], await checkout!.ListFilesAsync(CancellationToken.None));
    }

    // Somebody replaces the history of main after ProPR resolved the branch and before it fetches.
    [Fact]
    public async Task AReplacedCommitIsResolvedOnceMore()
    {
        var checkouts = Substitute.For<IRepositoryCheckouts>();
        var resolved = 0;
        checkouts.ResolveAsync(Arg.Any<RepositoryCheckoutRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var answer = await this._manager.ResolveAsync(call.Arg<RepositoryCheckoutRequest>(), CancellationToken.None);
            if (++resolved == 1)
            {
                await GitAsync(this._originPath, "commit", "--amend", "-m", "replaced");
            }

            return answer;
        });
        checkouts.TryOpenAsync(Arg.Any<RepositoryCheckoutTarget>(), Arg.Any<CancellationToken>())
            .Returns(call => this._manager.TryOpenAsync(call.Arg<RepositoryCheckoutTarget>(), CancellationToken.None));
        checkouts.PrepareAsync(Arg.Any<RepositoryCheckoutTarget>(), Arg.Any<CancellationToken>())
            .Returns(call => this._manager.PrepareAsync(call.Arg<RepositoryCheckoutTarget>(), CancellationToken.None));

        var opening = await this.CreateReader(checkouts, new ChatRepositoryPreparations(this._lifetime)).OpenAsync(this.ChatRequest("main"));
        using var files = opening.Files;

        Assert.Null(opening.Failure);
        Assert.Equal((await GitAsync(this._originPath, "rev-parse", "main")).Trim(), files!.CommitSha);
        Assert.Equal(2, resolved);
    }

    // The copies of two clients run as one. When the host refuses the first client, the second one copies with its own
    // connection.
    [Theory]
    [InlineData(RepositoryCheckoutFailure.Failed, null, 1)]
    [InlineData(RepositoryCheckoutFailure.TooLarge, RepositoryCheckoutFailure.TooLarge, 0)]
    [InlineData(null, null, 0)]
    public async Task AFailedCopyOfAnotherClientLeadsToAnOwnCopy(object? first, object? expected, int ownCopies)
    {
        var target = (await this._manager.ResolveAsync(this.RequestOf("main"), CancellationToken.None)).Target!;
        var preparations = new ChatRepositoryPreparations(this._lifetime);
        var release = new TaskCompletionSource<RepositoryCheckoutFailure?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var copies = 0;

        var failing = preparations.RunAsync(target, _ => release.Task);
        var waiting = preparations.RunAsync(
            target,
            _ =>
            {
                copies++;
                return Task.FromResult<RepositoryCheckoutFailure?>(null);
            });
        release.SetResult((RepositoryCheckoutFailure?)first);

        Assert.Equal((RepositoryCheckoutFailure?)first, await failing);
        Assert.Equal((RepositoryCheckoutFailure?)expected, await waiting);
        Assert.Equal(ownCopies, copies);
    }

    // A client without a limit leaves a checkout behind. The limit of another client still applies to it, also when only the
    // checkout exceeds the limit, because git compresses the files in the mirror.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepositoryAboveTheLimitOfTheClientIsRefusedAlsoWithAnExistingCheckout(bool compressible)
    {
        var bulk = new byte[2 * 1024 * 1024];
        if (!compressible)
        {
            Random.Shared.NextBytes(bulk);
        }

        await File.WriteAllBytesAsync(Path.Combine(this._originPath, "bulk.dat"), bulk);
        await this.CommitAsync("bulk");
        (await this.OpenedAsync("main")).Dispose();

        this._maxRepositoryMegabytes = 1;
        var opening = await this.OpenAsync("main");

        Assert.Equal((null, ChatRepositoryFailure.TooLarge), (opening.Files, opening.Failure));
    }

    [Fact]
    public async Task AFileIsReadOnlyWithinTheSizeLimitAndAsText()
    {
        this._maxFileSizeBytes = 100;
        await File.WriteAllTextAsync(Path.Combine(this._originPath, "large.txt"), new string('a', 101));
        await File.WriteAllBytesAsync(Path.Combine(this._originPath, "data.custom"), [65, 0, 66]);
        await File.WriteAllTextAsync(Path.Combine(this._root, "outside.txt"), "secret of the host");
        await this.CommitAsync("files");
        using var files = await this.OpenedAsync("main");

        Assert.Equal(new ChatRepositoryFile(101, null, true), await files.ReadAsync("large.txt"));
        Assert.Equal(new ChatRepositoryFile(3, null, false), await files.ReadAsync("data.custom"));
        Assert.Null(await files.ReadAsync("missing.txt"));
        Assert.Null(await files.ReadAsync("../source/../../../outside.txt"));
        var search = await files.SearchCodeAsync("secret", CodeSearchModes.ExactPhrase, new CodeSearchFilterSet());
        Assert.Empty(search.Matches);
        Assert.Contains(search.Limitations, limitation => limitation.Path == "large.txt");
    }

    // The commit holds a symbolic link as the text of its target. Git writes the file .git into the checkout, and no commit
    // contains it.
    [Fact]
    public async Task ASymbolicLinkIsReadWithoutItsTargetAndGitMetadataNotAtAll()
    {
        var outside = Path.Combine(this._root, "outside.txt");
        await File.WriteAllTextAsync(outside, "secret of the host");
        File.CreateSymbolicLink(Path.Combine(this._originPath, "link.png"), outside);
        Directory.CreateSymbolicLink(Path.Combine(this._originPath, "host"), this._root);
        await this.CommitAsync("links");
        using var files = await this.OpenedAsync("main");

        var link = await files.ReadAsync("link.png");

        Assert.Equal(new ChatRepositoryFile(outside.Length, outside, false, true), link);
        Assert.Equal(new ChatRepositoryFile(this._root.Length, this._root, false, true), await files.ReadAsync("host"));
        Assert.Null(await files.ReadAsync("host/outside.txt"));
        Assert.Null(await files.ReadAsync(".git"));
    }

    [Fact]
    public async Task TheCodeSearchLeavesOutSymbolicLinksAndBinaryFiles()
    {
        File.CreateSymbolicLink(Path.Combine(this._originPath, "link.txt"), "needle-target.txt");
        await File.WriteAllBytesAsync(Path.Combine(this._originPath, "data.custom"), "needle\0"u8.ToArray());
        await File.WriteAllTextAsync(Path.Combine(this._originPath, "text.custom"), "needle");
        await this.CommitAsync("files");
        using var files = await this.OpenedAsync("main");

        var search = await files.SearchCodeAsync("needle", CodeSearchModes.ExactPhrase, new CodeSearchFilterSet());

        Assert.Equal("text.custom", Assert.Single(search.Matches).FilePath);
        Assert.Equal(["data.custom", "link.txt"], search.Limitations.Select(limitation => limitation.Path).Order());
    }

    [Fact]
    public async Task TheSearchesReadTheCheckout()
    {
        using var files = await this.OpenedAsync("feature/codes");

        var code = await files.SearchCodeAsync("Cart", CodeSearchModes.ExactIdentifier, new CodeSearchFilterSet(PathPrefix: "src/"));
        var paths = await files.SearchPathsAsync("cart.ts", PathSearchModes.ExactName, new CodeSearchFilterSet());

        Assert.Equal(("src/cart.ts", 1), (Assert.Single(code.Matches).FilePath, code.Matches[0].LineNumber));
        Assert.Equal("src/cart.ts", Assert.Single(paths.Paths).FilePath);
    }

    // The copy of a large repository outlives the turn that waits for it, so the next turn finds it.
    [Fact]
    public async Task ACopyThatTakesLongContinuesAfterTheCall()
    {
        var checkouts = Substitute.For<IRepositoryCheckouts>();
        var target = (await this._manager.ResolveAsync(this.RequestOf("main"), CancellationToken.None)).Target!;
        checkouts.ResolveAsync(Arg.Any<RepositoryCheckoutRequest>(), Arg.Any<CancellationToken>()).Returns((target, null));
        checkouts.TryOpenAsync(target, Arg.Any<CancellationToken>()).Returns(call => this._manager.TryOpenAsync(target, call.Arg<CancellationToken>()));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        checkouts.PrepareAsync(target, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await release.Task;
            return await this._manager.PrepareAsync(target, call.Arg<CancellationToken>());
        });
        var preparations = new ChatRepositoryPreparations(this._lifetime);
        var reader = this.CreateReader(checkouts, preparations);

        var waiting = reader.OpenAsync(this.ChatRequest("main"));
        await started.Task;
        this._time.Advance(ChatRepositoryReader.CopyWait);
        Assert.Equal(ChatRepositoryFailure.StillCopying, (await waiting).Failure);

        // A call in a turn that ends in a minute waits for half of this time.
        var inShortTurn = reader.OpenAsync(this.ChatRequest("main") with { TurnEndsAt = this._time.GetUtcNow().AddSeconds(60) });
        this._time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(inShortTurn.IsCompleted);
        this._time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ChatRepositoryFailure.StillCopying, (await inShortTurn).Failure);
        var afterTheEnd = reader.OpenAsync(this.ChatRequest("main") with { TurnEndsAt = this._time.GetUtcNow().AddSeconds(-1) });
        Assert.Equal(ChatRepositoryFailure.StillCopying, (await afterTheEnd).Failure);

        using var stopped = new CancellationTokenSource();
        var second = reader.OpenAsync(this.ChatRequest("main"), stopped.Token);
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        var third = reader.OpenAsync(this.ChatRequest("main"));
        release.SetResult();
        using var files = (await third).Files;
        Assert.Equal(this._mainSha, files!.CommitSha);
        await checkouts.Received(1).PrepareAsync(target, Arg.Any<CancellationToken>());
    }

    private async Task<IChatRepositoryFiles> OpenedAsync(string? branch, int? pullRequest = null, string? sourceBranch = null)
    {
        var opening = await this.OpenAsync(branch, pullRequest, sourceBranch);
        Assert.Null(opening.Failure);
        return opening.Files!;
    }

    private Task<ChatRepositoryOpening> OpenAsync(string? branch, int? pullRequest = null, string? sourceBranch = null) =>
        this.CreateReader(this._manager, new ChatRepositoryPreparations(this._lifetime)).OpenAsync(this.ChatRequest(branch, pullRequest, sourceBranch));

    private ChatRepositoryReader CreateReader(IRepositoryCheckouts checkouts, ChatRepositoryPreparations preparations) =>
        new(checkouts, preparations, this._clients, Microsoft.Extensions.Options.Options.Create(new AiReviewOptions()), this._time);

    private ChatRepositoryRequest ChatRequest(string? branch, int? pullRequest = null, string? sourceBranch = null)
    {
        var now = DateTimeOffset.UtcNow;
        var source = new PullRequestIndexSource(
            Guid.NewGuid(), ClientId, Guid.NewGuid(), ScmProvider.Forgejo, "https://git.example.test", "acme", "acme", "17", "acme", "acme/shop", "shop",
            "acme",
            "acme/shop", null, now, now, null);
        return new ChatRepositoryRequest(
            ClientId,
            new ChatScopeRepository("acme/shop", source.Provider, source.HostBaseUrl, source.RepositoryId, source.DisplayPath, [source.Id], source, []),
            branch,
            pullRequest,
            sourceBranch);
    }

    private RepositoryCheckoutRequest RequestOf(string branch) =>
        new(
            ClientId,
            "acme",
            new RepositoryRef(new ProviderHostRef(ScmProvider.Forgejo, "https://git.example.test"), "17", "acme", "acme/shop", "shop"),
            branch,
            null,
            null,
            null,
            null);

    private ReviewWorkspaceRemoteRef RemoteOf(ReviewRepositoryWorkspaceRequest request)
    {
        var refSpecs = new List<string>();
        if (this._pullRequestReferences)
        {
            refSpecs.Add($"+refs/pull/{request.PullRequestNumber}/head:refs/remotes/review/pr/{request.PullRequestNumber}/head");
        }

        if (request.SourceBranch.Length > 0)
        {
            refSpecs.Add($"+refs/heads/{request.SourceBranch}:refs/remotes/origin/{request.SourceBranch}");
        }

        return new ReviewWorkspaceRemoteRef(ScmProvider.Forgejo, this._originPath, refSpecs, "acme/shop", "credentials", SupportsLocalFetch: true);
    }

    private async Task<string> CommitAsync(string message)
    {
        await GitAsync(this._originPath, "add", "-A");
        await GitAsync(this._originPath, "commit", "-m", message);
        return (await GitAsync(this._originPath, "rev-parse", "HEAD")).Trim();
    }

    private static async Task<string> GitAsync(string workingDirectory, params string[] arguments)
    {
        var result = await new GitCommandRunner(NullLogger<GitCommandRunner>.Instance).RunAsync(workingDirectory, arguments, null, CancellationToken.None);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {result.StandardError}");
        return result.StandardOutput;
    }
}
