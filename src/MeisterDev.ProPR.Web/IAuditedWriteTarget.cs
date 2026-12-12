// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Web;

/// <summary>
///     An action argument that identifies what a write changes. The audit record of a write by a platform administrator
///     under an elevation carries the description, so writes to different targets of one client stay distinguishable.
/// </summary>
public interface IAuditedWriteTarget
{
    /// <summary>
    ///     Describes the target of the write by its identifiers, without written content or credentials, or returns null
    ///     when the argument identifies no valid target.
    /// </summary>
    string? DescribeWriteTarget();
}
