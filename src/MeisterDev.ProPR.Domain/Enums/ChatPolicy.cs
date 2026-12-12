// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>
///     Whether the users of a tenant's clients can chat about pull requests and repositories. A chat sends repository
///     content to an AI provider and spends the client's budget, so a tenant administrator decides it for the tenant.
/// </summary>
public enum ChatPolicy
{
    /// <summary>
    ///     (Default) The tenant states no policy, and the installation variable <c>CHAT_ALLOWED_BY_DEFAULT</c>
    ///     decides. The System tenant of a Community installation always reads this way, because nobody can edit it.
    /// </summary>
    InstallationDefault = 0,

    /// <summary>The tenant's clients can chat even when the installation variable is off.</summary>
    Allowed = 1,

    /// <summary>
    ///     ProPR refuses every chat request of the tenant's clients. The stored chat settings stay, so allowing chat
    ///     again restores them.
    /// </summary>
    Forbidden = 2,
}

/// <summary>Resolves a stated chat policy against the installation variable.</summary>
public static class ChatPolicyExtensions
{
    /// <summary>Whether the tenant's clients can chat under this policy.</summary>
    /// <param name="policy">The tenant's stated policy.</param>
    /// <param name="installationDefault">The value of <c>CHAT_ALLOWED_BY_DEFAULT</c>.</param>
    public static bool AllowsChat(this ChatPolicy policy, bool installationDefault)
    {
        return policy switch
        {
            ChatPolicy.Allowed => true,
            ChatPolicy.Forbidden => false,
            _ => installationDefault,
        };
    }
}
