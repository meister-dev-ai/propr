// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.ComponentModel;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The answers that the model gets for tool calls that ProPR cannot run or that fail.</summary>
public sealed class ChatToolExecutorTests
{
    private Func<int, Task<ChatToolAnswer>> _read = number => Task.FromResult(ChatToolAnswer.Ok($"number {number}", "Read a number"));

    [Fact]
    public async Task AValidCallReturnsTheAnswerOfTheTool()
    {
        // A provider hands the arguments over as JSON elements.
        var answer = await this.RunAsync("count", ("number", JsonSerializer.SerializeToElement(4)));

        Assert.Equal((ChatToolOutcome.Ok, "number 4"), (answer.Outcome, answer.Result));
    }

    [Fact]
    public async Task AnUnknownToolNamesTheKnownOnes()
    {
        var answer = await this.RunAsync("delete_everything");

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Equal("The tool delete_everything does not exist. Use one of these tools: count.", answer.Result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"four\"")]
    public async Task InvalidArgumentsNameTheProblem(string? number)
    {
        var answer = number is null
            ? await this.RunAsync("count")
            : await this.RunAsync("count", ("number", JsonDocument.Parse(number).RootElement));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.StartsWith("The arguments of count are invalid: ", answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArgumentsThatAreNoJsonDoNotReachTheTool()
    {
        var reads = 0;
        this._read = _ =>
        {
            reads++;
            return Task.FromResult(ChatToolAnswer.Ok("x", "x"));
        };
        var call = new FunctionCallContent("c1", "count", null) { Exception = new JsonException("'{' is invalid") };

        var answer = await this.Sut().RunAsync(call, CancellationToken.None);

        Assert.Equal((ChatToolOutcome.Failed, "The arguments of count are no JSON object."), (answer.Outcome, answer.Result));
        Assert.Equal(0, reads);
    }

    // The message of a failure inside ProPR can hold an address or a name of a database, so the model does not receive it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedReadHidesItsMessage(bool timeout)
    {
        this._read = _ => throw (timeout
            ? new TaskCanceledException("https://git.internal.example timed out")
            : new ChatToolFailedException("count", new InvalidOperationException("host=db.internal.example")));

        var answer = await this.RunAsync("count", ("number", 4));

        Assert.Equal((ChatToolOutcome.Failed, "The tool count could not read the data."), (answer.Outcome, answer.Result));
        Assert.DoesNotContain("internal.example", answer.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledRunLeavesTheToolAsACancellation()
    {
        using var run = new CancellationTokenSource();
        this._read = async _ =>
        {
            await run.CancelAsync();
            run.Token.ThrowIfCancellationRequested();
            return ChatToolAnswer.Ok("x", "x");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.Sut()
            .RunAsync(new FunctionCallContent("c1", "count", new Dictionary<string, object?> { ["number"] = 4 }), run.Token));
    }

    // The limit falls between the two halves of the emoji, so the result ends before it.
    [Fact]
    public async Task ALongResultIsCutWithoutSplittingACharacter()
    {
        this._read = _ => Task.FromResult(ChatToolAnswer.Ok(new string('x', 19) + "\U0001F600", "Read"));

        var answer = await this.Sut(20)
            .RunAsync(new FunctionCallContent("c1", "count", new Dictionary<string, object?> { ["number"] = 4 }), CancellationToken.None);

        Assert.Equal(new string('x', 19), answer.Result);
    }

    // ProPR stores and shows the summary, and the limit of a result does not apply to it.
    [Fact]
    public async Task TheReasonOfAFailedCallIsCutInTheSummary()
    {
        this._read = _ => Task.FromResult(ChatToolAnswer.Failed(new string('x', 2_000)));

        var answer = await this.RunAsync("count", ("number", 4));

        Assert.Equal((2_000, ChatToolExecutor.MaxSummaryCharacters), (answer.Result.Length, answer.Summary.Length));
    }

    [Fact]
    public void ADescriptionOfAnUnknownToolNamesIt() =>
        Assert.Equal("Calling nothing", this.Sut().Describe(new FunctionCallContent("c1", "nothing")));

    private Task<ChatToolAnswer> CountAsync([Description("The number.")] int number) => this._read(number);

    private Task<ChatToolAnswer> RunAsync(string tool, params (string Name, object? Value)[] arguments) =>
        this.Sut().RunAsync(new FunctionCallContent("c1", tool, arguments.ToDictionary(entry => entry.Name, entry => entry.Value)), CancellationToken.None);

    private ChatToolExecutor Sut(int maxResultCharacters = 16_000) =>
        new(
            [
                new ChatTool(
                    AIFunctionFactory.Create(
                        this.CountAsync,
                        new AIFunctionFactoryOptions { Name = "count", MarshalResult = static (result, _, _) => ValueTask.FromResult(result) }),
                    arguments => $"Counting {arguments["number"]}"),
            ],
            maxResultCharacters,
            Guid.NewGuid(),
            NullLogger.Instance);
}
