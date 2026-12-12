// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;

/// <summary>Writes a bypass of branch policies into the audit history of the tenant of the client.</summary>
/// <remarks>
///     Tenant administrators read the audit history of their tenant, so the entry shows them who merged past the branch
///     policies of their repositories and why. A client that was created before tenants existed belongs to the System
///     tenant, as the administration of clients shows it.
/// </remarks>
public sealed class TenantAuditPolicyBypassWriter(IDbContextFactory<MeisterProPRDbContext> contexts, TimeProvider clock) : IPullRequestPolicyBypassAudit
{
    private const int SummaryLength = 256;
    private const int DetailLength = 2048;

    /// <inheritdoc />
    public async Task RecordAsync(PullRequestPolicyBypass bypass, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bypass);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var tenantId = await db.Clients.AsNoTracking()
                           .Where(client => client.Id == bypass.ClientId)
                           .Select(client => (Guid?)client.TenantId)
                           .SingleOrDefaultAsync(ct)
                           .ConfigureAwait(false)
                       ?? throw new InvalidOperationException("The client of the bypass does not exist.");
        var number = bypass.Number.ToString(CultureInfo.InvariantCulture);
        var detail =
            $"Client: {bypass.ClientName} ({bypass.ClientId}). Pull request: {bypass.Provider} {bypass.HostBaseUrl.TrimEnd('/')} {bypass.RepositoryPath} #{number}. " +
            $"Head commit: {bypass.HeadSha}. ProPR recorded the request before it sent the merge to the provider; the outcome is in the log of the installation. " +
            $"Reason: {bypass.Reason}";
        db.TenantAuditEntries.Add(
            new TenantAuditEntryRecord
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId == Guid.Empty ? TenantCatalog.SystemTenantId : tenantId,
                ActorUserId = bypass.UserId,
                EventType = IPullRequestPolicyBypassAudit.EventType,
                Summary = Limit(
                    $"Merge of pull request #{number} in {bypass.RepositoryPath} with a bypass of the branch policies requested in client {bypass.ClientName}.",
                    SummaryLength),
                Detail = Limit(detail, DetailLength),
                OccurredAt = clock.GetUtcNow(),
            });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..(length - 1)] + "…";
}
