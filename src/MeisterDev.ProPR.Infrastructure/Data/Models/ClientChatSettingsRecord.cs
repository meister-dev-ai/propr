// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>The chat scope modes of one client. A client without a row has the default scope: every SCM scope and every ProCursor source.</summary>
public sealed class ClientChatSettingsRecord
{
    public Guid ClientId { get; set; }
    public ChatScmScopeMode ScmScopeMode { get; set; }
    public ChatProCursorSourceMode ProCursorSourceMode { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The user who last replaced the settings. No foreign key, so a deleted user leaves the row in place.</summary>
    public Guid? UpdatedByUserId { get; set; }

    public ClientRecord? Client { get; set; }
}
