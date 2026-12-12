// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>The clients a caller of the pull request endpoints reaches, the grants that reach them, or the refusal.</summary>
/// <param name="Caller">The clients the caller reaches.</param>
/// <param name="Grants">For a platform administrator, the grants of the reached clients; the reads under an elevation are recorded.</param>
/// <param name="Refusal">The answer when the caller may not read a requested client.</param>
internal sealed record ResolvedPullRequestCaller(PullRequestHubCaller Caller, IReadOnlyList<ContentAccessGrant> Grants, IActionResult? Refusal);

/// <summary>
///     Resolves the clients that a caller of the pull request list and of the PR view reaches. A user reaches the clients
///     of their roles, viewers included, because reading pull requests changes nothing. A platform administrator reaches
///     the clients whose content the administrator may read: the clients of the System tenant and the clients an
///     elevation covers. A role that the administrator holds on a client grants no content.
/// </summary>
internal static class PullRequestHubCallers
{
    /// <summary>
    ///     Resolves the clients of the caller. With a requested client, a platform administrator reaches only that
    ///     client, and is refused when no elevation covers it.
    /// </summary>
    public static async Task<ResolvedPullRequestCaller> ResolveAsync(HttpContext ctx, Guid? clientId, CancellationToken ct)
    {
        if (!PlatformAdminContent.AppliesTo(ctx))
        {
            return new ResolvedPullRequestCaller(PullRequestHubCaller.WithRoles(AuthHelpers.GetClientRoles(ctx)), [], null);
        }

        if (clientId is { } requested)
        {
            var grant = (await PlatformAdminContent.ResolveAsync(ctx, [requested], ct)).FirstOrDefault();
            if (grant is { Kind: ContentAccessKind.Refused })
            {
                return new ResolvedPullRequestCaller(PullRequestHubCaller.PlatformAdministrator([]), [], PlatformAdminContent.Refusal(grant));
            }

            return grant is null
                ? new ResolvedPullRequestCaller(PullRequestHubCaller.PlatformAdministrator([]), [], null)
                : new ResolvedPullRequestCaller(PullRequestHubCaller.PlatformAdministrator([requested]), [grant], null);
        }

        return await ResolveReadableAsync(ctx, null, ct);
    }

    /// <summary>
    ///     Resolves every client the caller reaches. A required client must be one of them: a user without a role on it is
    ///     refused with 403, and a platform administrator whom no elevation covers for it is refused with 403 and the code
    ///     <c>elevation_required</c>.
    /// </summary>
    public static async Task<ResolvedPullRequestCaller> ResolveReadableAsync(HttpContext ctx, Guid? requiredClientId, CancellationToken ct)
    {
        if (!PlatformAdminContent.AppliesTo(ctx))
        {
            var roles = AuthHelpers.GetClientRoles(ctx);
            var refusal = requiredClientId is { } required
                ? AuthHelpers.RequireClientRole(ctx, required, ClientRole.ClientViewer)
                : null;
            return new ResolvedPullRequestCaller(PullRequestHubCaller.WithRoles(roles), [], refusal);
        }

        var readable = (await PlatformAdminContent.ResolveReadableAsync(ctx, ct))
            .Where(grant => grant.Kind != ContentAccessKind.Refused)
            .ToList();
        if (requiredClientId is { } requiredByAdministrator && readable.All(grant => grant.ClientId != requiredByAdministrator))
        {
            var grant = (await PlatformAdminContent.ResolveAsync(ctx, [requiredByAdministrator], ct)).FirstOrDefault();
            if (grant is null)
            {
                return new ResolvedPullRequestCaller(
                    PullRequestHubCaller.PlatformAdministrator([]), [], new NotFoundObjectResult(new { error = "The client does not exist." }));
            }

            if (grant.Kind == ContentAccessKind.Refused)
            {
                return new ResolvedPullRequestCaller(PullRequestHubCaller.PlatformAdministrator([]), [], PlatformAdminContent.Refusal(grant));
            }

            readable.Add(grant);
        }

        return new ResolvedPullRequestCaller(PullRequestHubCaller.PlatformAdministrator(readable.Select(grant => grant.ClientId).ToHashSet()), readable, null);
    }
}
