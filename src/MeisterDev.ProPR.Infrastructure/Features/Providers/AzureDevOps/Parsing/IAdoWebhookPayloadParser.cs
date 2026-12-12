// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Models;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Parsing;

/// <summary>Provider-local parser for Azure DevOps webhook payloads.</summary>
public interface IAdoWebhookPayloadParser
{
    IncomingWebhookDelivery Parse(string pathKey, JsonElement payload);
}
