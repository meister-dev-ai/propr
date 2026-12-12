// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.Licensing;

namespace MeisterDev.ProPR.Api.OpenApi;

/// <summary>
///     Marks an action that answers 409 with <see cref="PremiumFeatureUnavailablePayload" /> when a capability is
///     unavailable, and with the payload of its <c>ProducesResponseType</c> for 409 in every other conflict.
/// </summary>
/// <remarks>
///     ApiExplorer keeps one response type for each status code, so a second <c>ProducesResponseType</c> for 409 replaces
///     the first in the OpenAPI document. <see cref="PremiumFeatureUnavailableOperationFilter" /> reads this attribute and
///     describes the 409 answer as one of both payloads.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ProducesPremiumFeatureUnavailableAttribute : Attribute;
