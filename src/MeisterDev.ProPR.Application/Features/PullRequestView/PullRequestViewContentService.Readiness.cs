// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The readiness of a pull request as the temporary copy or a provider read returned it.</summary>
/// <param name="Readiness">The readiness, or null when ProPR could not read it.</param>
/// <param name="ReadAt">When the read of the readiness began, or null.</param>
/// <param name="Failure">Why ProPR could not read the readiness, or null.</param>
public sealed record PullRequestReadinessRead(PullRequestReadiness? Readiness, DateTimeOffset? ReadAt, PullRequestViewLiveFailure? Failure);

public sealed partial class PullRequestViewContentService
{
    /// <summary>Whether ProPR can read the readiness of pull requests of the provider.</summary>
    /// <param name="provider">The provider family.</param>
    public bool ReadsReadiness(ScmProvider provider) => this.ReadinessReaderFor(provider) is not null;

    /// <summary>
    ///     Reads the readiness of the pull request with the connection of the client: from the temporary copy while it is
    ///     current, otherwise from the provider under the lease of the copy.
    /// </summary>
    /// <remarks>
    ///     The readiness counts as current for <see cref="PullRequestViewCopyOptions.FreshFor" />. A fresh read accepts a
    ///     readiness that is at most <see cref="PullRequestViewCopyOptions.RefreshInterval" /> old, so the vote menu and the
    ///     merge dialog read the provider at most once per that interval and copy.
    /// </remarks>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="fresh">Whether the caller needs the readiness as it is now.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestReadinessRead> ReadReadinessAsync(PullRequestViewWriteScope scope, bool fresh, CancellationToken ct)
    {
        var context = this.LiveContextOf(scope);
        var reader = this.ReadinessReaderFor(scope.Identity.Provider);
        if (reader is null)
        {
            return new PullRequestReadinessRead(null, null, PullRequestViewLiveFailure.NoConnection);
        }

        var read = await this.ReadPartAsync(
                context,
                PullRequestViewCopyPart.Readiness,
                (_, token) => reader.ReadReadinessAsync(context.Target!, token),
                readiness => new PullRequestViewCopyWrite(Serialize(readiness)),
                withContent: true,
                ct,
                freshFor: fresh ? PullRequestViewCopyOptions.RefreshInterval : null)
            .ConfigureAwait(false);
        return read.Failure is { } failure
            ? new PullRequestReadinessRead(null, null, failure)
            : new PullRequestReadinessRead(read.Value, read.ReadAt, null);
    }

    private IPullRequestReadinessReader? ReadinessReaderFor(ScmProvider provider) =>
        readinessReaders?.FirstOrDefault(candidate => candidate.Provider == provider);
}
