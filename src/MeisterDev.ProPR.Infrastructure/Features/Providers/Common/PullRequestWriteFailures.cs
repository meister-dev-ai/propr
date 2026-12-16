// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Turns the answers and exceptions of the provider calls of a write with a personal token into
///     <see cref="PullRequestWriteException" />.
/// </summary>
/// <remarks>
///     The messages of comment writes hold no provider response text, because a provider can repeat the request body, and
///     the body is the text of the user. A refused merge carries the message of the provider, read with
///     <see cref="ReadMessageAsync" />, because the provider names in it the policy or the approval that blocks the merge.
///     The answer goes back to the user who sent the merge, and no log or audit event holds it.
/// </remarks>
internal static class PullRequestWriteFailures
{
    // A message of the provider that ProPR passes on is cut to this length, because the answer shows it in a dialog.
    private const int MaxMessageLength = 500;

    /// <summary>Checks the personal token with the verifier of the provider and returns its verified context.</summary>
    /// <param name="verify">The verification of the token.</param>
    /// <param name="provider">The name of the provider for the messages.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<T> VerifyTokenAsync<T>(Func<Task<T>> verify, string provider, CancellationToken ct)
    {
        try
        {
            return await verify().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not PullRequestWriteException && !ct.IsCancellationRequested)
        {
            throw PullRequestViewVerificationFailures.Classify(exception) switch
            {
                PullRequestViewReadFailure.Throttled => new PullRequestWriteException(
                    PullRequestWriteFailure.Throttled, $"{provider} limited the requests of the token's account.", innerException: exception),
                PullRequestViewReadFailure.Refused => new PullRequestWriteException(
                    PullRequestWriteFailure.TokenRefused, $"{provider} refused the personal token.", innerException: exception),
                _ => new PullRequestWriteException(
                    PullRequestWriteFailure.Unavailable, $"{provider} could not check the personal token.", innerException: exception),
            };
        }
    }

    /// <summary>Checks the connection of the client with the verifier of the provider and returns its verified context.</summary>
    /// <param name="verify">The verification of the connection.</param>
    /// <param name="provider">The name of the provider for the messages.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<T> VerifyConnectionAsync<T>(Func<Task<T>> verify, string provider, CancellationToken ct)
    {
        try
        {
            return await verify().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not PullRequestWriteException && !ct.IsCancellationRequested)
        {
            throw PullRequestViewVerificationFailures.Classify(exception) == PullRequestViewReadFailure.Throttled
                ? new PullRequestWriteException(
                    PullRequestWriteFailure.Throttled, $"{provider} limited the requests of the connection.", innerException: exception)
                : new PullRequestWriteException(
                    PullRequestWriteFailure.ConnectionUnavailable, $"The source control connection could not be verified with {provider}.",
                    innerException: exception);
        }
    }

    /// <summary>
    ///     Refuses a write whose token belongs to the account of the connection. The PR view and the review pipeline count
    ///     the comments of that account as ProPR's, so the comment of the user would appear as a comment of ProPR.
    /// </summary>
    /// <param name="tokenAccount">The account of the personal token.</param>
    /// <param name="connectionAccounts">The accounts under which the connection writes.</param>
    internal static void ThrowIfSameAccount(string tokenAccount, params string?[] connectionAccounts)
    {
        if (connectionAccounts.Any(account => !string.IsNullOrWhiteSpace(account) &&
                                              string.Equals(account.Trim(), tokenAccount.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.SameAccountAsConnection, "The personal token belongs to the account of the connection.");
        }
    }

    /// <summary>Sends a write request and reports a failed transport as an unconfirmed or an unsent write.</summary>
    /// <param name="send">The request.</param>
    /// <param name="provider">The name of the provider for the messages.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, string provider, CancellationToken ct)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            // The connection was never established, so the provider received nothing.
            throw new PullRequestWriteException(PullRequestWriteFailure.Unavailable, $"ProPR could not reach {provider}.", innerException: exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException ||
                                          (exception is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // The request may have reached the provider before the connection failed or the client timed out.
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"{provider} did not confirm the write.", innerException: exception);
        }
    }

