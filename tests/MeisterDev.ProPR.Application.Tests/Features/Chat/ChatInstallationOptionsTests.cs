// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatInstallationOptionsTests
{
    [Fact]
    public void WithoutTheVariablesChatIsOffAndConversationsStayThirtyDays()
    {
        var options = new ChatInstallationOptions();

        options.Apply(null, null);

        Assert.False(options.AllowedByDefault);
        Assert.Equal(30, options.RetentionDays);
    }

    [Fact]
    public void ValidValuesAreApplied()
    {
        var options = new ChatInstallationOptions();

        options.Apply("true", "365");

        Assert.True(options.AllowedByDefault);
        Assert.Equal(365, options.RetentionDays);
    }

    // Each variable is read on its own: a set or invalid value of one leaves the other at its default or its value.
    [Theory]
    [InlineData("true", null, true, 30)]
    [InlineData("TRUE", "thirty", true, 30)]
    [InlineData(null, "14", false, 14)]
    [InlineData("maybe", "1", false, 1)]
    [InlineData("false", "365", false, 365)]
    public void EachVariableIsReadOnItsOwn(string? allowed, string? days, bool expectedAllowed, int expectedDays)
    {
        var options = new ChatInstallationOptions();

        options.Apply(allowed, days);

        Assert.Equal(expectedAllowed, options.AllowedByDefault);
        Assert.Equal(expectedDays, options.RetentionDays);
    }

    [Theory]
    [InlineData("yes", "0")]
    [InlineData("1", "366")]
    [InlineData("", "thirty")]
    public void AnInvalidValueCountsAsAbsent(string allowed, string days)
    {
        var options = new ChatInstallationOptions();

        options.Apply(allowed, days);

        Assert.False(options.AllowedByDefault);
        Assert.Equal(30, options.RetentionDays);
    }
}
