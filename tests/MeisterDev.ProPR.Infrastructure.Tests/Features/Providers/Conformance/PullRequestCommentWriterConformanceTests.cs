// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The writes of <see cref="IPullRequestCommentWriter" />.</summary>
public enum CommentWrite
{
    PostGeneral = 0,
    PostOnLine,
    ReplyInGeneralThread,
    ReplyInFileThread,
    Resolve,
    Reopen,
    EditInGeneralThread,
    EditInFileThread,
    DeleteInGeneralThread,
    DeleteInFileThread,
}

/// <summary>
///     The cases of <see cref="IPullRequestCommentWriter" />: the text of the user reaches the platform unchanged under the
///     account of the user, every answer of the platform maps to the documented failure, and the capabilities describe what the
///     writer does.
/// </summary>
public abstract class PullRequestCommentWriterConformanceTests : PullRequestWriterConformanceTests<IPullRequestCommentWriter, CommentWrite>
{
    /// <summary>A text whose characters need escaping in JSON, in a form and in HTML, with space at its start and its end.</summary>
    private const string Text = "  Größe & Preis: \"50 %\" + <b>1</b>\r\n\r\n> quoted\n";

    private const string UnknownStatus = "unknown";

    private static readonly CommentWrite[] CreatingWrites =
        [CommentWrite.PostGeneral, CommentWrite.PostOnLine, CommentWrite.ReplyInGeneralThread, CommentWrite.ReplyInFileThread];

    /// <summary>The writes with a text.</summary>
    protected IEnumerable<object> WritesWithText => [.. CreatingWrites, CommentWrite.EditInGeneralThread, CommentWrite.EditInFileThread];

    /// <summary>The writes that create a comment.</summary>
    protected IEnumerable<object> Creations => CreatingWrites.Cast<object>();

    /// <summary>Every status name of the PR view and a name that no platform has.</summary>
    protected IEnumerable<object> StatusNames => PullRequestThreadStatuses.All.Append(UnknownStatus);

    /// <summary>Every kind of thread.</summary>
    protected IEnumerable<object> ThreadKinds => Enum.GetValues<PullRequestViewThreadKind>().Cast<object>();

    /// <summary>The key of the thread that holds a created comment, or null when only the next read of the conversation gives it.</summary>
    /// <param name="write">The write that created the comment.</param>
    private protected abstract string? ThreadKeyOf(CommentWrite write);

    /// <summary>
    ///     Whether a reply in a general thread is a new comment that quotes the answered one. A platform without replies to such a
    ///     comment needs this form.
    /// </summary>
    private protected virtual bool QuotesInGeneralThreads => false;

    /// <inheritdoc />
    private protected override IEnumerable<KeyValuePair<string, WriteOutcome>> OtherDocumentedOutcomes
    {
        get
        {
            var capabilities = this.Subject.Capabilities;
            return
            [
                .. this.StatusNames.Cast<string>().Select(status => Offered(StatusCase(status), capabilities.Statuses.Contains(status))),
                .. Enum.GetValues<PullRequestViewThreadKind>().Select(kind => Offered(EditCase(kind), capabilities.EditableKinds.Contains(kind))),
                .. Enum.GetValues<PullRequestViewThreadKind>().Select(kind => Offered(DeletionCase(kind), capabilities.DeletableKinds.Contains(kind))),
            ];
        }
    }

    /// <summary>A platform without an API for the status of a thread offers no status, and the capabilities hold the reason.</summary>
    [Fact]
    public void TheCapabilities_HoldTheOfferedWrites()
    {
        var capabilities = this.Subject.Capabilities;

        Assert.Equal(this.Platform.Target.Provider, this.Subject.Provider);
        Assert.Equal(this.Offers(CommentWrite.Resolve), capabilities.Statuses.Contains(PullRequestThreadStatuses.Fixed));
        Assert.Equal(this.Offers(CommentWrite.Reopen), capabilities.Statuses.Contains(PullRequestThreadStatuses.Active));
        Assert.Equal(capabilities.Statuses.Count == 0, capabilities.StatusNote is not null);
        Assert.Equal(this.Offers(CommentWrite.EditInGeneralThread), capabilities.EditableKinds.Contains(PullRequestViewThreadKind.General));
        Assert.Equal(this.Offers(CommentWrite.EditInFileThread), capabilities.EditableKinds.Contains(PullRequestViewThreadKind.File));
        Assert.Equal(this.Offers(CommentWrite.DeleteInGeneralThread), capabilities.DeletableKinds.Contains(PullRequestViewThreadKind.General));
        Assert.Equal(this.Offers(CommentWrite.DeleteInFileThread), capabilities.DeletableKinds.Contains(PullRequestViewThreadKind.File));
    }

