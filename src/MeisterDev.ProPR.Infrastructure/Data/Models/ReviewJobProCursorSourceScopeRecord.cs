// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>EF persistence model for snapshotted ProCursor source scope on a queued review job.</summary>
public sealed class ReviewJobProCursorSourceScopeRecord
{
    public Guid ReviewJobId { get; set; }
    public Guid ProCursorSourceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public ReviewJob? ReviewJob { get; set; }
    public ProCursorKnowledgeSource? ProCursorSource { get; set; }
}
