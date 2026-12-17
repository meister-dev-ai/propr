// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The cases that the writers of comments and of actions share: every write is run against every answer of the platform.</summary>
/// <remarks>
///     <para>
///         <see cref="DocumentedOutcome" /> holds the outcome that the interface documents for a write and an answer, which is the
///         expectation on every platform. A derived class lists its exceptions in three properties, each with a reason:
///         <see cref="MissingAnswers" /> for an answer that the platform never gives, <see cref="DesignDifferences" /> for an
///         intended difference, and <see cref="KnownDeviations" /> for an outcome that contradicts the documentation and that the
///         product does not correct yet.
///     </para>
///     <para>
///         The cases of a known deviation check the actual outcome, and they fail as soon as the outcome is the documented one. The
///         entry then has to be removed, so the lists describe the product as it is.
///     </para>
/// </remarks>
/// <typeparam name="TContract">The interface of the writer.</typeparam>
/// <typeparam name="TWrite">The writes of the interface.</typeparam>
public abstract class PullRequestWriterConformanceTests<TContract, TWrite> : ProviderConformanceTests<TContract>
    where TContract : class
    where TWrite : struct, Enum
{
    /// <summary>The writes that the platform offers, which are the rows of the theories over the writes.</summary>
    protected IEnumerable<object> Writes => this.OfferedWrites.Cast<object>();

    /// <summary>Every offered write with every answer that the platform gives to it.</summary>
    protected IEnumerable<object[]> WritesAndAnswers =>
        from answer in Enum.GetValues<PlatformAnswer>()
        from write in this.OfferedWrites
        where this.DocumentedOutcome(write, answer) is not null
        where !this.MissingAnswers.Any(missing => missing.Cases.Contains(CaseName(write, answer)))
        select new object[] { write, answer };

    /// <summary>The platform with its scripted answers.</summary>
    private protected abstract ScriptedPlatform Platform { get; }

    /// <summary>The writes that the platform offers.</summary>
    private protected IReadOnlyList<TWrite> OfferedWrites => [.. Enum.GetValues<TWrite>().Where(this.Offers)];

    /// <summary>The deviation of a limit in the check of the account, which every writer reports without the time to wait.</summary>
    private protected OutcomeDifference LimitAtCheckWithoutTheWait => new(
        Cases(this.OfferedWrites, PlatformAnswer.RateLimitAtCheck),
        WriteOutcome.NotSent(PullRequestWriteFailure.Throttled),
        "The check of the account reports a limit as an exception without the time to wait. The user reads the default of one minute.");

    /// <summary>Answers that the platform never gives.</summary>
    private protected virtual IReadOnlyList<MissingAnswer> MissingAnswers => [];

    /// <summary>Outcomes that differ from the documented ones because the platform works in another way.</summary>
    private protected virtual IReadOnlyList<OutcomeDifference> DesignDifferences => [];

    /// <summary>Outcomes that contradict the documentation of the interface.</summary>
    private protected virtual IReadOnlyList<OutcomeDifference> KnownDeviations => [];

    /// <summary>The documented outcomes of the cases outside the pairs of writes and answers, by the name of the case.</summary>
    private protected virtual IEnumerable<KeyValuePair<string, WriteOutcome>> OtherDocumentedOutcomes => [];

    /// <summary>Whether the platform offers the write. The capabilities of the writer have to state the same.</summary>
    /// <param name="write">The write.</param>
    private protected abstract bool Offers(TWrite write);

    /// <summary>The answer of the platform to the write request, in the format of the platform.</summary>
    /// <param name="write">The write.</param>
    /// <param name="answer">The answer.</param>
    private protected abstract HttpResponseMessage AnswerTo(TWrite write, PlatformAnswer answer);

    /// <summary>Calls the method of the interface for the write and returns whether the writer reported the write as queued.</summary>
    /// <param name="write">The write.</param>
    /// <param name="answer">The answer that the platform will give, for arguments that depend on it.</param>
    private protected abstract Task<bool> CallAsync(TWrite write, PlatformAnswer answer);

    /// <summary>
    ///     The outcome that the interface documents for every provider, or null when the documentation makes no statement about the
    ///     answer for this write.
    /// </summary>
    /// <param name="write">The write.</param>
    /// <param name="answer">The answer of the platform.</param>
    private protected virtual WriteOutcome? DocumentedOutcome(TWrite write, PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.Done => WriteOutcome.Done,
        PlatformAnswer.SameAccount => WriteOutcome.NotSent(PullRequestWriteFailure.SameAccountAsConnection),
        PlatformAnswer.TokenRefusedAtCheck => WriteOutcome.NotSent(PullRequestWriteFailure.TokenRefused),
        PlatformAnswer.RateLimitAtCheck => WriteOutcome.NotSent(PullRequestWriteFailure.Throttled) with { NamesTheWait = true },
        PlatformAnswer.FailureAtCheck => WriteOutcome.NotSent(PullRequestWriteFailure.Unavailable),
        PlatformAnswer.ConnectionRefused => WriteOutcome.NotSent(PullRequestWriteFailure.ConnectionUnavailable),
        PlatformAnswer.RefusedToken => WriteOutcome.Failed(PullRequestWriteFailure.TokenRefused),
        PlatformAnswer.MissingPermission => WriteOutcome.Failed(PullRequestWriteFailure.TokenPermission),
        PlatformAnswer.MissingObject => WriteOutcome.Failed(PullRequestWriteFailure.NotFound),
        PlatformAnswer.RateLimit => WriteOutcome.Failed(PullRequestWriteFailure.Throttled) with { NamesTheWait = true },
        PlatformAnswer.InternalFailure or PlatformAnswer.GatewayFailure or PlatformAnswer.LostAnswer or PlatformAnswer.NoAnswerInTime =>
            WriteOutcome.Failed(PullRequestWriteFailure.Unconfirmed),
        PlatformAnswer.Unreachable => WriteOutcome.NotSent(PullRequestWriteFailure.Unavailable),
        _ => null,
    };

    /// <summary>Each answer of the platform maps to the documented failure, and the platform receives each write at most once.</summary>
    [Theory]
    [SuiteData(nameof(WritesAndAnswers))]
    public async Task AnAnswerOfThePlatform_HasTheDocumentedOutcome(TWrite write, PlatformAnswer answer) =>
        this.AssertOutcome(CaseName(write, answer), await this.RunAsync(write, answer));

    /// <summary>The platform attributes the write to the user, because the write request carries the personal token.</summary>
    [Theory]
    [SuiteData(nameof(Writes))]
    public async Task AWrite_CarriesThePersonalToken(TWrite write)
    {
        await this.RunAsync(write, PlatformAnswer.Done);

        Assert.Equal(ScriptedPlatform.PersonalToken, Assert.Single(this.Platform.Writes).Token);
    }

    /// <summary>An entry of the three lists that concerns no case, or that states the documented outcome, is not needed.</summary>
    [Fact]
    public void EveryListedDifference_ConcernsACaseOfTheSuite()
    {
        var documented = this.DocumentedOutcomes();
        var missing = this.MissingAnswers.SelectMany(entry => entry.Cases).ToList();
        Assert.Empty(missing.Except(documented.Keys));
        foreach (var name in missing)
        {
            documented.Remove(name);
        }

        Assert.All(
            this.DesignDifferences.Concat(this.KnownDeviations),
            entry => Assert.All(entry.Cases, name => Assert.NotEqual(documented[name], entry.Outcome)));
    }

    /// <summary>The name of the case of a write and an answer, as the lists of the derived classes use it.</summary>
    private protected static string CaseName(TWrite write, PlatformAnswer answer) => $"{write}: {answer}";

    /// <summary>The names of the cases of each of the writes with each of the answers.</summary>
    private protected static IReadOnlyList<string> Cases(IEnumerable<TWrite> writes, params PlatformAnswer[] answers) =>
        [.. writes.SelectMany(write => answers.Select(answer => CaseName(write, answer)))];

    /// <summary>Runs the write against the answer and returns its outcome.</summary>
    /// <param name="write">The write.</param>
    /// <param name="answer">The answer of the platform.</param>
    private protected Task<WriteOutcome> RunAsync(TWrite write, PlatformAnswer answer)
    {
        // A write that a writer sends despite a failed check of the accounts succeeds, so the case fails with a received write.
        var failsBefore = answer is PlatformAnswer.SameAccount or PlatformAnswer.TokenRefusedAtCheck or PlatformAnswer.RateLimitAtCheck or
            PlatformAnswer.FailureAtCheck or PlatformAnswer.ConnectionRefused;
        this.Platform.Script(answer, () => this.AnswerTo(write, failsBefore ? PlatformAnswer.Done : answer));
        return this.ObserveAsync(() => this.CallAsync(write, answer));
    }

    /// <summary>Runs a call of the writer and returns its outcome. An exception of another type than the documented one fails the case.</summary>
    /// <param name="call">The call, which returns whether the writer reported the write as queued.</param>
    private protected async Task<WriteOutcome> ObserveAsync(Func<Task<bool>> call)
    {
        try
        {
            var queued = await call();
            return new WriteOutcome(null, this.Platform.Writes.Count, Queued: queued);
        }
        catch (PullRequestWriteException failure)
        {
            return new WriteOutcome(failure.Failure, this.Platform.Writes.Count, ScriptedPlatform.HasTheRequestedWait(failure.RetryAfter));
        }
    }

    /// <summary>Compares an outcome with the documented one, or with the one that the derived class lists for the case.</summary>
    /// <param name="name">The name of the case.</param>
    /// <param name="actual">The outcome.</param>
    private protected void AssertOutcome(string name, WriteOutcome actual)
    {
        var expected = this.DesignDifferences.FirstOrDefault(entry => entry.Cases.Contains(name))?.Outcome ?? this.DocumentedOutcomes()[name];
        if (this.KnownDeviations.FirstOrDefault(entry => entry.Cases.Contains(name)) is { } deviation)
        {
            Assert.True(
                actual != expected,
                $"The case \"{name}\" has the documented outcome now. Remove it from the known deviations of {this.GetType().Name}: {deviation.Reason}");
            expected = deviation.Outcome;
        }

        Assert.Equal(expected, actual);
    }

    private Dictionary<string, WriteOutcome> DocumentedOutcomes() => new(
        this.OtherDocumentedOutcomes.Concat(
            from write in this.OfferedWrites
            from answer in Enum.GetValues<PlatformAnswer>()
            let outcome = this.DocumentedOutcome(write, answer)
            where outcome is not null
            select KeyValuePair.Create(CaseName(write, answer), outcome)));
}
