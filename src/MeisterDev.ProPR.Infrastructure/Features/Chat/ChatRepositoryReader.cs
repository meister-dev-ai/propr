// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using MeisterDev.ProPR.Application.ValueObjects;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>
///     Reads the repositories of the chat from checkouts of the control plane. The turns of every client that reads the same
///     commit share one checkout, and each opening asks the host with the connection of the client for the commit, so a
///     client without access to the repository gets no files.
/// </summary>
internal sealed class ChatRepositoryReader(
    IRepositoryCheckouts checkouts,
    ChatRepositoryPreparations preparations,
    IClientRegistry clients,
    IOptions<AiReviewOptions> reviewOptions,
    TimeProvider timeProvider) : IChatRepositoryReader
{
    /// <summary>
    ///     How long a call waits for the copy of a repository at most. A call waits at most half of the time that the turn has
    ///     left, so the model can still answer.
    /// </summary>
    internal static readonly TimeSpan CopyWait = TimeSpan.FromSeconds(120);

    /// <inheritdoc />
    public async Task<ChatRepositoryOpening> OpenAsync(ChatRepositoryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = request.Repository.Source;
        var settings = await clients.GetReviewSettingsAsync(request.ClientId, ct).ConfigureAwait(false)
                       ?? ClientReviewSettings.Default;
        var policy = settings.Admission;
        var limits = settings.Limits;
        var checkoutRequest = new RepositoryCheckoutRequest(
            request.ClientId,
            source.ProviderScopePath,
            new RepositoryRef(
                new ProviderHostRef(source.Provider, source.HostBaseUrl),
                source.RepositoryId,
                source.RepositoryOwner,
                source.RepositoryPath,
                source.RepositoryName),
            request.Branch,
            request.PullRequest,
            request.PullRequestSourceBranch,
            request.PullRequestHead,
            policy?.MaxRepositoryMegabytes);
        try
        {
            var (checkout, branch, failure) = await this.OpenCheckoutAsync(checkoutRequest, request.TurnEndsAt, ct).ConfigureAwait(false);
            if (failure == RepositoryCheckoutFailure.CommitReplaced)
            {
                // A forced push replaced the commit between the two requests to the host, so the reference resolves again.
                (checkout, branch, failure) = await this.OpenCheckoutAsync(checkoutRequest, request.TurnEndsAt, ct).ConfigureAwait(false);
            }

            return checkout is null
                ? Failed(failure)
                : new ChatRepositoryOpening(new CheckoutFiles(checkout, branch, limits.MaxFileSizeBytes ?? reviewOptions.Value.MaxFileSizeBytes), null);
        }
        catch (TimeoutException)
        {
            return new ChatRepositoryOpening(null, ChatRepositoryFailure.StillCopying);
        }
    }

    // Throws a TimeoutException when the copy takes longer than the call waits.
    private async Task<(RepositoryCheckout? Checkout, string? Branch, RepositoryCheckoutFailure? Failure)> OpenCheckoutAsync(
        RepositoryCheckoutRequest request,
        DateTimeOffset? turnEndsAt,
        CancellationToken ct)
    {
        var (target, failure) = await checkouts.ResolveAsync(request, ct).ConfigureAwait(false);
        if (target is null)
        {
            return (null, null, failure);
        }

        var checkout = await checkouts.TryOpenAsync(target, ct).ConfigureAwait(false);
        if (checkout is null)
        {
            failure = await preparations.RunAsync(target, token => checkouts.PrepareAsync(target, token))
                .WaitAsync(this.WaitUntil(turnEndsAt), timeProvider, ct)
                .ConfigureAwait(false);
            checkout = failure is null ? await checkouts.TryOpenAsync(target, ct).ConfigureAwait(false) : null;
        }

        return (checkout, target.Branch, failure);
    }

    private TimeSpan WaitUntil(DateTimeOffset? turnEndsAt) =>
        turnEndsAt is { } end
            ? TimeSpan.FromTicks(Math.Clamp((end - timeProvider.GetUtcNow()).Ticks / 2, 0, CopyWait.Ticks))
            : CopyWait;

    private static ChatRepositoryOpening Failed(RepositoryCheckoutFailure? failure) =>
        new(
            null, failure switch
            {
                RepositoryCheckoutFailure.ReferenceNotFound => ChatRepositoryFailure.ReferenceNotFound,
                RepositoryCheckoutFailure.TooLarge => ChatRepositoryFailure.TooLarge,
                RepositoryCheckoutFailure.Unsupported or RepositoryCheckoutFailure.Blocked => ChatRepositoryFailure.Unsupported,
                _ => ChatRepositoryFailure.Failed,
            });

    private sealed class CheckoutFiles(RepositoryCheckout checkout, string? branch, int maxFileSizeBytes) : IChatRepositoryFiles
    {
        public string CommitSha => checkout.CommitSha;

        public string? Branch => branch;

        public int MaxFileSizeBytes => maxFileSizeBytes;

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default) => checkout.ListFilesAsync(ct);

        public async Task<ChatRepositoryFile?> ReadAsync(string path, CancellationToken ct = default)
        {
            if (await checkout.FindFileAsync(path, ct).ConfigureAwait(false) is not { } file)
            {
                return null;
            }

            return file.LinkTarget is { } target ? new ChatRepositoryFile(file.Size, target, false, true)
                : file.Size > maxFileSizeBytes ? new ChatRepositoryFile(file.Size, null, true)
                : new ChatRepositoryFile(file.Size, await this.ReadTextAsync(path, ct).ConfigureAwait(false), false);
        }

        public Task<CodeSearchResult> SearchCodeAsync(string query, string mode, CodeSearchFilterSet filters, CancellationToken ct = default) =>
            RepositoryCodeSearchExecutor.ExecuteAsync(
                new CodeSearchRequest(query, mode, RepositorySearchBranchSides.Source, RepositorySearchPathScopes.Repository, filters),
                checkout.CommitSha,
                null,
                null,
                (_, token) => checkout.ListFilesAsync(token),
                this.ReadSearchedFileAsync,
                name => name,
                path => path,
                maxFileSizeBytes,
                ct);

        public Task<PathSearchResult> SearchPathsAsync(string query, string mode, CodeSearchFilterSet filters, CancellationToken ct = default) =>
            RepositoryPathSearchExecutor.ExecuteAsync(
                new PathSearchRequest(query, mode, RepositorySearchBranchSides.Source, RepositorySearchPathScopes.Repository, filters),
                checkout.CommitSha,
                null,
                null,
                (_, token) => checkout.ListFilesAsync(token),
                name => name,
                path => path,
                ct);

        public void Dispose() => checkout.Dispose();

        // A file that the search cannot read and a read that throws count as files that it left out. The search does not read
        // symbolic links, because the text of a target is no content of a file.
        private async Task<string?> ReadSearchedFileAsync(string path, string commit, CancellationToken ct)
        {
            var file = await checkout.FindFileAsync(path, ct).ConfigureAwait(false);
            return file is not { LinkTarget: null } ? null
                : file.Size > maxFileSizeBytes ? throw new InvalidOperationException("The file exceeds the size limit.")
                : await this.ReadTextAsync(path, ct).ConfigureAwait(false);
        }

        // A NUL character marks a binary format that the name of the file does not show.
        private async Task<string?> ReadTextAsync(string path, CancellationToken ct)
        {
            var content = await checkout.ReadFileAsync(path, ct).ConfigureAwait(false);
            return content?.Contains('\0', StringComparison.Ordinal) == true ? null : content;
        }
    }
}
