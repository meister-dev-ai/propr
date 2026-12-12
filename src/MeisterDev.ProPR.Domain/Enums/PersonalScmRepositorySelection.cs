// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>Which repositories of its organization a personal source-control token covers.</summary>
/// <remarks>ProPR stores the selection by its numeric value.</remarks>
public enum PersonalScmRepositorySelection
{
    /// <summary>The token covers every repository of the organization.</summary>
    All = 0,

    /// <summary>The token covers only the repositories the user selected.</summary>
    Selected = 1,
}
