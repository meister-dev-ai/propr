// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The answer of a tool to the model.</summary>
/// <param name="Outcome">How the call ended.</param>
/// <param name="Result">The text that the model receives.</param>
/// <param name="Summary">
///     What the tool did, for the display and for the place of a result that no longer fits into the context of the model.
///     For a refused or failed call, the reason. It holds no content of a repository or a pull request.
/// </param>
/// <param name="Repositories">The <see cref="ChatScopeRepository.Key" /> of each repository whose data the result holds.</param>
public sealed record ChatToolAnswer(ChatToolOutcome Outcome, string Result, string Summary, IReadOnlyList<string> Repositories)
{
    /// <summary>The comment that the call prepared for the user, or null.</summary>
    public ChatPreparedComment? Comment { get; init; }

    /// <summary>The answer of a call that read data.</summary>
    /// <param name="result">The text that the model receives.</param>
    /// <param name="summary">What the tool read.</param>
    /// <param name="repositories">The <see cref="ChatScopeRepository.Key" /> of each repository whose data the result holds.</param>
    public static ChatToolAnswer Ok(string result, string summary, params IReadOnlyList<string> repositories) =>
        new(ChatToolOutcome.Ok, result, summary, repositories);

    /// <summary>The answer of a call that the chat scope or a limit of the turn does not allow.</summary>
    /// <param name="reason">The reason, which the model and the user see.</param>
    public static ChatToolAnswer Refused(string reason) => new(ChatToolOutcome.Refused, reason, reason, []);

    /// <summary>The answer of a call that failed.</summary>
    /// <param name="reason">The reason, which the model and the user see.</param>
    public static ChatToolAnswer Failed(string reason) => new(ChatToolOutcome.Failed, reason, reason, []);
}

/// <summary>A tool of a run. No tool writes to a provider.</summary>
/// <param name="Function">The function that the model calls. It returns a <see cref="ChatToolAnswer" />.</param>
/// <param name="Describe">Returns what a call with these arguments does, for the display before the call ends.</param>
public sealed record ChatTool(AIFunction Function, Func<AIFunctionArguments, string> Describe)
{
    /// <summary>The name of the tool.</summary>
    public string Name => this.Function.Name;

    /// <summary>A tool that an earlier run of the turn called and that has nothing to read any more.</summary>
    /// <param name="name">The name of the tool.</param>
    public static ChatTool Removed(string name) =>
        new(
            AIFunctionFactory.Create(
                () => ChatToolAnswer.Failed("An administrator changed the agent, the skills or the instructions, and this tool has nothing to read any more."),
                ChatToolFunctions.DescribedAs(name, "This tool has nothing to read any more. Do not call it.")),
            _ => $"Calling {name}");
}

/// <summary>The tools of a run and the facts about the chat scope that the system prompt states.</summary>
/// <param name="Tools">The tools, in a fixed order.</param>
/// <param name="RepositoryCount">The number of repositories that the tools reach.</param>
/// <param name="PullRequestRepository">The path of the repository of a PR chat, or null when the scope does not contain it.</param>
/// <param name="Resources">What the tools keep open during the run, or null. The end of the run disposes it.</param>
/// <param name="BoundInstructions">The instructions that are bound to repositories of the chat scope, or null for none.</param>
public sealed record ChatToolSet(
    IReadOnlyList<ChatTool> Tools,
    int RepositoryCount,
    string? PullRequestRepository,
    IDisposable? Resources = null,
    IReadOnlyList<ChatRepositoryInstruction>? BoundInstructions = null) : IDisposable
{
    /// <summary>
    ///     The <see cref="ChatScopeRepository.Key" /> of each repository that the tools reach, and the
    ///     <see cref="ProCursorChatTools.KeyOf" /> of each ProCursor source.
    /// </summary>
    public IReadOnlyCollection<string> RepositoryKeys { get; init; } = [];

    /// <summary>The instructions that are bound to repositories of the chat scope.</summary>
    public IReadOnlyList<ChatRepositoryInstruction> RepositoryInstructions => this.BoundInstructions ?? [];

    /// <inheritdoc />
    public void Dispose() => this.Resources?.Dispose();
}

