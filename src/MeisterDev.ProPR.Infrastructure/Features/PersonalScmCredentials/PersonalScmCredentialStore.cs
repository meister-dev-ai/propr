// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PersonalScmCredentials;

/// <summary>EF Core store of the personal source-control tokens of users.</summary>
public sealed class PersonalScmCredentialStore(MeisterProPRDbContext dbContext) : IPersonalScmCredentialStore
{
    private const string OrganizationScopeType = "organization";

    public async Task<IReadOnlyList<PersonalScmCredentialDto>> ListAsync(Guid userId, CancellationToken ct)
    {
        var records = await dbContext.UserScmCredentials
            .AsNoTracking()
            .Include(credential => credential.Repositories)
            .Where(credential => credential.UserId == userId)
            .OrderByDescending(credential => credential.CreatedAt)
            .ToListAsync(ct);
        return records.Select(ToDto).ToList();
    }

    public async Task<StoredPersonalScmCredential?> GetAsync(Guid userId, Guid credentialId, CancellationToken ct)
    {
        var record = await dbContext.UserScmCredentials
            .AsNoTracking()
            .Include(credential => credential.Repositories)
            .FirstOrDefaultAsync(credential => credential.Id == credentialId && credential.UserId == userId, ct);
        return record is null ? null : new StoredPersonalScmCredential(record.UserId, ToDto(record), record.ProtectedToken);
    }

    public async Task AddAsync(StoredPersonalScmCredential credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var dto = credential.Credential;
        var record = new UserScmCredentialRecord
        {
            Id = dto.Id,
            UserId = credential.UserId,
            Provider = dto.Provider,
            HostBaseUrl = dto.HostBaseUrl,
            ScopePath = dto.ScopePath,
            DisplayName = dto.DisplayName,
            AccountLogin = dto.AccountLogin,
            ProtectedToken = credential.ProtectedToken,
            RepositorySelection = dto.RepositorySelection,
            CreatedAt = dto.CreatedAt,
            UpdatedAt = dto.UpdatedAt,
            LastVerifiedAt = dto.LastVerifiedAt,
            LastVerificationError = dto.LastVerificationError,
        };
        record.Repositories = ToRepositoryRecords(dto);
        dbContext.UserScmCredentials.Add(record);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<PersonalScmCredentialUpdateResult> UpdateAsync(
        Guid userId, PersonalScmCredentialDto credential, string checkedProtectedToken, string? protectedToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(checkedProtectedToken);
        var relational = dbContext.Database.IsRelational();
        await using var transaction = relational && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(ct)
            : null;
        if (relational)
        {
            // The conditional UPDATE locks the row until the transaction ends. A second update of the same token waits
            // for the lock and then finds the token that this update stored, so it cannot write a description that was
            // read with a token that is no longer stored.
            var locked = await dbContext.UserScmCredentials
                .Where(candidate => candidate.Id == credential.Id && candidate.UserId == userId &&
                                    candidate.ProtectedToken == checkedProtectedToken)
                .ExecuteUpdateAsync(setters => setters.SetProperty(candidate => candidate.UpdatedAt, credential.UpdatedAt), ct);
            if (locked == 0)
            {
                return await this.ExistsAsync(userId, credential.Id, ct)
                    ? PersonalScmCredentialUpdateResult.TokenChanged
                    : PersonalScmCredentialUpdateResult.NotFound;
            }
        }

        var record = await dbContext.UserScmCredentials
            .Include(candidate => candidate.Repositories)
            .FirstOrDefaultAsync(candidate => candidate.Id == credential.Id && candidate.UserId == userId, ct);
        if (record is null)
        {
            return PersonalScmCredentialUpdateResult.NotFound;
        }

        if (!string.Equals(record.ProtectedToken, checkedProtectedToken, StringComparison.Ordinal))
        {
            return PersonalScmCredentialUpdateResult.TokenChanged;
        }

        record.DisplayName = credential.DisplayName;
        record.AccountLogin = credential.AccountLogin;
        record.RepositorySelection = credential.RepositorySelection;
        record.UpdatedAt = credential.UpdatedAt;
        record.LastVerifiedAt = credential.LastVerifiedAt;
        record.LastVerificationError = Truncate(credential.LastVerificationError, 1024);
        if (protectedToken is not null)
        {
            record.ProtectedToken = protectedToken;
        }

        dbContext.UserScmCredentialRepositories.RemoveRange(record.Repositories);
        foreach (var repository in ToRepositoryRecords(credential))
        {
            dbContext.UserScmCredentialRepositories.Add(repository);
        }

        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }

        return PersonalScmCredentialUpdateResult.Updated;
    }

