// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Chat;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The chat reads with the connection of the client. A type of the chat that reached the personal tokens could read what
///     only the user may read, or write in the name of the user.
/// </summary>
public sealed class ChatDependencyTests
{
    [Fact]
    public void NoTypeOfTheChatReachesPersonalTokensOrWriteAccess()
    {
        var chatTypes = typeof(ChatTurnRunner).Assembly.GetTypes()
            .Concat(typeof(ChatConversationStore).Assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.Namespace?.Contains(".Features.Chat", StringComparison.Ordinal) == true)
            .ToList();

        var reached = Reach(chatTypes);

        // The walk follows the classes that the tools use, so it would find a token behind them.
        Assert.Contains(typeof(ChatPullRequestReader), chatTypes);
        Assert.Contains(typeof(PullRequestViewContentService), reached);
        Assert.Contains(typeof(PullRequestViewService), reached);
        Assert.DoesNotContain(
            reached,
            type => type == typeof(PullRequestWriteAccess)
                    || type.Namespace?.StartsWith(typeof(IPersonalScmCredentialStore).Namespace!, StringComparison.Ordinal) == true);
    }

    // The types of the constructor parameters, and those of every class among them.
    private static HashSet<Type> Reach(IEnumerable<Type> start)
    {
        var reached = new HashSet<Type>();
        var open = new Queue<Type>(start);
        while (open.TryDequeue(out var type))
        {
            foreach (var parameter in type.GetConstructors().SelectMany(constructor => constructor.GetParameters()))
            {
                foreach (var dependency in Flatten(parameter.ParameterType))
                {
                    if (dependency.Namespace?.StartsWith("MeisterDev.", StringComparison.Ordinal) == true && reached.Add(dependency))
                    {
                        open.Enqueue(dependency);
                    }
                }
            }
        }

        return reached;
    }

    private static IEnumerable<Type> Flatten(Type type) => type.IsGenericType ? type.GetGenericArguments().SelectMany(Flatten).Append(type) : [type];
}
