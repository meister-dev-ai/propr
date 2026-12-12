// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>AI review implementation backed by an <see cref="IChatClient" />.</summary>
public sealed class AgentAiReviewCore(IChatClient chatClient, IOptions<AiReviewOptions> options) : IAiReviewCore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <inheritdoc />
    public async Task<ReviewResult> ReviewAsync(
        PullRequest pullRequest,
        ReviewSystemContext systemContext,
        CancellationToken cancellationToken = default)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, ReviewPrompts.BuildGlobalSystemPrompt(systemContext)),
            new(ChatRole.User, ReviewPrompts.BuildUserMessage(pullRequest)),
        };

        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = 8192,
            ModelId = systemContext.ModelId ?? options.Value.ModelId,
        };
        var response = await chatClient.GetResponseAsync(messages, chatOptions, cancellationToken);
        var json = response.Text ?? "";

        return ParseReviewResult(json, systemContext.FindingTypeVocabulary);
    }

    private static ReviewResult ParseReviewResult(string json, FindingTypeVocabulary vocabulary)
    {
        var dto = JsonSerializer.Deserialize<ReviewResultDto>(json, JsonOptions)
                  ?? throw new InvalidOperationException("AI returned null response.");

        var comments = (dto.Comments ?? []).Select(c => new ReviewComment(
                c.FilePath,
                c.LineNumber,
                Enum.TryParse<CommentSeverity>(c.Severity, true, out var sev) ? sev : CommentSeverity.Info,
                c.Message ?? "")
            {
                RiskAssessment = FindingRiskAssessmentParser.ParseProperties(c.AdditionalProperties),
                FindingClassification = FindingTypeClassificationParser.ParseProperties(c.AdditionalProperties, vocabulary),
                SuggestedFix = ReviewSuggestedFixValidator.ParseProperties(c.AdditionalProperties)
            })
            .ToList();

        return new ReviewResult(dto.Summary ?? "", comments.AsReadOnly());
    }

    private sealed record ReviewResultDto(string? Summary, List<ReviewCommentDto>? Comments);

    private sealed record ReviewCommentDto(string? FilePath, int? LineNumber, string? Severity, string? Message)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
    }
}