    /// <summary>The platform receives the text of the user as it is, without a marker and without a change of its spaces.</summary>
    [Theory]
    [SuiteData(nameof(WritesWithText))]
    public async Task ATextOfTheUser_IsSentUnchanged(CommentWrite write)
    {
        await this.RunAsync(write, PlatformAnswer.Done);

        var expected = write == CommentWrite.ReplyInGeneralThread && this.QuotesInGeneralThreads ? $"> {ScriptedPlatform.ExistingText}\n\n{Text}" : Text;
        Assert.Contains(expected, Assert.Single(this.Platform.Writes).Texts);
    }

    /// <summary>The PR view finds the created comment by the id of the platform and by the key of its thread.</summary>
    [Theory]
    [SuiteData(nameof(Creations))]
    public async Task ACreatedComment_IsReturnedWithItsIdAndTheKeyOfItsThread(CommentWrite write)
    {
        this.Platform.Script(PlatformAnswer.Done, () => this.AnswerTo(write, PlatformAnswer.Done));

        var written = await this.WriteAsync(write);

        Assert.Equal(new PullRequestCommentWritten($"{ScriptedPlatform.CreatedId}", this.ThreadKeyOf(write)), written);
    }

    /// <summary>The writer sets every status of its capabilities and refuses every other name before it sends a write.</summary>
    [Theory]
    [SuiteData(nameof(StatusNames))]
    public async Task AStatus_IsSetOnlyWhenTheCapabilitiesHoldIt(string status)
    {
        var resolves = status is not (PullRequestThreadStatuses.Active or PullRequestThreadStatuses.Pending);
        this.Platform.Script(PlatformAnswer.Done, () => this.AnswerTo(resolves ? CommentWrite.Resolve : CommentWrite.Reopen, PlatformAnswer.Done));

        this.AssertOutcome(StatusCase(status), await this.ObserveAsync(() => this.SetStatusAsync(status)));
    }

    /// <summary>The writer edits comments in the kinds of thread of its capabilities and refuses every other kind before it sends a write.</summary>
    [Theory]
    [SuiteData(nameof(ThreadKinds))]
    public async Task AnEdit_IsSentOnlyInTheKindsOfThreadOfTheCapabilities(PullRequestViewThreadKind kind)
    {
        this.Platform.Script(PlatformAnswer.Done, () => this.AnswerTo(CommentWrite.EditInGeneralThread, PlatformAnswer.Done));

        this.AssertOutcome(EditCase(kind), await this.ObserveAsync(() => this.EditAsync(kind)));
    }

    /// <summary>The writer deletes comments in the kinds of thread of its capabilities and refuses every other kind before it sends a write.</summary>
    [Theory]
    [SuiteData(nameof(ThreadKinds))]
    public async Task ADeletion_IsSentOnlyInTheKindsOfThreadOfTheCapabilities(PullRequestViewThreadKind kind)
    {
        this.Platform.Script(PlatformAnswer.Done, () => this.AnswerTo(CommentWrite.DeleteInGeneralThread, PlatformAnswer.Done));

        this.AssertOutcome(DeletionCase(kind), await this.ObserveAsync(() => this.DeleteAsync(kind)));
    }

    /// <summary>The name of the case of a status.</summary>
    private protected static string StatusCase(string status) => $"Status {status}";

    /// <summary>The difference of a platform that only resolves and reopens a thread, for the other status names of the PR view.</summary>
    private protected static OutcomeDifference OtherStatusesResolveOrReopen => new(
        [.. PullRequestThreadStatuses.All.Except(PullRequestThreadStatuses.ResolveOrReopen).Select(StatusCase)],
        WriteOutcome.Done,
        "The documentation of the status names states that pending reopens a thread and every other name resolves it on a platform without further statuses.");

    /// <summary>The deviation of a platform that only resolves and reopens a thread, for a name that the PR view does not have.</summary>
    private protected static OutcomeDifference UnknownStatusResolves => new(
        [StatusCase(UnknownStatus)],
        WriteOutcome.Done,
        "The writer resolves the thread for a name that it does not know. The API and the chat accept only the names of the PR view, so the user sees no effect.");

    /// <summary>The deviation of a writer that does not check the kind of the thread.</summary>
    /// <param name="cases">The cases of the kinds that the capabilities do not hold.</param>
    private protected static OutcomeDifference KindIsNotChecked(params string[] cases) => new(
        cases,
        WriteOutcome.Done,
        "The writer does not check the kind of the thread. The comment service checks it before it calls the writer, so the user sees no effect.");

