// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Result of atomically attempting to add a review job while suppressing active duplicates.</summary>
public sealed record TryAddReviewJobResult(bool WasAdded, ReviewJob? DuplicateJob, int CancelledSupersededJobCount);
