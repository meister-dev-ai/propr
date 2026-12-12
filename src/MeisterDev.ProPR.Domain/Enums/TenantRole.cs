// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>Tenant-scoped authorization role for a tenant membership.</summary>
public enum TenantRole
{
    /// <summary>
    ///     Standard tenant-scoped user role.
    /// </summary>
    TenantUser = 0,

    /// <summary>
    ///     Elevated tenant-scoped administrator role.
    /// </summary>
    TenantAdministrator = 1,
}