/// <summary>The caller of the tools of a run.</summary>
/// <param name="Client">The client whose data the tools read.</param>
/// <param name="UserId">The user of the turn.</param>
/// <param name="Role">The role of the user in the client at the start of the run.</param>
/// <param name="PullRequest">The pull request of a PR chat, or null.</param>
/// <param name="EndsAt">
///     When ProPR stops the turn, or null for a run without a time limit. A tool that waits ends its wait before this time, so
///     the model can still answer.
/// </param>
/// <param name="Setup">The instructions, the agent and the skills of the turn, or null for none.</param>
public sealed record ChatToolContext(
    ChatClientContext Client,
    Guid UserId,
    ClientRole Role,
    ChatPullRequest? PullRequest,
    DateTimeOffset? EndsAt = null,
    ChatSetup? Setup = null);

/// <summary>Opens the read tools of a run.</summary>
public interface IChatToolProvider
{
    /// <summary>Reads the chat scope of the client and returns the tools that read within it.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatToolSet> OpenAsync(ChatToolContext context, CancellationToken ct = default);
}

/// <summary>
///     Opens the tools that read the pull requests, the repositories and the ProCursor sources of the client, and the tools
///     that prepare comments and that return skills and the instructions for single repositories.
/// </summary>
/// <remarks>
///     The tools read with the SCM connection of the client and never with the personal token of the user, so a token does
///     not widen what the chat reads. An agent gets the tools of its tool groups only, so the model cannot call another one.
/// </remarks>
public sealed class ChatToolProvider(
    ChatReadScopeReader scopes,
    IChatPullRequestReader pullRequests,
    IChatRepositoryReader repositories,
    IProCursorGateway proCursor,
    ChatDefinitionCatalog definitions,
    IOptions<ChatTurnOptions> options) : IChatToolProvider
{
    /// <inheritdoc />
    public async Task<ChatToolSet> OpenAsync(ChatToolContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var scope = await scopes.ReadAsync(context.Client, ct).ConfigureAwait(false);
        var pullRequest = context.PullRequest is { } bound ? scope.FindRepository(bound.Provider, bound.HostBaseUrl, bound.RepositoryId) : null;
        var maxCharacters = options.Value.MaxToolResultCharacters;
        var files = new RepositoryChatTools(scope, repositories, pullRequests, context, maxCharacters);
        var setup = context.Setup ?? ChatSetup.None;
        IReadOnlyList<ChatRepositoryInstruction> instructions =
        [
            .. from instruction in setup.Instructions
            let paths = scope.PathsOf(instruction.Repositories)
            where paths.Count > 0
            select new ChatRepositoryInstruction(instruction.Name, instruction.Text, paths),
        ];
        var pullRequestTools = new PullRequestChatTools(scope, pullRequests, context, maxCharacters);
        var comments = setup.Allows(ChatToolGroup.Comments) && await definitions.AllowsCommentsAsync(ct).ConfigureAwait(false);
        return new ChatToolSet(
            [
                .. Allowed(ChatToolGroup.PullRequests, pullRequestTools.Create),
                .. Allowed(ChatToolGroup.Repositories, files.Create),
                .. Allowed(ChatToolGroup.ProCursor, new ProCursorChatTools(scope, proCursor, context, maxCharacters).Create),
                .. comments ? pullRequestTools.CreateCommentTools() : [],
                .. new DefinitionChatTools(definitions, scope, setup.Skills, instructions, maxCharacters).Create(),
            ],
            scope.Repositories.Count,
            pullRequest?.Path,
            files,
            instructions)
        {
            RepositoryKeys =
            [
                .. scope.Repositories.Select(repository => repository.Key),
                .. scope.ProCursorSources.Select(source => ProCursorChatTools.KeyOf(source.SourceId)),
            ],
        };

        IEnumerable<ChatTool> Allowed(ChatToolGroup group, Func<IEnumerable<ChatTool>> create) => setup.Allows(group) ? create() : [];
    }
}

/// <summary>A read of a tool failed inside ProPR, so the failure is no mistake in the arguments of the model.</summary>
public sealed class ChatToolFailedException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="tool">The name of the tool.</param>
    /// <param name="inner">The failure.</param>
    public ChatToolFailedException(string tool, Exception inner)
        : base($"The chat tool {tool} failed.", inner)
    {
    }
}
