// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net.Sockets;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PersonalScmCredentials;

/// <summary>Stores, checks and changes the personal source-control tokens of users.</summary>
/// <remarks>
///     A user stores a token only for a host and organization that one of the user's clients covers, in a tenant
///     that permits personal tokens. ProPR does not work on data that no client governs, and the rule also keeps a
///     user from making ProPR send requests to an address that no administrator configured. ProPR protects every
///     token with Data Protection under a purpose that contains the user's identifier, so a token can only be
///     restored for the user who stored it.
/// </remarks>
public sealed class PersonalScmCredentialService(
    IPersonalScmCredentialStore store,
    IEnumerable<IPersonalScmTokenProbe> probes,
    ISecretProtectionCodec secretProtection,
    IUserAccountAuditLog auditLog,
    TimeProvider timeProvider)
{
    private const int MaximumDisplayNameLength = 128;
    private const int MaximumTokenLength = 4096;

    /// <summary>Returns the Data Protection purpose under which ProPR protects the tokens of one user.</summary>
    /// <param name="userId">The user who owns the tokens.</param>
    public static string ProtectionPurpose(Guid userId) => $"UserScmCredential:{userId:D}";

    /// <summary>Lists the hosts and organizations for which the user may store tokens.</summary>
    /// <param name="clientIds">The clients the user can access, or null for every client (a platform administrator).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PersonalScmCredentialOptions> GetOptionsAsync(IReadOnlyCollection<Guid>? clientIds, CancellationToken ct) =>
        store.ListTargetsAsync(clientIds, ct);

    /// <summary>Lists the tokens of the user.</summary>
    public Task<IReadOnlyList<PersonalScmCredentialDto>> ListAsync(Guid userId, CancellationToken ct) => store.ListAsync(userId, ct);

    /// <summary>Checks a token that the user has not stored yet against a permitted host and organization.</summary>
    /// <param name="clientIds">The clients the user can access, or null for every client (a platform administrator).</param>
    /// <param name="provider">The provider family of the host.</param>
    /// <param name="hostBaseUrl">The address of the host.</param>
    /// <param name="scopePath">The organization.</param>
    /// <param name="token">The token to check.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PersonalScmCredentialException">The target is not permitted, or the provider refused the token.</exception>
    public async Task<PersonalScmTokenCheck> CheckAsync(
        IReadOnlyCollection<Guid>? clientIds,
        ScmProvider provider,
        string hostBaseUrl,
        string scopePath,
        string token,
        CancellationToken ct)
    {
        var (host, scope) = await this.ResolveTargetAsync(clientIds, provider, hostBaseUrl, scopePath, ct).ConfigureAwait(false);
        return await this.ProbeAsync(host, scope, RequireToken(token), ct).ConfigureAwait(false);
    }

    /// <summary>Checks a token and stores it for the user when the provider accepts it.</summary>
    /// <param name="userId">The user who stores the token.</param>
    /// <param name="clientIds">The clients the user can access, or null for every client (a platform administrator).</param>
    /// <param name="request">The token and its coverage.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PersonalScmCredentialException">
    ///     The target is not permitted, the provider refused the token, or the selection names a repository the token
    ///     does not reach.
    /// </exception>
    public async Task<PersonalScmCredentialDto> CreateAsync(
        Guid userId,
        IReadOnlyCollection<Guid>? clientIds,
        PersonalScmCredentialCreateRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var displayName = RequireDisplayName(request.DisplayName);
        RequireSelection(request.RepositorySelection);
        var token = RequireToken(request.Token);
        var (host, scope) = await this.ResolveTargetAsync(clientIds, request.Provider, request.HostBaseUrl, request.ScopePath, ct)
            .ConfigureAwait(false);
        var check = await this.ProbeAsync(host, scope, token, ct).ConfigureAwait(false);
        var repositories = SelectRepositories(request.RepositorySelection, request.RepositoryIds, check);

        var now = timeProvider.GetUtcNow();
        var credential = new PersonalScmCredentialDto(
            Guid.NewGuid(),
            host.Provider,
            host.HostBaseUrl,
            scope,
            displayName,
            check.AccountLogin,
            request.RepositorySelection,
            repositories,
            now,
            now,
            now,
            null);

        await store.AddAsync(
                new StoredPersonalScmCredential(userId, credential, secretProtection.Protect(token, ProtectionPurpose(userId))),
                ct)
            .ConfigureAwait(false);
        auditLog.PersonalScmTokenStored(userId, credential.Id, host.Provider.ToString(), host.HostBaseUrl, scope, false);
        return credential;
    }

    /// <summary>Changes the label and coverage of a stored token and, when the request carries one, replaces the token.</summary>
    /// <param name="userId">The user who owns the token.</param>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="request">The new label, coverage and optional replacement token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PersonalScmCredentialException">
    ///     The user has no such token, the provider refused the token, or the selection names a repository the token
    ///     does not reach.
    /// </exception>
    /// <remarks>
    ///     A changed selection is checked against the repositories that the token reaches, so ProPR asks the provider
    ///     with the stored or the replacement token on every change.
    /// </remarks>
    public async Task<PersonalScmCredentialDto> UpdateAsync(
        Guid userId,
        IReadOnlyCollection<Guid>? clientIds,
        Guid credentialId,
        PersonalScmCredentialUpdateRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var displayName = RequireDisplayName(request.DisplayName);
        RequireSelection(request.RepositorySelection);
        var stored = await this.RequireStoredAsync(userId, credentialId, ct).ConfigureAwait(false);
        var replacement = request.Token is null ? null : RequireToken(request.Token);
        var host = await this.RequireStillPermittedAsync(clientIds, stored, ct).ConfigureAwait(false);
        var token = replacement ?? this.Restore(stored);
        var check = await this.ProbeAsync(host, stored.Credential.ScopePath, token, ct).ConfigureAwait(false);
        var repositories = SelectRepositories(request.RepositorySelection, request.RepositoryIds, check);

        var now = timeProvider.GetUtcNow();
        var updated = stored.Credential with
        {
            DisplayName = displayName,
            AccountLogin = check.AccountLogin,
            RepositorySelection = request.RepositorySelection,
            Repositories = repositories,
            UpdatedAt = now,
            LastVerifiedAt = now,
            LastVerificationError = null,
        };

        // The account and the repositories come from the check of the token that the update started from. The store
        // refuses the change when another request replaced that token in the meantime.
        var protectedToken = replacement is null ? null : secretProtection.Protect(replacement, ProtectionPurpose(userId));
        switch (await store.UpdateAsync(userId, updated, stored.ProtectedToken, protectedToken, ct).ConfigureAwait(false))
        {
            case PersonalScmCredentialUpdateResult.NotFound:
                throw NotFound();
            case PersonalScmCredentialUpdateResult.TokenChanged:
                throw new PersonalScmCredentialException(
                    PersonalScmCredentialFailure.Conflict,
                    "The token was replaced while ProPR checked it, so the change was not saved. Check the token again and save the change.");
        }

        if (replacement is not null)
        {
            auditLog.PersonalScmTokenStored(userId, credentialId, host.Provider.ToString(), host.HostBaseUrl, updated.ScopePath, true);
        }

        return updated;
    }

    /// <summary>Asks the provider again whether it accepts a stored token, and records the answer.</summary>
    /// <param name="userId">The user who owns the token.</param>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored token with the result of the verification.</returns>
    /// <remarks>
    ///     The verification writes only its own result. A label or repository selection that the user saved while the
    ///     provider answered stays as saved, and the returned token shows it.
    /// </remarks>
    /// <exception cref="PersonalScmCredentialException">
    ///     The user has no such token, none of the user's clients still permits a token for its organization, or ProPR
    ///     could not reach the host. A host that could not be reached leaves the stored token as it is.
    /// </exception>
    public async Task<PersonalScmCredentialDto> VerifyAsync(
        Guid userId,
        IReadOnlyCollection<Guid>? clientIds,
        Guid credentialId,
        CancellationToken ct)
    {
        var stored = await this.RequireStoredAsync(userId, credentialId, ct).ConfigureAwait(false);
        var host = await this.RequireStillPermittedAsync(clientIds, stored, ct).ConfigureAwait(false);
        PersonalScmVerificationResult result;
        try
        {
            var check = await this.ProbeAsync(host, stored.Credential.ScopePath, this.Restore(stored), ct).ConfigureAwait(false);
            result = PersonalScmVerificationResult.Accepted(check.AccountLogin, timeProvider.GetUtcNow());
        }
        catch (PersonalScmCredentialException ex) when (ex.Failure == PersonalScmCredentialFailure.TokenRejected)
        {
            result = PersonalScmVerificationResult.Refused(ex.Message);
        }

        // The store skips the result when the user replaced the token while the check ran; the replacement was
        // checked when it was saved.
        await store.RecordVerificationAsync(userId, credentialId, stored.ProtectedToken, result, ct).ConfigureAwait(false);
        var current = await this.RequireStoredAsync(userId, credentialId, ct).ConfigureAwait(false);
        return current.Credential;
    }

    /// <summary>Lists the repositories of the organization that a stored token reaches.</summary>
    /// <exception cref="PersonalScmCredentialException">
    ///     The user has no such token, none of the user's clients still permits a token for its organization, or the
    ///     provider refused the token.
    /// </exception>
    public async Task<PersonalScmTokenCheck> ListRepositoriesAsync(
        Guid userId,
        IReadOnlyCollection<Guid>? clientIds,
        Guid credentialId,
        CancellationToken ct)
    {
        var stored = await this.RequireStoredAsync(userId, credentialId, ct).ConfigureAwait(false);
        var host = await this.RequireStillPermittedAsync(clientIds, stored, ct).ConfigureAwait(false);
        return await this.ProbeAsync(host, stored.Credential.ScopePath, this.Restore(stored), ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a stored token.</summary>
    /// <exception cref="PersonalScmCredentialException">The user has no such token.</exception>
    public async Task DeleteAsync(Guid userId, Guid credentialId, CancellationToken ct)
    {
        if (!await store.DeleteAsync(userId, credentialId, ct).ConfigureAwait(false))
        {
            throw NotFound();
        }

        auditLog.PersonalScmTokenDeleted(userId, credentialId);
    }

    private async Task<(ProviderHostRef Host, string Scope)> ResolveTargetAsync(
        IReadOnlyCollection<Guid>? clientIds,
        ScmProvider provider,
        string hostBaseUrl,
        string scopePath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hostBaseUrl) || string.IsNullOrWhiteSpace(scopePath))
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.InvalidRequest,
                "Select the host and the organization of the token.");
        }

        ProviderHostRef host;
        try
        {
            host = new ProviderHostRef(provider, hostBaseUrl.Trim());
        }
        catch (ArgumentException)
        {
            throw new PersonalScmCredentialException(PersonalScmCredentialFailure.InvalidRequest, "The host address is not valid.");
        }

        var options = await store.ListTargetsAsync(clientIds, ct).ConfigureAwait(false);
        if (!options.PersonalTokensPermitted)
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.NotPermitted,
                "Your organization does not permit personal source-control tokens.");
        }

        var target = options.Targets.FirstOrDefault(candidate =>
            candidate.Provider == host.Provider &&
            string.Equals(candidate.HostBaseUrl, host.HostBaseUrl, StringComparison.OrdinalIgnoreCase));
        var scope = target?.Scopes.FirstOrDefault(candidate =>
            string.Equals(candidate.ScopePath.TrimEnd('/'), scopePath.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        if (scope is null)
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.UnknownTarget,
                "None of your clients covers this organization on this host, or its tenant does not permit personal tokens.");
        }

        return (host, scope.ScopePath);
    }

    // A stored token is sent to its host only while one of the user's clients still covers its organization in a
    // tenant that permits personal tokens. A tenant that turns personal tokens off, or a client that loses the
    // connection, stops every use of the stored tokens; deleting a token stays possible.
    private async Task<ProviderHostRef> RequireStillPermittedAsync(
        IReadOnlyCollection<Guid>? clientIds,
        StoredPersonalScmCredential stored,
        CancellationToken ct)
    {
        var credential = stored.Credential;
        var (host, _) = await this.ResolveTargetAsync(clientIds, credential.Provider, credential.HostBaseUrl, credential.ScopePath, ct)
            .ConfigureAwait(false);
        return host;
    }

    private async Task<PersonalScmTokenCheck> ProbeAsync(ProviderHostRef host, string scopePath, string token, CancellationToken ct)
    {
        var probe = probes.FirstOrDefault(candidate => candidate.Provider == host.Provider)
                    ?? throw new PersonalScmCredentialException(
                        PersonalScmCredentialFailure.InvalidRequest,
                        $"ProPR cannot check personal tokens for {host.Provider}.");
        try
        {
            var check = await probe.CheckAsync(host, scopePath, token, ct).ConfigureAwait(false);
            return check with
            {
                Repositories = check.Repositories
                    .OrderBy(repository => repository.ProjectPath, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            };
        }
        catch (Exception ex) when (IsHostUnreachable(ex, ct))
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.HostUnreachable,
                $"ProPR could not reach {host.HostBaseUrl}, so the token was not checked. Try again later. ({ex.Message})");
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.TokenRejected,
                $"The token could not be used for {scopePath} on {host.HostBaseUrl}: {ex.Message}");
        }
    }

    /// <summary>
    ///     Tells whether a check failed because ProPR did not reach the host. A request that reached the host carries a
    ///     status code; a failed connection, a refused address or a timeout carries none, also when a provider adapter
    ///     wrapped it.
    /// </summary>
    private static bool IsHostUnreachable(Exception exception, CancellationToken ct)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: null } or SocketException or TimeoutException)
            {
                return true;
            }
        }

        // HttpClient reports its own timeout as a cancellation that the caller did not request.
        return exception is OperationCanceledException && !ct.IsCancellationRequested;
    }

    private static IReadOnlyList<PersonalScmRepository> SelectRepositories(
        PersonalScmRepositorySelection selection,
        IReadOnlyList<string>? repositoryIds,
        PersonalScmTokenCheck check)
    {
        if (selection == PersonalScmRepositorySelection.All)
        {
            return [];
        }

        var requested = (repositoryIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (requested.Count == 0)
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.InvalidRequest,
                "Select at least one repository, or let the token cover every repository of the organization.");
        }

        var reachable = check.Repositories.ToDictionary(repository => repository.ExternalRepositoryId, StringComparer.Ordinal);
        var unreachable = requested.Where(id => !reachable.ContainsKey(id)).ToList();
        if (unreachable.Count > 0)
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.InvalidRequest,
                "The token does not reach every selected repository. Refresh the list and select again.");
        }

        return requested.Select(id => reachable[id]).OrderBy(repository => repository.ProjectPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<StoredPersonalScmCredential> RequireStoredAsync(Guid userId, Guid credentialId, CancellationToken ct) =>
        await store.GetAsync(userId, credentialId, ct).ConfigureAwait(false) ?? throw NotFound();

    private string Restore(StoredPersonalScmCredential stored) =>
        secretProtection.Unprotect(stored.ProtectedToken, ProtectionPurpose(stored.UserId));

    private static string RequireDisplayName(string? displayName)
    {
        var trimmed = displayName?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaximumDisplayNameLength)
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.InvalidRequest,
                $"Enter a label of at most {MaximumDisplayNameLength} characters.");
        }

        return trimmed;
    }

    // The JSON enum converter also accepts numbers, so a value outside the enum reaches the service.
    private static void RequireSelection(PersonalScmRepositorySelection selection)
    {
        if (selection is not (PersonalScmRepositorySelection.All or PersonalScmRepositorySelection.Selected))
        {
            throw new PersonalScmCredentialException(
                PersonalScmCredentialFailure.InvalidRequest,
                "Choose whether the token covers every repository of the organization or selected repositories.");
        }
    }

    private static string RequireToken(string? token)
    {
        var trimmed = token?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaximumTokenLength)
        {
            throw new PersonalScmCredentialException(PersonalScmCredentialFailure.InvalidRequest, "Enter the token.");
        }

        return trimmed;
    }

    private static PersonalScmCredentialException NotFound() =>
        new(PersonalScmCredentialFailure.NotFound, "The token does not exist.");
}
