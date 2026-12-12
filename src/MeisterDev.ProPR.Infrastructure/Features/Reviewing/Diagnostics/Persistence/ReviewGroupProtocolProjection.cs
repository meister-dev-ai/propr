// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;

internal sealed record ReviewGroupProtocolProjection(
    ProtocolReviewGroupDto Group,
    string? Summary = null,
    IReadOnlyList<ReviewComment>? Comments = null)
{
    public static ReviewGroupProtocolProjection? Create(
        ReviewJob job, ReviewJobProtocol protocol, IReadOnlyDictionary<string, ReviewFileResult>? filesByPath = null,
        IReadOnlySet<Guid>? inheritedSourceFileIds = null)
    {
        if (ReadGroup(protocol) is not { } group)
        {
            return null;
        }

        // A group that skipped generation can fall back to per-file reviews. Those checkpoints belong to the fallback passes.
        if (!HasCompletedFiles(protocol.Outcome))
        {
            return new ReviewGroupProtocolProjection(group);
        }

        var sourceJobId = inheritedSourceFileIds is null ? null : protocol.JobId;
        // When model proof was unavailable, a later attempt can replace the checkpoint. Only a group in the
        // current job's latest attempt can identify that checkpoint without preserved attempt information.
        var allowUnknownAttempt = protocol.AttemptNumber == job.RetryCount + 1;
        var leaseGeneration = ReadLeaseGeneration(protocol);
        filesByPath ??= job.FileReviewResults.ToDictionary(file => file.FilePath, StringComparer.Ordinal);
        var members = group.FilePaths.Select(path => filesByPath.GetValueOrDefault(path)).OfType<ReviewFileResult>()
            .Where(file => file.IsComplete && !file.IsExcluded && !file.IsCarriedForward && file.ResumedFromJobId == sourceJobId)
            .Where(file => inheritedSourceFileIds is not null
                ? file.ResumedFromFileResultId is { } sourceFileId && inheritedSourceFileIds.Contains(sourceFileId)
                : MatchesAttempt(file, protocol.AttemptNumber, allowUnknownAttempt, leaseGeneration))
            .ToArray();
        return new ReviewGroupProtocolProjection(
            group,
            members.Select(file => file.PerFileSummary).FirstOrDefault(summary => !string.IsNullOrWhiteSpace(summary)),
            members.SelectMany(file => file.Comments ?? [])
                .Where(comment => comment.OriginPassKind is null or nameof(ReviewPassKind.Baseline))
                .ToArray());
    }

    public static bool HasCompletedFiles(string? outcome) =>
        string.Equals(outcome, "Completed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, "Partial", StringComparison.OrdinalIgnoreCase);

    public static bool MatchesAttempt(ReviewFileResult file, int attemptNumber, bool allowUnknownAttempt, int? leaseGeneration) =>
        file.ModelEvidence is { } proof
            ? proof.Attempt == attemptNumber && (!leaseGeneration.HasValue || proof.LeaseGeneration == leaseGeneration)
            : allowUnknownAttempt;

    public static int? ReadLeaseGeneration(ReviewJobProtocol protocol) =>
        ReadLeaseGeneration(protocol.Events.FirstOrDefault(evt => evt.Name == ReviewProtocolEventNames.ReviewGroupStarted)?.OutputSummary);

    public static int? ReadLeaseGeneration(string? metadata)
    {
        if (string.IsNullOrEmpty(metadata))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(metadata);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("leaseGeneration", out var lease)
                   && lease.ValueKind == JsonValueKind.Number
                   && lease.TryGetInt32(out var generation)
                ? generation
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ProtocolReviewGroupDto? ReadGroup(ReviewJobProtocol protocol) =>
        protocol.FileResultId.HasValue
            ? null
            : ReadGroup(protocol.Events.FirstOrDefault(evt => evt.Name == ReviewProtocolEventNames.ReviewGroupStarted)?.OutputSummary);

    public static ProtocolReviewGroupDto? ReadGroup(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata))
        {
            return null;
        }

        try
        {
            var group = JsonSerializer.Deserialize<ProtocolReviewGroupDto>(metadata, JsonSerializerOptions.Web);
            return group is { FilePaths.Count: >= 2, EstimatedInputTokens: >= 0, InputTokenBudget: > 0 }
                   && !string.IsNullOrWhiteSpace(group.Label)
                   && group.FilePaths.All(path => !string.IsNullOrWhiteSpace(path))
                   && group.FilePaths.Distinct(StringComparer.Ordinal).Count() == group.FilePaths.Count
                ? group
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
