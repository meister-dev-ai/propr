// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Support;

namespace MeisterDev.ProPR.Application.Tests.Support;

/// <summary>
///     The hunk reader takes the line ranges of each side from the hunk headers, with a count of 1 where the header leaves
///     it out, and a side without lines covers none.
/// </summary>
public sealed class UnifiedDiffHunksTests
{
    private const string Edited = """
                                  diff --git a/src/cart.ts b/src/cart.ts
                                  --- a/src/cart.ts
                                  +++ b/src/cart.ts
                                  @@ -10,3 +10,4 @@ export function total()
                                   const items = cart.items;
                                  -const rate = 0.1;
                                  +const rate = 0.15;
                                  +const cap = 50;
                                   return items;
                                  @@ -40 +41 @@
                                  -old
                                  +new
                                  \ No newline at end of file
                                  """;

    [Fact]
    public void ReadsBothSidesOfEachHunk_WithACountOfOneWhereTheHeaderLeavesItOut()
    {
        var hunks = UnifiedDiffHunks.Read(Edited).ToList();

        Assert.Equal([new UnifiedDiffHunk(10, 3, 10, 4), new UnifiedDiffHunk(40, 1, 41, 1)], hunks);
    }

    [Theory]
    [InlineData(false, 10, 13, true)]
    [InlineData(false, 14, 14, false)]
    [InlineData(true, 12, 12, true)]
    [InlineData(true, 13, 13, false)]
    [InlineData(false, 41, 41, true)]
    [InlineData(false, 12, 41, false)]
    [InlineData(false, 13, 11, false)]
    public void CoversTheLinesOfOneHunkOnTheirSide(bool oldSide, int first, int last, bool covered)
    {
        Assert.Equal(covered, UnifiedDiffHunks.Covers(Edited, oldSide, first, last));
    }

    [Fact]
    public void ReadsTheLinesOfTheHunksWithTheirNumbers_WithoutTheHeadersAndTheMarkerOfAMissingNewline()
    {
        // A removed line that starts with two dashes looks like a file header.
        const string WithDashes = "--- a/q.sql\r\n+++ b/q.sql\r\n@@ -1,2 +1 @@\r\n--- comment\r\n select 1;\r\n";

        Assert.Equal(
            [
                new UnifiedDiffLine(10, 10, "const items = cart.items;"),
                new UnifiedDiffLine(11, null, "const rate = 0.1;"),
                new UnifiedDiffLine(null, 11, "const rate = 0.15;"),
                new UnifiedDiffLine(null, 12, "const cap = 50;"),
                new UnifiedDiffLine(12, 13, "return items;"),
                new UnifiedDiffLine(40, null, "old"),
                new UnifiedDiffLine(null, 41, "new"),
            ],
            UnifiedDiffHunks.Lines(Edited));
        Assert.Equal([new UnifiedDiffLine(1, null, "-- comment"), new UnifiedDiffLine(2, 1, "select 1;")], UnifiedDiffHunks.Lines(WithDashes));
        Assert.Empty(UnifiedDiffHunks.Lines(null));
    }

    [Fact]
    public void AnAddedFileHasNoOldLines_AndADeletedFileNoNewLines()
    {
        const string Added = "--- /dev/null\n+++ b/src/discounts.ts\n@@ -0,0 +1,3 @@\n+a\n+b\n+c\n";
        const string Deleted = "--- a/src/legacy.ts\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-a\n-b\n";

        Assert.True(UnifiedDiffHunks.Covers(Added, false, 1, 3));
        Assert.False(UnifiedDiffHunks.Covers(Added, true, 1, 1));
        Assert.True(UnifiedDiffHunks.Covers(Deleted, true, 2, 2));
        Assert.False(UnifiedDiffHunks.Covers(Deleted, false, 1, 1));
    }

    [Fact]
    public void ADiffWithoutHunksCoversNoLine()
    {
        Assert.Empty(UnifiedDiffHunks.Read("--- a/src/prices.ts\n+++ b/src/pricing.ts\n"));
        Assert.Empty(UnifiedDiffHunks.Read(null));
        Assert.False(UnifiedDiffHunks.Covers(string.Empty, false, 1, 1));
    }
}
