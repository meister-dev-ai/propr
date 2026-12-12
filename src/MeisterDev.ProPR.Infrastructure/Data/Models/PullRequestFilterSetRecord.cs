// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>A named filter set of the Pull Requests tab of one user.</summary>
public sealed class PullRequestFilterSetRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    /// <summary>The client that the filters name, so the set goes with the client.</summary>
    public Guid? ClientId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The name in upper case, unique per user, so two sets of a user differ in more than case.</summary>
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The filters, as JSON.</summary>
    public string Filters { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public AppUserRecord? User { get; set; }
    public ClientRecord? Client { get; set; }
}
