// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

// Every push to an Azure DevOps pull request creates an iteration, and a comparison of the PR view compares iterations, so
// the revision list holds the iterations. Azure DevOps lists them in one answer, oldest first.
internal sealed partial class AdoPullRequestViewReader
{
    /// <inheritdoc />
    public async Task<PullRequestViewRevisions> ReadRevisionsAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        EnsureTarget(target);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var iterations = await gitClient.GetPullRequestIterationsAsync(
                    target.ProviderProjectKey,
                    target.RepositoryId,
                    target.Number,
                    false,
                    null,
                    ct)
                .ConfigureAwait(false);
            var revisions = iterations
                .Where(iteration => iteration.Id is not null && !string.IsNullOrWhiteSpace(iteration.SourceRefCommit?.CommitId))
                .OrderByDescending(iteration => iteration.Id)
                .Select(iteration => new PullRequestViewRevisionEntry(
                    iteration.SourceRefCommit.CommitId,
                    iteration.Id,
                    string.IsNullOrWhiteSpace(iteration.Description) ? null : iteration.Description.Trim(),
                    iteration.Author?.DisplayName,
                    iteration.CreatedDate is { } created ? ToUtc(created) : null))
                .ToList();
            return new PullRequestViewRevisions(
                revisions.Take(PullRequestViewRevisions.MaxRevisions).ToList(),
                revisions.Count > PullRequestViewRevisions.MaxRevisions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the iterations of the pull request.");
        }
    }
}
