// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json.Serialization;

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>Credential models supported by SCM provider connections.</summary>
public enum ScmAuthenticationKind
{
    /// <summary>OAuth client credentials authentication.</summary>
    [JsonStringEnumMemberName("oauthClientCredentials")]
    OAuthClientCredentials = 0,

    /// <summary>Personal access token authentication.</summary>
    [JsonStringEnumMemberName("personalAccessToken")]
    PersonalAccessToken = 1,

    /// <summary>App installation authentication.</summary>
    [JsonStringEnumMemberName("appInstallation")]
    AppInstallation = 2,

    /// <summary>Windows user account authentication for Azure DevOps Server.</summary>
    [JsonStringEnumMemberName("windowsUserAccount")]
    WindowsUserAccount = 3,
}
