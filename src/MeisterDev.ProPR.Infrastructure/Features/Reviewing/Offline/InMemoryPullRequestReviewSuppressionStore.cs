// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     In-memory <see cref="IPullRequestReviewSuppressionStore" /> of the offline composition without a database.
///     Registered as a singleton, so a suppression lasts for the lifetime of the process.
/// </summary>
public sealed class InMemoryPullRequestReviewSuppressionStore : IPullRequestReviewSuppressionStore
{
    private readonly ConcurrentDictionary<PullRequestReviewSuppressionKey, PullRequestReviewSuppression> _suppressions = new();

    /// <inheritdoc />
    public Task<PullRequestReviewSuppression?> GetAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Task.FromResult(this._suppressions.TryGetValue(key.Normalize(), out var suppression) ? suppression : null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PullRequestReviewSuppression>> ListAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        IReadOnlyList<PullRequestReviewSuppression> result = this._suppressions.Values
            .Where(suppression => clientIds.Contains(suppression.Key.ClientId))
            .ToList();
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task SuppressAsync(PullRequestReviewSuppression suppression, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(suppression);
        var key = suppression.Key.Normalize();
        this._suppressions[key] = suppression with { Key = key };
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> RecordHeadAsync(PullRequestReviewSuppression read, string headSha, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);
        var key = read.Key.Normalize();
        return Task.FromResult(
            this._suppressions.TryGetValue(key, out var current) &&
            current.HeadSha is null &&
            current.SuppressedAt == read.SuppressedAt &&
            this._suppressions.TryUpdate(key, current with { HeadSha = headSha }, current));
    }

    /// <inheritdoc />
    public Task<bool> ClearAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Task.FromResult(this._suppressions.TryRemove(key.Normalize(), out _));
    }

    /// <inheritdoc />
    public Task<bool> ClearIfUnchangedAsync(PullRequestReviewSuppression read, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        var key = read.Key.Normalize();
        return Task.FromResult(
            this._suppressions.TryGetValue(key, out var current) &&
            string.Equals(current.HeadSha, read.HeadSha, StringComparison.Ordinal) &&
            current.SuppressedAt == read.SuppressedAt &&
            this._suppressions.TryRemove(new KeyValuePair<PullRequestReviewSuppressionKey, PullRequestReviewSuppression>(key, current)));
    }

    /// <inheritdoc />
    public Task<int> ClearPullRequestAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.RepositoryId);
        var normalized = key.Normalize();
        var removed = 0;
        foreach (var pair in this._suppressions)
        {
            if (pair.Key.ClientId == normalized.ClientId &&
                pair.Key.ProviderScopePath == normalized.ProviderScopePath &&
                pair.Key.RepositoryId == normalized.RepositoryId &&
                pair.Key.PullRequestId == normalized.PullRequestId &&
                (normalized.NamesOneRepositoryOnItsHost || pair.Key.ProviderProjectKey == normalized.ProviderProjectKey) &&
                this._suppressions.TryRemove(pair))
            {
                removed++;
            }
        }

        return Task.FromResult(removed);
    }
}
