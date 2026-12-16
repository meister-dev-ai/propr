// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Contains native local matching decisions for the existing operational connection query.</summary>
/// <remarks>
///     <see cref="IScmConnectionConfigurationPolicy.PrepareOperationalConnectionSelection" /> returns it, and the client
///     connection repository and the scheduled review authority of the crawler read it. It belongs to the namespace of
///     the policy, so the crawler does not depend on the client feature for it.
/// </remarks>
public sealed record ScmOperationalConnectionSelection(string? ExactHost, Func<string, bool> MatchesStoredHost, bool PreferLongestMatch);