    /// <summary>The name of the case of an edit in a kind of thread.</summary>
    private protected static string EditCase(PullRequestViewThreadKind kind) => $"Edit in a thread of the kind {kind}";

    /// <summary>The name of the case of a deletion in a kind of thread.</summary>
    private protected static string DeletionCase(PullRequestViewThreadKind kind) => $"Deletion in a thread of the kind {kind}";

    /// <inheritdoc />
    private protected override bool Offers(CommentWrite write) => true;

    /// <inheritdoc />
    private protected override WriteOutcome? DocumentedOutcome(CommentWrite write, PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.RefusedRequest => WriteOutcome.Failed(
            write == CommentWrite.PostOnLine ? PullRequestWriteFailure.AnchorRefused : PullRequestWriteFailure.Rejected),

        // The platforms answer an edit and a deletion with a success status only after the change, so these writes need no
        // further confirmation.
        PlatformAnswer.NoConfirmation when CreatingWrites.Contains(write) || write is CommentWrite.Resolve or CommentWrite.Reopen =>
            WriteOutcome.Failed(PullRequestWriteFailure.Unconfirmed),
        _ => base.DocumentedOutcome(write, answer),
    };

    /// <inheritdoc />
    private protected override async Task<bool> CallAsync(CommentWrite write, PlatformAnswer answer)
    {
        await this.WriteAsync(write);
        return false;
    }

    private static KeyValuePair<string, WriteOutcome> Offered(string name, bool offered) =>
        KeyValuePair.Create(name, offered ? WriteOutcome.Done : WriteOutcome.NotSent(PullRequestWriteFailure.Rejected));

    private async Task<PullRequestCommentWritten?> WriteAsync(CommentWrite write)
    {
        switch (write)
        {
            case CommentWrite.PostGeneral:
                return await this.Subject.PostGeneralAsync(this.Platform.Target, Credential(), Text, CancellationToken.None);
            case CommentWrite.PostOnLine:
                var revision = new PullRequestViewRevision(ScriptedPlatform.Head, ScriptedPlatform.Base, 3);
                var anchor = new PullRequestLineAnchor(
                    revision, ScriptedPlatform.ChangedFile, null, ChangeType.Edit, PullRequestDiffSide.New, 12, null, null, null, null);
                return await this.Subject.PostFileThreadAsync(this.Platform.Target, Credential(), anchor, Text, CancellationToken.None);
            case CommentWrite.ReplyInGeneralThread or CommentWrite.ReplyInFileThread:
                var thread = this.Platform.Thread(write == CommentWrite.ReplyInFileThread ? PullRequestViewThreadKind.File : PullRequestViewThreadKind.General);
                return await this.Subject.ReplyAsync(this.Platform.Target, Credential(), thread, Text, CancellationToken.None);
            case CommentWrite.Resolve or CommentWrite.Reopen:
                await this.SetStatusAsync(write == CommentWrite.Resolve ? PullRequestThreadStatuses.Fixed : PullRequestThreadStatuses.Active);
                return null;
            case CommentWrite.EditInGeneralThread or CommentWrite.EditInFileThread:
                await this.EditAsync(write == CommentWrite.EditInFileThread ? PullRequestViewThreadKind.File : PullRequestViewThreadKind.General);
                return null;
            default:
                await this.DeleteAsync(write == CommentWrite.DeleteInFileThread ? PullRequestViewThreadKind.File : PullRequestViewThreadKind.General);
                return null;
        }
    }

    private static ProviderWriteCredential Credential() => new(ScriptedPlatform.PersonalToken);

    private async Task<bool> SetStatusAsync(string status)
    {
        await this.Subject.SetStatusAsync(
            this.Platform.Target, Credential(), this.Platform.Thread(PullRequestViewThreadKind.File), status, CancellationToken.None);
        return false;
    }

    private async Task<bool> EditAsync(PullRequestViewThreadKind kind)
    {
        var thread = this.Platform.Thread(kind);
        await this.Subject.EditAsync(this.Platform.Target, Credential(), thread, thread.Comments[0], Text, CancellationToken.None);
        return false;
    }

    private async Task<bool> DeleteAsync(PullRequestViewThreadKind kind)
    {
        var thread = this.Platform.Thread(kind);
        await this.Subject.DeleteAsync(this.Platform.Target, Credential(), thread, thread.Comments[0], CancellationToken.None);
        return false;
    }
}
