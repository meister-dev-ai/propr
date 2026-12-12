// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

/// <summary>Tests for the line of a review comment, which Forgejo stores in the numbering of the commit that added it.</summary>
public sealed class ForgejoCommentLineTests
{
    private const string Head = "diff --git a/src/a.ts b/src/a.ts\n--- a/src/a.ts\n+++ b/src/a.ts\n";

    [Theory]
    [InlineData(Head + "@@ -0,0 +1,4 @@\n+first\n+added later\n+commented", null, 3)]
    [InlineData(Head + "@@ -38,3 +40,4 @@ total(cart) {\n context\n-removed\n+commented\n", 0, 41)]
    [InlineData("@@ -7 +9 @@\n-old\n\\ No newline at end of file\n+commented", null, 9)]

    // The excerpt of a comment on several lines ends at the last line, and the line of the comment is the first one.
    [InlineData("@@ -1,2 +5,4 @@\n context\n+commented\n+second\n+last", 2, 6)]
    public void TheLineComesFromTheExcerptOfTheDiff(string hunk, int? extraLines, int expected) =>
        Assert.Equal(expected, ForgejoCommentLine.OnNewSide(2, hunk, extraLines));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no excerpt")]
    [InlineData("@@ -1,2 +5,0 @@")]
    [InlineData("@@ -1,2 +5,1 @@\n context\n-removed")]
    [InlineData("@@ -1,2 +5,1 @@\n context\n-removed\n\\ No newline at end of file")]
    public void ThePositionCountsWithoutALineInTheExcerpt(string? hunk) => Assert.Equal(2, ForgejoCommentLine.OnNewSide(2, hunk));

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public void ACommentOnTheOldSideKeepsItsPosition(int? position) =>
        Assert.Equal(position, ForgejoCommentLine.OnNewSide(position, "@@ -1,2 +5,1 @@\n context"));
}
