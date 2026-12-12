// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;

internal sealed record RunnerGroupTraceMarker(
    Guid ProtocolId,
    int AttemptNumber,
    RunnerGroupTraceMetadata Group,
    string Outcome,
    string? ModelId,
    string? LogicalModelName,
    int IterationCount,
    int ToolCallCount,
    int? FinalConfidence)
{
    public const string EventName = "protocol.review_group_completed";

    // The marker contains only metadata. Reject large payloads before deserializing them.
    private const int MaxCharacters = 500_000;

    public static RunnerGroupTraceMarker? Read(string? details) =>
        ReadBounded<RunnerGroupTraceMarker>(details) is { } marker && marker.IsValid() ? marker : null;

    public static RunnerGroupTraceMetadata? ReadGroup(string? details) =>
        ReadBounded<RunnerGroupTraceMetadata>(details) is { } group && IsValidGroup(group) ? group : null;

    public string? Serialize()
    {
        if (!this.IsValid())
        {
            return null;
        }

        var details = JsonSerializer.Serialize(this, JsonSerializerOptions.Web);
        return details.Length <= MaxCharacters ? details : null;
    }

    private bool IsValid() =>
        this.ProtocolId != Guid.Empty
        && this.AttemptNumber > 0
        && this.Outcome is "Completed" or "Partial" or "Skipped" or "Failed" or "Cancelled"
        && this.IterationCount >= 0
        && this.ToolCallCount >= 0
        && this.FinalConfidence is null or >= 0 and <= 100
        && IsValidModelName(this.ModelId)
        && IsValidModelName(this.LogicalModelName)
        && IsValidGroup(this.Group)
        && (this.Outcome == "Skipped" || this.Group.EstimatedInputTokens <= this.Group.InputTokenBudget);

    private static bool IsValidGroup(RunnerGroupTraceMetadata? group) =>
        group is { Label.Length: > 0 and <= 64, FilePaths.Count: >= 2 and <= 10_000 }
        && !string.IsNullOrWhiteSpace(group.Label)
        && !group.Label.Contains('\0')
        && group.LeaseGeneration is null or > 0
        && group.InputTokenBudget is > 0 and <= FileReviewGroupingSettings.MaximumMaxInputTokens
        && group.EstimatedInputTokens > 0
        && group.FilePaths.All(path => path is { Length: > 0 and <= 2048 } && !string.IsNullOrWhiteSpace(path) && !path.Contains('\0'))
        && group.FilePaths.Distinct(StringComparer.Ordinal).Count() == group.FilePaths.Count;

    private static bool IsValidModelName(string? value) => value is null || value.Length <= 256 && !value.Contains('\0');

    private static T? ReadBounded<T>(string? details) where T : class
    {
        if (string.IsNullOrWhiteSpace(details) || details.Length > MaxCharacters)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(details, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record RunnerGroupTraceMetadata(
    string Label,
    IReadOnlyList<string> FilePaths,
    int EstimatedInputTokens,
    int InputTokenBudget,
    int? LeaseGeneration = null);
