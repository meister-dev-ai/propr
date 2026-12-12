// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>EF Core implementation of <see cref="IUserRepository" />.</summary>
public sealed class AppUserRepository(MeisterProPRDbContext db) : IUserRepository
{
    public async Task<AppUser?> GetByUsernameAsync(string username, CancellationToken ct = default)
    {
        var record = await db.AppUsers
            .FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower(), ct);
        return record is null ? null : MapToDomain(record);
    }

    public async Task<AppUser?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var record = await db.AppUsers.FindAsync([id], ct);
        return record is null ? null : MapToDomain(record);
    }

    public async Task<AppUser?> GetByIdWithAssignmentsAsync(Guid id, CancellationToken ct = default)
    {
        var record = await db.AppUsers
            .Include(u => u.ClientAssignments)
            .Include(u => u.TenantMemberships)
            .Include(u => u.ExternalIdentities)
            .FirstOrDefaultAsync(u => u.Id == id, ct);
        return record is null ? null : MapToDomain(record);
    }

    public async Task AddAsync(AppUser user, CancellationToken ct = default)
    {
        var record = new AppUserRecord
        {
            Id = user.Id,
            Username = user.Username,
            Email = user.Email,
            NormalizedEmail = user.NormalizedEmail,
            PasswordHash = user.PasswordHash,
            GlobalRole = user.GlobalRole,
            IsActive = user.IsActive,
            CreatedAt = user.CreatedAt,
            FailedLoginAttempts = user.FailedLoginAttempts,
            LockoutEndAt = user.LockoutEndAt,
        };
        db.AppUsers.Add(record);
        await db.SaveChangesAsync(ct);
    }

    public async Task SetActiveAsync(Guid id, bool isActive, CancellationToken ct = default)
    {
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        // The account of a provisioned user takes the lock that every membership change of the hosting platform takes.
        // A membership change of the same user that runs at the same time either commits first, and the decision
        // applies after it, or waits for the decision and reads it.
        var isProvisioned = await db.ProvisionedUsers.AsNoTracking().AnyAsync(user => user.UserId == id, ct);
        if (isProvisioned && db.Database.IsRelational())
        {
            await ProvisionedUserLock.AcquireAsync(db, id, ct);
        }

        var record = await db.AppUsers.FindAsync([id], ct);
        if (record is null)
        {
            return;
        }

        // The context may hold values that it read before the lock, so the decision is written whatever those values
        // are.
        record.IsActive = isActive;
        db.Entry(record).Property(user => user.IsActive).IsModified = true;

        // A platform administrator decided about the account. The decision replaces the inactive state that ProPR keeps
        // for a provisioned user without a membership, so a membership that the hosting platform sets later does not
        // enable an account that the administrator disabled.
        if (isProvisioned)
        {
            var provisioned = await db.ProvisionedUsers.FirstAsync(user => user.UserId == id, ct);
            provisioned.InactiveWithoutMembershipSince = null;
            db.Entry(provisioned).Property(user => user.InactiveWithoutMembershipSince).IsModified = true;
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
    }

    public Task<int> CountActiveAdminsAsync(CancellationToken ct = default)
    {
        return db.AppUsers.CountAsync(u => u.GlobalRole == AppUserRole.Admin && u.IsActive, ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var record = await db.AppUsers.FindAsync([id], ct);
        if (record is null)
        {
            return;
        }

        // The dependent rows are wired with ON DELETE CASCADE and the nullable audit references with
        // ON DELETE SET NULL, so removing the principal row is sufficient.
        db.AppUsers.Remove(record);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdatePasswordHashAsync(Guid id, string passwordHash, CancellationToken ct = default)
    {
        var record = await db.AppUsers.FindAsync([id], ct);
        if (record is null)
        {
            return;
        }

        record.PasswordHash = passwordHash;
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> IncrementFailedLoginAttemptsAsync(Guid id, CancellationToken ct = default)
    {
        // Re-read the current row and increment it (rather than writing a value derived from a stale,
        // request-start snapshot) so sequential failed attempts always accumulate. True concurrent-attempt
        // atomicity would need a DB-side `col = col + 1`, but the in-memory test provider does not support
        // ExecuteUpdate; the residual simultaneous-request race is bounded by the per-IP auth rate limit.
        var record = await db.AppUsers.FindAsync([id], ct);
        if (record is null)
        {
            return 0;
        }

        record.FailedLoginAttempts += 1;
        await db.SaveChangesAsync(ct);
        return record.FailedLoginAttempts;
    }

    public async Task SetLockoutEndAsync(Guid id, DateTimeOffset? lockoutEndAt, CancellationToken ct = default)
    {
        var record = await db.AppUsers.FindAsync([id], ct);
        if (record is null)
        {
            return;
        }

        record.LockoutEndAt = lockoutEndAt;
        await db.SaveChangesAsync(ct);
    }

    public async Task ResetFailedLoginsAsync(Guid id, CancellationToken ct = default)
    {
        var record = await db.AppUsers.FindAsync([id], ct);
        if (record is null)
        {
            return;
        }

        record.FailedLoginAttempts = 0;
        record.LockoutEndAt = null;
        await db.SaveChangesAsync(ct);
    }

    public async Task AddClientAssignmentAsync(UserClientRole assignment, CancellationToken ct = default)
    {
        // Upsert: if assignment already exists for this user+client, update the role.
        var existing = await db.UserClientRoles
            .FirstOrDefaultAsync(r => r.UserId == assignment.UserId && r.ClientId == assignment.ClientId, ct);

        if (existing is not null)
        {
            existing.Role = assignment.Role;
        }
        else
        {
            db.UserClientRoles.Add(
                new UserClientRoleRecord
                {
                    Id = assignment.Id == Guid.Empty ? Guid.NewGuid() : assignment.Id,
                    UserId = assignment.UserId,
                    ClientId = assignment.ClientId,
                    Role = assignment.Role,
                    AssignedAt = assignment.AssignedAt,
                });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveClientAssignmentAsync(Guid userId, Guid clientId, CancellationToken ct = default)
    {
        var record = await db.UserClientRoles
            .FirstOrDefaultAsync(r => r.UserId == userId && r.ClientId == clientId, ct);
        if (record is not null)
        {
            db.UserClientRoles.Remove(record);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken ct = default)
    {
        var records = await db.AppUsers
            .Include(u => u.ClientAssignments)
            .Include(u => u.TenantMemberships)
            .Include(u => u.ExternalIdentities)
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync(ct);
        return records.Select(MapToDomain).ToList().AsReadOnly();
    }

    public async Task<Dictionary<Guid, ClientRole>> GetUserClientRolesAsync(Guid userId, CancellationToken ct = default)
    {
        var records = await db.UserClientRoles
            .Where(r => r.UserId == userId)
            .Select(r => new { r.ClientId, r.Role })
            .ToListAsync(ct);
        return records.ToDictionary(r => r.ClientId, r => r.Role);
    }

    public async Task<AppUser?> GetByExternalIdentityAsync(
        Guid tenantId,
        Guid ssoProviderId,
        string issuer,
        string subject,
        CancellationToken ct = default)
    {
        var userId = await db.ExternalIdentities
            .Where(identity =>
                identity.TenantId == tenantId &&
                identity.SsoProviderId == ssoProviderId &&
                identity.Issuer == issuer &&
                identity.Subject == subject)
            .Select(identity => (Guid?)identity.UserId)
            .FirstOrDefaultAsync(ct);

        return userId.HasValue
            ? await this.GetByIdWithAssignmentsAsync(userId.Value, ct)
            : null;
    }

    public async Task<TenantMembership?> GetTenantMembershipAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        var record = await db.TenantMemberships
            .FirstOrDefaultAsync(membership => membership.TenantId == tenantId && membership.UserId == userId, ct);

        return record is null ? null : MapMembershipToDomain(record);
    }

    public async Task<IReadOnlyList<TenantMembership>> ListTenantMembershipsAsync(Guid tenantId, CancellationToken ct = default)
    {
        var records = await db.TenantMemberships
            .Where(membership => membership.TenantId == tenantId)
            .OrderBy(membership => membership.AssignedAt)
            .ToListAsync(ct);

        return records.Select(MapMembershipToDomain).ToList().AsReadOnly();
    }

    public async Task<TenantMembership> UpsertTenantMembershipAsync(TenantMembership membership, CancellationToken ct = default)
    {
        var existing = await db.TenantMemberships
            .FirstOrDefaultAsync(
                record => record.TenantId == membership.TenantId && record.UserId == membership.UserId,
                ct);

        if (existing is null)
        {
            existing = new TenantMembershipRecord
            {
                Id = membership.Id == Guid.Empty ? Guid.NewGuid() : membership.Id,
                TenantId = membership.TenantId,
                UserId = membership.UserId,
                Role = membership.Role,
                AssignedAt = membership.AssignedAt,
                UpdatedAt = membership.UpdatedAt,
            };
            db.TenantMemberships.Add(existing);
        }
        else
        {
            existing.Role = membership.Role;
            existing.UpdatedAt = membership.UpdatedAt;
        }

        await db.SaveChangesAsync(ct);
        return MapMembershipToDomain(existing);
    }

    public async Task<TenantMembership?> UpdateTenantMembershipRoleAsync(
        Guid tenantId,
        Guid membershipId,
        TenantRole role,
        CancellationToken ct = default)
    {
        var record = await db.TenantMemberships
            .FirstOrDefaultAsync(membership => membership.TenantId == tenantId && membership.Id == membershipId, ct);

        if (record is null)
        {
            return null;
        }

        record.Role = role;
        record.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return MapMembershipToDomain(record);
    }

    public async Task<bool> RemoveTenantMembershipAsync(Guid tenantId, Guid membershipId, CancellationToken ct = default)
    {
        var record = await db.TenantMemberships
            .FirstOrDefaultAsync(membership => membership.TenantId == tenantId && membership.Id == membershipId, ct);

        if (record is null)
        {
            return false;
        }

        db.TenantMemberships.Remove(record);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task AddExternalIdentityAsync(ExternalIdentity externalIdentity, CancellationToken ct = default)
    {
        db.ExternalIdentities.Add(
            new ExternalIdentityRecord
            {
                Id = externalIdentity.Id == Guid.Empty ? Guid.NewGuid() : externalIdentity.Id,
                TenantId = externalIdentity.TenantId,
                UserId = externalIdentity.UserId,
                SsoProviderId = externalIdentity.SsoProviderId,
                Issuer = externalIdentity.Issuer,
                Subject = externalIdentity.Subject,
                Email = externalIdentity.Email,
                EmailVerified = externalIdentity.EmailVerified,
                IssuerVerified = externalIdentity.IssuerVerified,
                CreatedAt = externalIdentity.CreatedAt,
                LastSignInAt = externalIdentity.LastSignInAt,
            });

        await db.SaveChangesAsync(ct);
    }

    private static AppUser MapToDomain(AppUserRecord record)
    {
        var user = new AppUser
        {
            Id = record.Id,
            Username = record.Username,
            Email = record.Email,
            NormalizedEmail = record.NormalizedEmail,
            PasswordHash = record.PasswordHash,
            GlobalRole = record.GlobalRole,
            IsActive = record.IsActive,
            CreatedAt = record.CreatedAt,
            FailedLoginAttempts = record.FailedLoginAttempts,
            LockoutEndAt = record.LockoutEndAt,
        };
        foreach (var a in record.ClientAssignments)
        {
            user.ClientAssignments.Add(
                new UserClientRole
                {
                    Id = a.Id,
                    UserId = a.UserId,
                    ClientId = a.ClientId,
                    Role = a.Role,
                    AssignedAt = a.AssignedAt,
                });
        }

        foreach (var membership in record.TenantMemberships)
        {
            user.TenantMemberships.Add(MapMembershipToDomain(membership));
        }

        foreach (var identity in record.ExternalIdentities)
        {
            user.ExternalIdentities.Add(MapExternalIdentityToDomain(identity));
        }

        return user;
    }

    private static TenantMembership MapMembershipToDomain(TenantMembershipRecord record)
    {
        return new TenantMembership
        {
            Id = record.Id,
            TenantId = record.TenantId,
            UserId = record.UserId,
            Role = record.Role,
            AssignedAt = record.AssignedAt,
            UpdatedAt = record.UpdatedAt,
        };
    }

    private static ExternalIdentity MapExternalIdentityToDomain(ExternalIdentityRecord record)
    {
        return new ExternalIdentity
        {
            Id = record.Id,
            TenantId = record.TenantId,
            UserId = record.UserId,
            SsoProviderId = record.SsoProviderId,
            Issuer = record.Issuer,
            Subject = record.Subject,
            Email = record.Email,
            EmailVerified = record.EmailVerified,
            IssuerVerified = record.IssuerVerified,
            CreatedAt = record.CreatedAt,
            LastSignInAt = record.LastSignInAt,
        };
    }
}
