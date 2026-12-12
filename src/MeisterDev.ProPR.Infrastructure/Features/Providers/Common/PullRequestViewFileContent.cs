// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     The content of a changed file at one commit, from which the PR view builds the diff of a provider without a patch
///     API: text, binary content, or content that ProPR cannot show with the reason.
/// </summary>
/// <remarks>
///     ProPR reads at most <see cref="MaxBytes" /> and one read buffer of a file, so a large file does not reach the diff
///     builder as a whole. Content with a NUL byte in its first 8,000 bytes is binary, as Git decides it.
/// </remarks>
internal sealed class PullRequestViewFileContent
{
    /// <summary>The largest file of which ProPR builds a diff, the size limit of a diff in the temporary copy.</summary>
    internal const int MaxBytes = (int)PullRequestViewCopyOptions.MaxDiffBytes;

    private const int BinaryProbeBytes = 8000;
    private const int ReadBufferBytes = 81920;
    private const string TooLargeMessage = "The file is larger than 2 MiB, so ProPR shows no diff of it.";

    private PullRequestViewFileContent(string? text, bool isBinary, string? unavailableReason)
    {
        this.Text = text;
        this.IsBinary = isBinary;
        this.UnavailableReason = unavailableReason;
    }

    /// <summary>The side that an added file has at the base and a deleted file has at the head.</summary>
    internal static PullRequestViewFileContent None { get; } = new(string.Empty, false, null);

    /// <summary>The text of the file, or null when the content is binary or unavailable.</summary>
    internal string? Text { get; }

    /// <summary>Whether the content is binary.</summary>
    internal bool IsBinary { get; }

    /// <summary>Why ProPR cannot show the content, as the operator reads it, or null when it can.</summary>
    internal string? UnavailableReason { get; }

    /// <summary>Returns content that ProPR cannot show, with the reason.</summary>
    internal static PullRequestViewFileContent Unavailable(string reason) => new(null, false, reason);

    /// <summary>
    ///     Reads the content of a file from the response of a provider. The read stops after <see cref="MaxBytes" />, and a
    ///     larger file is unavailable as too large.
    /// </summary>
    internal static async Task<PullRequestViewFileContent> ReadAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var content = new MemoryStream();
        var buffer = new byte[ReadBufferBytes];
        int read;
        while (content.Length <= MaxBytes && (read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            content.Write(buffer, 0, read);
        }

        if (StartsWithBinary(content))
        {
            return new PullRequestViewFileContent(null, true, null);
        }

        if (content.Length > MaxBytes)
        {
            return Unavailable(TooLargeMessage);
        }

        content.Position = 0;
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return new PullRequestViewFileContent(await reader.ReadToEndAsync(ct).ConfigureAwait(false), false, null);
    }

    private static bool StartsWithBinary(MemoryStream content) =>
        content.GetBuffer().AsSpan(0, (int)Math.Min(content.Length, BinaryProbeBytes)).Contains((byte)0);
}
