// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The installation variables that limit turns.</summary>
public sealed class ChatTurnOptionsTests
{
    [Fact]
    public void EachVariableSetsItsLimit()
    {
        var values = new Dictionary<string, string?>
        {
            [ChatTurnOptions.MaxRunningTurnsPerInstanceSetting] = "2",
            [ChatTurnOptions.MaxToolCallsPerTurnSetting] = "3",
            [ChatTurnOptions.MaxModelCallsPerTurnSetting] = "4",
            [ChatTurnOptions.MaxTurnSecondsSetting] = "5",
            [ChatTurnOptions.MaxInputTokensPerTurnSetting] = "6",
            [ChatTurnOptions.MaxToolResultCharactersSetting] = "7",
        };
        var options = new ChatTurnOptions();

        options.Apply(setting => values.GetValueOrDefault(setting));

        Assert.Equal(
            (2, 3, 4, TimeSpan.FromSeconds(5), 6, 7),
            (options.MaxRunningTurnsPerInstance, options.MaxToolCallsPerTurn, options.MaxModelCallsPerTurn, options.MaxTurnDuration,
                options.MaxInputTokensPerTurn, options.MaxToolResultCharacters));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-4")]
    [InlineData("many")]
    [InlineData("2.5")]
    public void AValueThatIsNoWholeNumberAboveZeroKeepsTheDefault(string? value)
    {
        var options = new ChatTurnOptions();

        options.Apply(_ => value);

        Assert.Equal(
            (new ChatTurnOptions().MaxRunningTurnsPerInstance, 24, 12, TimeSpan.FromSeconds(300), 400_000, 16_000),
            (options.MaxRunningTurnsPerInstance, options.MaxToolCallsPerTurn, options.MaxModelCallsPerTurn, options.MaxTurnDuration,
                options.MaxInputTokensPerTurn,
                options.MaxToolResultCharacters));
    }

    [Fact]
    public void ADurationOfTheHostWithAFractionOfASecondStaysWithoutAValue()
    {
        var options = new ChatTurnOptions { MaxTurnDuration = TimeSpan.FromMilliseconds(500) };

        options.Apply(_ => null);

        Assert.Equal(TimeSpan.FromMilliseconds(500), options.MaxTurnDuration);
    }
}
