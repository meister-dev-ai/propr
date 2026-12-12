// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Decides whether a user can write on a pull request with a personal token, chooses the token, restores it for the
///     write, and records a refusal of the token by the provider. Comments and pull request actions use the same checks,
///     so both choose the same token for a pull request.
/// </summary>
/// <remarks>
///     <para>
///         ProPR checks in this order, and the first failing step decides the answer: the role of the user in the client,
///         the coverage of the pull request by the client and a connection for a live read, the switch for personal tokens
///         of the tenant that owns the client, a personal token of the user that covers the repository, a covering token of
///         another account than the one with which ProPR posts in the client, and a covering token that the provider did not
///         refuse at its last check.
///     </para>
///     <para>
///         A token covers the pull request when it is stored for the provider, host and organization of the client's
///         scope, when it covers every repository of the organization or its selection holds the repository, and when the
///         provider did not refuse it at its last check. Of several covering tokens, ProPR takes a token whose selection
///         holds the repository before a token for every repository, then the token verified most recently, then the one
///         changed most recently, then the lowest identifier.
///     </para>
/// </remarks>
public sealed class PullRequestWriteAccess(
    PullRequestViewContentService content,
    IPersonalScmCredentialStore credentials,
    ISecretProtectionCodec secretProtection,
    IClientRegistry clients)
{
    /// <summary>Locates the pull request in the client and chooses the connection for a write, as for a live read.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scope of the write, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestViewWriteScope?> LocateAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct) =>
        content.LocateForWriteAsync(clientId, identity, ct);

    /// <summary>Runs the checks of a write that do not depend on what the write changes, and chooses the covering token.</summary>
    /// <param name="userId">The user, or null for a caller without a user account, which holds no personal tokens.</param>
    /// <param name="mayWrite">Whether the caller holds Client user or Client administrator in the client.</param>
    /// <param name="scope">The scope of the write.</param>
    /// <param name="providerSupported">Whether ProPR can carry out the write on the provider of the pull request.</param>
    /// <param name="purpose">What the user writes, which decides the role code and the wording of the refusals.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestWriteCheck> CheckAsync(
        Guid? userId,
        bool mayWrite,
        PullRequestViewWriteScope scope,
        bool providerSupported,
        PullRequestWritePurpose purpose,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var wording = Wording.For(purpose);
        if (!mayWrite)
        {
            return new PullRequestWriteCheck(
                new PullRequestWriteRefusal(
                    wording.RoleCode,
                    $"Your role in {scope.Location.ClientName} allows reading this pull request. {wording.RoleNeed}"),
                null);
        }

        if (scope.Failure is not null || scope.Target is null || !providerSupported)
        {
            return new PullRequestWriteCheck(
                new PullRequestWriteRefusal(
                    PullRequestWriteRefusals.NotLive,
                    scope.Failure == PullRequestViewLiveFailure.NotCovered
                        ? $"{scope.Location.ClientName} does not cover the repository of this pull request, so {wording.NotPossible}."
                        : $"ProPR cannot read this pull request live now, so {wording.NotPossible}."),
                null);
        }

        if (userId is not { } user)
        {
            return new PullRequestWriteCheck(NoTokenRefusal(scope, purpose), null);
        }

        var options = await credentials.ListTargetsAsync([scope.Location.ClientId], ct).ConfigureAwait(false);
        if (!options.PersonalTokensPermitted)
        {
            return new PullRequestWriteCheck(
                new PullRequestWriteRefusal(
                    PullRequestWriteRefusals.PersonalTokensDisabled,
                    $"Your organization does not permit personal source-control tokens, so you can read this pull request but cannot {wording.Cannot}."),
                null);
        }

        var forOrganization = (await credentials.ListAsync(user, ct).ConfigureAwait(false))
            .Where(token => token.Provider == scope.Identity.Provider &&
                            SameHost(token.Provider, token.HostBaseUrl, scope.Identity.HostBaseUrl) &&
                            CoversOrganization(scope, OrganizationKey(token.HostBaseUrl, token.ScopePath)))
            .ToList();
        if (forOrganization.Count == 0)
        {
            return new PullRequestWriteCheck(NoTokenRefusal(scope, purpose), null);
        }

        var covering = forOrganization.Where(token => Covers(token, scope)).ToList();
        if (covering.Count == 0)
        {
            return new PullRequestWriteCheck(
                new PullRequestWriteRefusal(
                    PullRequestWriteRefusals.NoCoveringToken,
                    $"Your token {forOrganization[0].DisplayName} does not cover {RepositoryName(scope)}. Add the repository to its selection to {wording.Verb}."),
                null);
        }

        // The PR view shows the comments of the reviewer account as comments of ProPR, so a token of this account cannot
        // write for a user. The writers compare the account of the connection as well, which only the provider reports.
        var reviewer = await clients
            .GetReviewerIdentityAsync(scope.Location.ClientId, new ProviderHostRef(scope.Identity.Provider, scope.Identity.HostBaseUrl), ct)
            .ConfigureAwait(false);
        var personal = covering
            .Where(token => !string.Equals(token.AccountLogin, reviewer?.Login, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (personal.Count == 0)
        {
            return new PullRequestWriteCheck(SameAccountRefusal(covering[0], scope, purpose), null);
        }

        covering = personal;
        var chosen = covering
            .Where(token => token.LastVerificationError is null)
            .OrderByDescending(token => token.RepositorySelection == PersonalScmRepositorySelection.Selected)
            .ThenByDescending(token => token.LastVerifiedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(token => token.UpdatedAt)
            .ThenBy(token => token.Id)
            .FirstOrDefault();
        if (chosen is null)
        {
            return new PullRequestWriteCheck(
                new PullRequestWriteRefusal(
                    PullRequestWriteRefusals.TokenRefused,
                    $"{ProviderName(scope.Identity.Provider)} refused your token {covering[0].DisplayName} at its last check. Check or replace it in your settings."),
                covering[0]);
        }

        return new PullRequestWriteCheck(null, chosen);
    }

    /// <summary>Restores the chosen token for one write.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="credentialId">The chosen token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored token with the token in plain text, or null when the user deleted the token after the check.</returns>
    public async Task<PullRequestWriteToken?> OpenAsync(Guid userId, Guid credentialId, CancellationToken ct)
    {
        var stored = await credentials.GetAsync(userId, credentialId, ct).ConfigureAwait(false);
        return stored is null
            ? null
            : new PullRequestWriteToken(
                stored,
                new ProviderWriteCredential(secretProtection.Unprotect(stored.ProtectedToken, PersonalScmCredentialService.ProtectionPurpose(userId))));
    }

    /// <summary>
    ///     Records on the stored token that the provider refused it, so the settings show the refusal and the next check
    ///     skips the token, and returns the message for the user.
    /// </summary>
    /// <param name="stored">The token that the provider refused.</param>
    /// <param name="provider">The provider of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<string> RecordRefusedAsync(StoredPersonalScmCredential stored, ScmProvider provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var message = $"{ProviderName(provider)} refused your token {stored.Credential.DisplayName}. Check or replace it in your settings.";
        await credentials.RecordVerificationAsync(
                stored.UserId, stored.Credential.Id, stored.ProtectedToken, PersonalScmVerificationResult.Refused(message), ct)
            .ConfigureAwait(false);
        return message;
    }

    /// <summary>The refusal for a user without a token for the organization of the pull request.</summary>
    /// <param name="scope">The scope of the write.</param>
    /// <param name="purpose">What the user writes.</param>
    public static PullRequestWriteRefusal NoTokenRefusal(PullRequestViewWriteScope scope, PullRequestWritePurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var verb = Wording.For(purpose).Verb;
        return new PullRequestWriteRefusal(
            PullRequestWriteRefusals.NoCoveringToken,
            $"To {verb}, add a source control account for {OrganizationName(scope)} on {HostName(scope.Identity.HostBaseUrl)} in your settings.");
    }

    /// <summary>The refusal for a token of the account with which ProPR posts in the client.</summary>
    /// <param name="token">The token.</param>
    /// <param name="scope">The scope of the write.</param>
    /// <param name="purpose">What the user writes.</param>
    public static PullRequestWriteRefusal SameAccountRefusal(PersonalScmCredentialDto token, PullRequestViewWriteScope scope, PullRequestWritePurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(scope);
        return new PullRequestWriteRefusal(
            PullRequestWriteRefusals.SameAccountAsConnection,
            $"ProPR itself posts with the account {token.AccountLogin} in {scope.Location.ClientName}, and your token {token.DisplayName} uses the same account. Nobody could tell your comments and votes from those of ProPR. To {Wording.For(purpose).Verb}, add a token of another {ProviderName(scope.Identity.Provider)} account.");
    }

    /// <summary>The name of the provider in messages, such as Azure DevOps.</summary>
    /// <param name="provider">The provider family.</param>
    public static string ProviderName(ScmProvider provider) => provider switch
    {
        ScmProvider.AzureDevOps => "Azure DevOps",
        _ => provider.ToString(),
    };

    private static bool Covers(PersonalScmCredentialDto token, PullRequestViewWriteScope scope)
    {
        if (token.RepositorySelection == PersonalScmRepositorySelection.All)
        {
            return true;
        }

        var repositoryIds = new[] { scope.Identity.RepositoryId, scope.Location.RepositoryId }
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToList();
        return token.Repositories.Any(repository => repositoryIds.Any(id =>
            string.Equals(repository.ExternalRepositoryId, id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(repository.ProjectPath, id, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool SameHost(ScmProvider provider, string first, string second) =>
        Uri.TryCreate(first.Trim(), UriKind.Absolute, out _) &&
        Uri.TryCreate(second.Trim(), UriKind.Absolute, out _) &&
        string.Equals(new ProviderHostRef(provider, first).HostBaseUrl, new ProviderHostRef(provider, second).HostBaseUrl, StringComparison.OrdinalIgnoreCase);

    // The organization of a scope, which a scope writes either as an address below the host, such as
    // https://git.example.com/acme or https://dev.azure.com/acme, or as the bare path, such as acme.
    private static string OrganizationKey(string hostBaseUrl, string scopePath)
    {
        var trimmed = scopePath.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var scopeUri))
        {
            return trimmed.Trim('/');
        }

        var path = Uri.UnescapeDataString(scopeUri.AbsolutePath);
        if (Uri.TryCreate(hostBaseUrl.Trim(), UriKind.Absolute, out var hostUri))
        {
            var hostPath = hostUri.AbsolutePath.TrimEnd('/');
            if (hostPath.Length > 0 && path.StartsWith(hostPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                path = path[hostPath.Length..];
            }
        }

        return path.Trim('/');
    }

    // The organization of the pull request in the client. On Azure DevOps the scope coordinate is the address of the
    // organization. On GitHub, GitLab and Forgejo the scope coordinate is the address of the host, and the project
    // coordinate is the owner or group of the organization scope that lists the repository.
    private static string OrganizationOf(PullRequestViewWriteScope scope) =>
        scope.Identity.Provider == ScmProvider.AzureDevOps
            ? OrganizationKey(scope.Identity.HostBaseUrl, scope.Location.ProviderScopePath)
            : scope.Location.ProviderProjectKey.Trim().Trim('/');

    // A token covers the organization of the pull request when both name the same organization. On GitLab a token of a
    // group also covers the subgroups of that group, because GitLab lists the projects of the subgroups with the group,
    // so acme covers acme/platform, and acme-tools stays another group.
    private static bool CoversOrganization(PullRequestViewWriteScope scope, string tokenOrganization)
    {
        var organization = OrganizationOf(scope);
        if (tokenOrganization.Length == 0 || organization.Length == 0)
        {
            return false;
        }

        return string.Equals(organization, tokenOrganization, StringComparison.OrdinalIgnoreCase) ||
               (scope.Identity.Provider == ScmProvider.GitLab &&
                organization.StartsWith(tokenOrganization + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static string OrganizationName(PullRequestViewWriteScope scope) =>
        OrganizationOf(scope) is { Length: > 0 } organization ? organization : scope.Location.ProviderScopePath;

    // The repository as the UI shows it, such as acme/shop. The identity can carry a number, such as the project id of
    // GitLab or the repository id of Azure DevOps, which a user cannot recognize.
    private static string RepositoryName(PullRequestViewWriteScope scope) =>
        string.IsNullOrWhiteSpace(scope.Location.RepositoryPath) ? scope.Identity.RepositoryId.Trim() : scope.Location.RepositoryPath.Trim();

    private static string HostName(string hostBaseUrl) =>
        Uri.TryCreate(hostBaseUrl.Trim(), UriKind.Absolute, out var uri) ? uri.Authority : hostBaseUrl;

    // The parts of the refusal messages that name what the user wants to do.
    private sealed record Wording(string RoleCode, string RoleNeed, string NotPossible, string Cannot, string Verb)
    {
        private static readonly Wording Comment = new(
            PullRequestCommentRefusals.CommentRole,
            "Commenting needs the role Client user.",
            "commenting is not possible",
            "comment",
            "comment");

        private static readonly Wording Action = new(
            PullRequestActionRefusals.ActionRole,
            "Voting and changing it need the role Client user.",
            "voting and changing it are not possible",
            "vote on it or change it",
            "vote on and change pull requests");

        public static Wording For(PullRequestWritePurpose purpose) => purpose == PullRequestWritePurpose.Action ? Action : Comment;
    }
}
