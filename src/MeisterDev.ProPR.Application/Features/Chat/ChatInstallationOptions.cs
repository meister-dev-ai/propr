// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The installation settings and fixed limits of the chat.</summary>
public sealed class ChatInstallationOptions
{
    /// <summary>The installation variable that decides for tenants whose chat policy is the installation default.</summary>
    public const string AllowedByDefaultSetting = "CHAT_ALLOWED_BY_DEFAULT";

    /// <summary>The installation variable that sets the retention period of conversations for tenants that set none.</summary>
    public const string RetentionDaysSetting = "CHAT_RETENTION_DAYS";

    /// <summary>The retention period in days when neither the tenant nor the installation sets one.</summary>
    public const int DefaultRetentionDays = 30;

    /// <summary>The shortest retention period in days that a tenant or the installation can set.</summary>
    public const int MinRetentionDays = 1;

    /// <summary>The longest retention period in days that a tenant or the installation can set.</summary>
    public const int MaxRetentionDays = 365;

    /// <summary>The most characters that one message of a user can hold.</summary>
    public const int MaxMessageCharacters = 16_000;

    /// <summary>Whether tenants whose chat policy is the installation default can chat. False by default.</summary>
    public bool AllowedByDefault { get; set; }

    /// <summary>The retention period in days for tenants that set none.</summary>
    public int RetentionDays { get; set; } = DefaultRetentionDays;

    /// <summary>
    ///     Reads both installation variables. A value that is no boolean, no whole number or lies outside 1 to 365 days
    ///     counts as absent, so a typing error leaves the default in place.
    /// </summary>
    /// <param name="allowedByDefault">The raw value of <see cref="AllowedByDefaultSetting" />.</param>
    /// <param name="retentionDays">The raw value of <see cref="RetentionDaysSetting" />.</param>
    public void Apply(string? allowedByDefault, string? retentionDays)
    {
        if (bool.TryParse(allowedByDefault, out var allowed))
        {
            this.AllowedByDefault = allowed;
        }

        if (int.TryParse(retentionDays, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && IsValidRetention(days))
        {
            this.RetentionDays = days;
        }
    }

    /// <summary>Whether a tenant or the installation can set this retention period.</summary>
    /// <param name="days">The retention period in days.</param>
    public static bool IsValidRetention(int days) => days is >= MinRetentionDays and <= MaxRetentionDays;
}
