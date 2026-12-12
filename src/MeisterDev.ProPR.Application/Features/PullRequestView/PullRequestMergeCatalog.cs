// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The merge strategies of each provider, and the check of a merge request against the merge options of a repository.</summary>
/// <remarks>
///     <para>
///         A strategy that the provider does not have is an error of the request. A strategy that the provider has but the
///         repository does not allow is refused with <see cref="PullRequestActionRefusals.StrategyNotAllowed" />, as are a
///         squash setting that a GitLab project forbids, the deletion of the source branch of a pull request from a fork,
///         and keeping the source branch in a repository that deletes merged branches itself. The provider checks the
///         strategy again at the merge.
///     </para>
///     <para>
///         An option that the request leaves out takes the default of the repository: the default strategy of the
///         readiness, the squash default of a GitLab project and the default of the branch deletion. When ProPR could not
///         read the strategies of the repository, it sends the requested strategy, or none, and the provider decides.
///     </para>
///     <para>
///         GitLab takes no strategy at the merge and always merges with the merge method of the project. An explicit
///         strategy for GitLab therefore has to be the method that ProPR read from the project; when ProPR could not read
///         the method, the explicit strategy is refused, because GitLab cannot check a strategy that it never receives.
///     </para>
/// </remarks>
public static class PullRequestMergeCatalog
{
    // The strategies are keyed by the provider enum, so the Application assembly holds no member named after a provider.
    private static readonly IReadOnlyDictionary<ScmProvider, IReadOnlyList<string>> StrategiesByProvider =
        new Dictionary<ScmProvider, IReadOnlyList<string>>
        {
            [ScmProvider.AzureDevOps] = ["noFastForward", "squash", "rebase", "rebaseMerge"],
            [ScmProvider.GitHub] = ["merge", "squash", "rebase"],
            [ScmProvider.GitLab] = ["merge", "rebase_merge", "ff"],
            [ScmProvider.Forgejo] = ["merge", "rebase", "rebase-merge", "squash", "fast-forward-only"],
        };

    // The providers whose merge takes no strategy and uses the merge method of the repository.
    private static readonly IReadOnlySet<ScmProvider> RepositoryMethodOnly = new HashSet<ScmProvider> { ScmProvider.GitLab };

    /// <summary>The merge strategies of the provider under the names of its API, or an empty list for a provider without merges.</summary>
    /// <param name="provider">The provider.</param>
    public static IReadOnlyList<string> Strategies(ScmProvider provider) =>
        StrategiesByProvider.TryGetValue(provider, out var strategies) ? strategies : [];

    /// <summary>The name of a strategy of the provider as its API spells it, compared without case, or null for an unknown name.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="strategy">The name that the caller sent.</param>
    public static string? Canonical(ScmProvider provider, string? strategy) =>
        string.IsNullOrWhiteSpace(strategy)
            ? null
            : Strategies(provider).FirstOrDefault(name => string.Equals(name, strategy.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks a merge request against the merge options of the readiness and applies the defaults of the repository.</summary>
    /// <param name="provider">The provider of the pull request.</param>
    /// <param name="readiness">The readiness that ProPR read before the merge.</param>
    /// <param name="request">The checked request.</param>
    /// <returns>The merge to send, or the message of a refusal with <see cref="PullRequestActionRefusals.StrategyNotAllowed" />.</returns>
    public static (PullRequestMergeWrite? Write, string? Refusal) Resolve(ScmProvider provider, PullRequestReadiness readiness, PullRequestMergeRequest request)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        ArgumentNullException.ThrowIfNull(request);
        var options = readiness.MergeOptions;
        var providerName = PullRequestWriteAccess.ProviderName(provider);
        var strategy = request.Strategy ?? options.DefaultStrategy;
        if (request.Strategy is { } method && RepositoryMethodOnly.Contains(provider))
        {
            var verified = options.Strategies.FirstOrDefault(candidate => string.Equals(candidate.Name, method, StringComparison.OrdinalIgnoreCase));
            if (verified is null)
            {
                return (null, options.Strategies.Count == 0
                    ? $"{providerName} merges with the merge method of the project, which ProPR could not read, so it cannot apply the strategy {method}. Leave the strategy out."
                    : $"{providerName} merges with the merge method of the project, which is {options.Strategies[0].Name}. Leave the strategy out or send {options.Strategies[0].Name}.");
            }

            strategy = verified.Name;
        }
        else if (request.Strategy is { } requested && options.Strategies.Count > 0)
        {
            var allowed = options.Strategies.FirstOrDefault(candidate => string.Equals(candidate.Name, requested, StringComparison.OrdinalIgnoreCase));
            if (allowed is null)
            {
                return (null,
                    $"The repository does not allow the merge strategy {requested}. It allows {string.Join(", ", options.Strategies.Select(candidate => candidate.Name))}.");
            }

            strategy = allowed.Name;
        }

        var squash = false;
        if (options.Squash is { } squashOption)
        {
            squash = request.Squash ?? squashOption.Default;
            if (squash && squashOption.Mode == PullRequestSquashMode.Never)
            {
                return (null, $"This {providerName} project never squashes the commits of a merge request.");
            }

            if (!squash && squashOption.Mode == PullRequestSquashMode.Always)
            {
                return (null, $"This {providerName} project always squashes the commits of a merge request.");
            }
        }
        else if (request.Squash is not null)
        {
            return (null, $"{providerName} squashes through the merge strategy, so send the strategy and leave squash out.");
        }

        var deletion = options.DeleteSourceBranch;
        var delete = request.DeleteSourceBranch ?? deletion.Default;
        if (delete && !deletion.Available)
        {
            return (null, "The source branch lies in a fork outside the repository, so ProPR does not delete it.");
        }

        if (!delete && deletion.Fixed)
        {
            return (null, "The repository deletes the source branch of every merged pull request, so the branch cannot be kept.");
        }

        var transition = request.TransitionWorkItems ?? false;
        if (transition && !options.TransitionWorkItems)
        {
            return (null, $"{providerName} does not complete linked work items with a merge.");
        }

        return (new PullRequestMergeWrite(request.HeadSha, strategy, squash, delete, deletion.Fixed, request.Message, transition, request.BypassReason)
        {
            SourceBranch = readiness.SourceBranch,
        }, null);
    }
}
