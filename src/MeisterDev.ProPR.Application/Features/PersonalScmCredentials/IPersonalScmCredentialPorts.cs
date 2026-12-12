// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PersonalScmCredentials;

/// <summary>Checks a personal token against one provider family.</summary>
public interface IPersonalScmTokenProbe
{
    /// <summary>The provider family this probe checks tokens for.</summary>
    ScmProvider Provider { get; }

    /// <summary>
    ///     Asks the provider for the account of the token and lists the repositories of the organization that the
    ///     token reaches.
    /// </summary>
    /// <param name="host">The host, which a client of the user connects to.</param>
    /// <param name="scopePath">The organization, written as the clients' scopes write it.</param>
    /// <param name="token">The token to check.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The provider refused the token or the organization.</exception>
    /// <exception cref="HttpRequestException">The host could not be reached.</exception>
    Task<PersonalScmTokenCheck> CheckAsync(ProviderHostRef host, string scopePath, string token, CancellationToken ct);
}

/// <summary>Stores the personal tokens of users and reads the hosts their clients connect to.</summary>
public interface IPersonalScmCredentialStore
{
    /// <summary>Lists the tokens of a user, newest first.</summary>
    Task<IReadOnlyList<PersonalScmCredentialDto>> ListAsync(Guid userId, CancellationToken ct);

    /// <summary>Reads one token of a user with its protected value, or null when the user has no such token.</summary>
    Task<StoredPersonalScmCredential?> GetAsync(Guid userId, Guid credentialId, CancellationToken ct);

    /// <summary>Adds a token of a user.</summary>
    Task AddAsync(StoredPersonalScmCredential credential, CancellationToken ct);

    /// <summary>
    ///     Replaces the description of a stored token and, when <paramref name="protectedToken" /> is not null, its
    ///     protected value. Nothing is written when the stored token no longer carries
    ///     <paramref name="checkedProtectedToken" />, because the account and the repositories in
    ///     <paramref name="credential" /> were read with the token that the update started from.
    /// </summary>
    /// <param name="userId">The user who stored the token.</param>
    /// <param name="credential">The new description of the token.</param>
    /// <param name="checkedProtectedToken">The protected value that the stored token carried when the update started.</param>
    /// <param name="protectedToken">The protected value of a replacement token, or null to keep the stored one.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PersonalScmCredentialUpdateResult> UpdateAsync(
        Guid userId, PersonalScmCredentialDto credential, string checkedProtectedToken, string? protectedToken, CancellationToken ct);

    /// <summary>
    ///     Records the result of a verification on a stored token and leaves every other field as it is, so a label or
    ///     repository selection saved while the check ran is kept. Nothing is written when the stored token no longer
    ///     carries <paramref name="checkedProtectedToken" />, because the result belongs to the token that was checked.
    /// </summary>
    /// <param name="userId">The user who stored the token.</param>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="checkedProtectedToken">The protected value of the token that was checked.</param>
    /// <param name="result">The result of the verification.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False when the user has no such token, or when the token was replaced while the check ran.</returns>
    Task<bool> RecordVerificationAsync(
        Guid userId, Guid credentialId, string checkedProtectedToken, PersonalScmVerificationResult result, CancellationToken ct);

    /// <summary>Deletes a token of a user. Returns false when the user has no such token.</summary>
    Task<bool> DeleteAsync(Guid userId, Guid credentialId, CancellationToken ct);

    /// <summary>
    ///     Lists the hosts and organizations of the given clients for which personal tokens are permitted: active
    ///     connections and enabled scopes of active clients whose tenant permits personal tokens.
    /// </summary>
    /// <param name="clientIds">The clients the user can access, or null for every client (a platform administrator).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The permitted targets, and whether any tenant of the given clients permits personal tokens at all.
    /// </returns>
    Task<PersonalScmCredentialOptions> ListTargetsAsync(IReadOnlyCollection<Guid>? clientIds, CancellationToken ct);
}