    /// <summary>Throws the failure of an answer that does not confirm the write; returns for a successful answer.</summary>
    /// <param name="response">The answer to the write.</param>
    /// <param name="provider">The name of the provider for the messages.</param>
    /// <param name="action">What the write does, such as "post the comment", for the messages.</param>
    /// <param name="permissionAdvice">The permission that the write needs, for a refusal with 403.</param>
    internal static void ThrowIfFailed(HttpResponseMessage response, string provider, string action, string permissionAdvice)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        // A 503 does not show that the upstream write was rejected, so it stays an unconfirmed write also when it carries
        // Retry-After, as every other 5xx answer does.
        var status = (int)response.StatusCode;
        if (response.StatusCode != HttpStatusCode.ServiceUnavailable && IsThrottled(response))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Throttled, $"{provider} limited the requests of the token's account.", RetryAfter(response), status);
        }

        throw response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new PullRequestWriteException(
                PullRequestWriteFailure.TokenRefused, $"{provider} refused the personal token.", providerStatus: status),
            HttpStatusCode.Forbidden => new PullRequestWriteException(
                PullRequestWriteFailure.TokenPermission,
                $"{provider} refused to {action} with your token (HTTP 403). {permissionAdvice}",
                providerStatus: status),
            HttpStatusCode.NotFound => new PullRequestWriteException(
                PullRequestWriteFailure.NotFound, $"{provider} did not find the target of the write.", providerStatus: status),
            _ when status >= 500 => new PullRequestWriteException(
                PullRequestWriteFailure.Unconfirmed, $"{provider} did not confirm the write (HTTP {Status(status)}).", providerStatus: status),
            _ => new PullRequestWriteException(
                PullRequestWriteFailure.Rejected, $"{provider} refused to {action} (HTTP {Status(status)}).", providerStatus: status),
        };
    }

    /// <summary>
    ///     Throws the failure of an answer to a comment on lines that does not confirm the write; returns for a successful
    ///     answer. A provider answers a position outside the diff, a line that the commit does not hold or a revision it
    ///     cannot resolve with 400, 409, 412 or 422, so these answers become <see cref="PullRequestWriteFailure.AnchorRefused" />.
    ///     Every other answer fails as for <see cref="ThrowIfFailed" />.
    /// </summary>
    /// <param name="response">The answer to the write.</param>
    /// <param name="provider">The name of the provider for the messages.</param>
    /// <param name="permissionAdvice">The permission that the write needs, for a refusal with 403.</param>
    internal static void ThrowIfLineCommentFailed(HttpResponseMessage response, string provider, string permissionAdvice)
    {
        ArgumentNullException.ThrowIfNull(response);
        var status = (int)response.StatusCode;
        if (status is 400 or 409 or 412 or 422)
        {
            throw AnchorRefused(provider, status);
        }

        ThrowIfFailed(response, provider, "post the comment", permissionAdvice);
    }

    /// <summary>The failure of a comment on lines whose position the provider refused.</summary>
    /// <param name="provider">The name of the provider for the message.</param>
    /// <param name="status">The HTTP status of the answer.</param>
    internal static PullRequestWriteException AnchorRefused(string provider, int status) =>
        new(
            PullRequestWriteFailure.AnchorRefused,
            $"{provider} refused the comment on this line (HTTP {Status(status)}). Load the changes again and choose the line.",
            providerStatus: status);

    /// <summary>
    ///     Reads the message of a refused write from the JSON answer of the provider: the <c>message</c> field as a text, or
    ///     the texts of a list or an object in it, as GitLab sends them. An object keeps the name of each property before its
    ///     texts, such as <c>sha: is invalid; squash: is invalid</c>, so the message names the rejected inputs. Returns null for
    ///     an answer without a message.
    /// </summary>
    /// <param name="response">The answer to the write.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<string?> ReadMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("message", out var message))
            {
                return null;
            }

            var text = message.ValueKind switch
            {
                JsonValueKind.String => message.GetString(),
                JsonValueKind.Array => string.Join(
                    " ", message.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())),
                JsonValueKind.Object => string.Join(
                    "; ",
                    message.EnumerateObject()
                        .Select(property => (property.Name, Texts: string.Join(", ", TextsOf(property.Value))))
                        .Where(entry => entry.Texts.Length > 0)
                        .Select(entry => $"{entry.Name}: {entry.Texts}")),
                _ => null,
            };
            text = text?.Trim();
            return string.IsNullOrEmpty(text) ? null : text.Length <= MaxMessageLength ? text : text[..MaxMessageLength] + "…";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The texts of a property of a structured message: a text, or the texts of a list.
    private static IEnumerable<string> TextsOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()?.Trim() is { Length: > 0 } text ? [text] : [],
        JsonValueKind.Array => value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()?.Trim())
            .OfType<string>()
            .Where(text => text.Length > 0),
        _ => [],
    };

    /// <summary>The failure of a write whose successful answer holds no created comment.</summary>
    /// <param name="provider">The name of the provider for the message.</param>
    internal static PullRequestWriteException NoConfirmation(string provider) =>
        new(PullRequestWriteFailure.Unconfirmed, $"{provider} accepted the write but returned no comment.");

    // A rate limit answers 429, or 403 or 503 with Retry-After, or on GitHub and Azure DevOps 403 with no remaining
    // requests.
    private static bool IsThrottled(HttpResponseMessage response) =>
        ProviderThrottleSignal.IsThrottled(response) ||
        (response.StatusCode == HttpStatusCode.Forbidden &&
         response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) &&
         remaining.FirstOrDefault()?.Trim() == "0");

    // The wait from Retry-After, as seconds or as a date, or from the reset time of a GitHub rate limit.
    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            return retryAfter.Delta ?? (retryAfter.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        }

        return response.Headers.TryGetValues("x-ratelimit-reset", out var values) &&
               long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var reset)
            ? DateTimeOffset.FromUnixTimeSeconds(reset) - DateTimeOffset.UtcNow
            : null;
    }

    private static string Status(int status) => status.ToString(CultureInfo.InvariantCulture);
}
