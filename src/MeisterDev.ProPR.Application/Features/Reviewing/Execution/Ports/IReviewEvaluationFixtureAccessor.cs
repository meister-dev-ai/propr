// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

/// <summary>
///     Scoped accessor that carries the active offline fixture through one harness execution.
/// </summary>
public interface IReviewEvaluationFixtureAccessor
{
    /// <summary>Gets or sets the active fixture for the current execution scope.</summary>
    ReviewEvaluationFixture? Fixture { get; set; }

    /// <summary>Gets or sets the active scenario identifier for the current execution scope.</summary>
    string? ScenarioId { get; set; }

    /// <summary>Gets the active scenario for the current execution scope when one is selected.</summary>
    FixtureScenario? Scenario { get; }
}