    public async Task<bool> RecordVerificationAsync(
        Guid userId, Guid credentialId, string checkedProtectedToken, PersonalScmVerificationResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        var credential = dbContext.UserScmCredentials.Where(candidate =>
            candidate.Id == credentialId && candidate.UserId == userId && candidate.ProtectedToken == checkedProtectedToken);

        // One UPDATE statement that sets only the verification columns, so a change of the label or the selection
        // that another request saved in the meantime is not overwritten.
        int updated;
        if (result.AccountLogin is { } accountLogin)
        {
            updated = await credential.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(candidate => candidate.AccountLogin, accountLogin)
                    .SetProperty(candidate => candidate.LastVerifiedAt, result.VerifiedAt)
                    .SetProperty(candidate => candidate.LastVerificationError, (string?)null),
                ct);
        }
        else
        {
            var error = Truncate(result.Error, 1024);
            updated = await credential.ExecuteUpdateAsync(
                setters => setters.SetProperty(candidate => candidate.LastVerificationError, error),
                ct);
        }

        return updated > 0;
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid credentialId, CancellationToken ct)
    {
        var record = await dbContext.UserScmCredentials
            .FirstOrDefaultAsync(credential => credential.Id == credentialId && credential.UserId == userId, ct);
        if (record is null)
        {
            return false;
        }

        dbContext.UserScmCredentials.Remove(record);
        await dbContext.SaveChangesAsync(ct);
        return true;
    }

    public async Task<PersonalScmCredentialOptions> ListTargetsAsync(IReadOnlyCollection<Guid>? clientIds, CancellationToken ct)
    {
        if (clientIds is { Count: 0 })
        {
            return new PersonalScmCredentialOptions(false, []);
        }

        var clients = dbContext.Clients.AsNoTracking().Where(client => client.IsActive);
        if (clientIds is not null)
        {
            var ids = clientIds.ToArray();
            clients = clients.Where(client => ids.Contains(client.Id));
        }

        var permittedClientIds = await clients
            .Where(client => dbContext.Tenants.Any(tenant => tenant.Id == client.TenantId && tenant.PersonalScmTokensEnabled))
            .Select(client => client.Id)
            .ToListAsync(ct);
        if (permittedClientIds.Count == 0)
        {
            return new PersonalScmCredentialOptions(false, []);
        }

        var rows = await dbContext.ClientScmScopes
            .AsNoTracking()
            .Where(scope => permittedClientIds.Contains(scope.ClientId) && scope.IsEnabled && scope.ScopeType == OrganizationScopeType)
            .Where(scope => scope.Connection != null && scope.Connection.IsActive)
            .Select(scope => new
            {
                scope.Connection!.Provider,
                scope.Connection.HostBaseUrl,
                scope.ScopePath,
                scope.DisplayName,
            })
            .ToListAsync(ct);

        var targets = rows
            .Select(row => new { Host = new ProviderHostRef(row.Provider, row.HostBaseUrl), row.ScopePath, row.DisplayName })
            .GroupBy(row => (row.Host.Provider, HostBaseUrl: row.Host.HostBaseUrl.ToLowerInvariant()))
            .Select(group => new PersonalScmTarget(
                group.Key.Provider,
                group.First().Host.HostBaseUrl,
                group
                    .GroupBy(row => row.ScopePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                    .Select(scopes => new PersonalScmTargetScope(scopes.First().ScopePath.TrimEnd('/'), scopes.First().DisplayName))
                    .OrderBy(scope => scope.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList()))
            .OrderBy(target => target.Provider)
            .ThenBy(target => target.HostBaseUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PersonalScmCredentialOptions(true, targets);
    }

    private Task<bool> ExistsAsync(Guid userId, Guid credentialId, CancellationToken ct) =>
        dbContext.UserScmCredentials.AnyAsync(candidate => candidate.Id == credentialId && candidate.UserId == userId, ct);

    private static PersonalScmCredentialDto ToDto(UserScmCredentialRecord record) =>
        new(
            record.Id,
            record.Provider,
            record.HostBaseUrl,
            record.ScopePath,
            record.DisplayName,
            record.AccountLogin,
            record.RepositorySelection,
            record.Repositories
                .Select(repository => new PersonalScmRepository(repository.ExternalRepositoryId, repository.ProjectPath, repository.DisplayName))
                .OrderBy(repository => repository.ProjectPath, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            record.CreatedAt,
            record.UpdatedAt,
            record.LastVerifiedAt,
            record.LastVerificationError);

    private static List<UserScmCredentialRepositoryRecord> ToRepositoryRecords(PersonalScmCredentialDto credential) =>
        credential.Repositories
            .Select(repository => new UserScmCredentialRepositoryRecord
            {
                CredentialId = credential.Id,
                ExternalRepositoryId = repository.ExternalRepositoryId,
                ProjectPath = repository.ProjectPath,
                DisplayName = repository.DisplayName,
            })
            .ToList();

    private static string? Truncate(string? value, int maximumLength) =>
        value is null || value.Length <= maximumLength ? value : value[..maximumLength];
}
