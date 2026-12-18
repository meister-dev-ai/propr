// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>The Git client that posts the comments of the review pipeline, and the identity that Azure DevOps shows as their author.</summary>
/// <param name="Client">The Git client. It sends a write once.</param>
/// <param name="AuthorId">The identity of the connection, or null when Azure DevOps reported none.</param>
internal sealed record AdoCommentSession(GitHttpClient Client, Guid? AuthorId)
{
    /// <summary>Opens the Git client with the credentials of the client connection.</summary>
    /// <param name="connectionFactory">The factory of the connections.</param>
    /// <param name="organizationUrl">The Azure DevOps organisation URL.</param>
    /// <param name="credentials">The credentials of the client connection, or null for the credential of the installation.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<AdoCommentSession> OpenAsync(
        VssConnectionFactory connectionFactory,
        string organizationUrl,
        AdoConnectionCredentials? credentials,
        CancellationToken ct)
    {
        var connection = await connectionFactory.GetCommentConnectionAsync(organizationUrl, credentials, ct);
        await connection.ConnectAsync(ct);
        return new AdoCommentSession(await connection.GetClientAsync<GitHttpClient>(ct), connection.AuthorizedIdentity?.Id);
    }
}
