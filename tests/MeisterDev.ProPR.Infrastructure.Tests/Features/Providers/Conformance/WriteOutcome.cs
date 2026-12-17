// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>What a write reported to its caller and how often the platform received it.</summary>
/// <param name="Failure">The reported failure, or null for a write that the writer reported as carried out.</param>
/// <param name="Writes">How many write requests the platform received.</param>
/// <param name="NamesTheWait">Whether the failure carries the time that the platform asked to wait.</param>
/// <param name="Queued">Whether the writer reported the merge as queued.</param>
internal sealed record WriteOutcome(PullRequestWriteFailure? Failure, int Writes, bool NamesTheWait = false, bool Queued = false)
{
    /// <summary>The platform received the write once and carried it out.</summary>
    public static WriteOutcome Done { get; } = new(null, 1);

    /// <summary>The platform received the write once, and the writer reports the failure.</summary>
    public static WriteOutcome Failed(PullRequestWriteFailure failure) => new(failure, 1);

    /// <summary>The writer reports the failure, and the platform received no write.</summary>
    public static WriteOutcome NotSent(PullRequestWriteFailure failure) => new(failure, 0);
}

/// <summary>Cases in which a platform has another outcome than the documentation of the interface describes for every provider.</summary>
/// <param name="Cases">The names of the cases.</param>
/// <param name="Outcome">The outcome on the platform.</param>
/// <param name="Reason">Why the outcome differs, and for a deviation what the user sees.</param>
internal sealed record OutcomeDifference(IReadOnlyList<string> Cases, WriteOutcome Outcome, string Reason);

/// <summary>Cases that do not exist on a platform, because the platform never gives the answer.</summary>
/// <param name="Cases">The names of the cases.</param>
/// <param name="Reason">Why the platform does not give the answer.</param>
internal sealed record MissingAnswer(IReadOnlyList<string> Cases, string Reason);
