// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json.Serialization;

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>Supported webhook providers.</summary>
public enum WebhookProviderType
{
    /// <summary>Azure DevOps service hooks.</summary>
    [JsonStringEnumMemberName("azureDevOps")]
    AzureDevOps = 0,

    /// <summary>GitHub webhooks.</summary>
    [JsonStringEnumMemberName("github")] GitHub = 1,

    /// <summary>GitLab webhooks.</summary>
    [JsonStringEnumMemberName("gitLab")] GitLab = 2,

    /// <summary>Forgejo-family webhooks.</summary>
    [JsonStringEnumMemberName("forgejo")] Forgejo = 3,
}
