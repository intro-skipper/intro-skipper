// SPDX-FileCopyrightText: 2022 ConfusedPolarBear
// SPDX-FileCopyrightText: 2024-2026 Kilian von Pflugk
// SPDX-FileCopyrightText: 2024 AbandonedCart
// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using IntroSkipper.Analyzers;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IntroSkipper.Tests;

public class TestChromaprintAnalyzer
{
    // Two fingerprints of 200 samples (25 s) that differ over [gapStart, gapEnd) (shift 0). Starts
    // are past the 5 s snap-to-zero window unless a run begins at sample 0. Runs under 8 s
    // (65 samples) never join across a gap longer than MaximumTimeSkip.
    [Theory]
    [InlineData(50, 52, 0.2, 52, 199)]   // the later, longer run wins
    [InlineData(150, 152, 0.2, 0, 149)]  // the earlier, longer run wins
    [InlineData(60, 140, 0.2, 0, 59)]    // equal-length runs: the earlier one wins
    [InlineData(100, 101, 0.3, 0, 199)]  // a gap within MaximumTimeSkip does not split the run
    public void CompareEpisodes_SelectsTheLongestContiguousRun(int gapStart, int gapEnd, double maximumTimeSkip, int expectedStartSample, int expectedEndSample)
    {
        var lhs = Enumerable.Range(0, 200).Select(i => (uint)(0x1000 + (i * 0x100))).ToArray();
        var rhs = lhs.Select((point, i) => i >= gapStart && i < gapEnd ? point ^ 0xFFu : point).ToArray();
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            null!,
            null!,
            DatabaseTestHelpers.CreateTempSegmentDatabase(),
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumFingerprintPointDifferences = 0,
                MaximumTimeSkip = maximumTimeSkip,
                InvertedIndexShift = 0,
            });

        var (left, right) = analyzer.CompareEpisodes(Guid.NewGuid(), lhs, Guid.NewGuid(), rhs);

        Assert.Equal(expectedStartSample * ChromaprintConstants.SampleDuration, left.Start);
        Assert.Equal(expectedEndSample * ChromaprintConstants.SampleDuration, left.End);
        Assert.Equal(left.Start, right.Start);
        Assert.Equal(left.End, right.End);
    }

    // Two fingerprints of 600 samples (74 s) that differ over each [start, end) pair in gaps; the
    // second starts with `shift` unrelated samples. A sample is about 0.124 s, so 8 s is about 65
    // samples, and a gap runs from the last similar sample before it to the first after it. The
    // comparison with the episodes swapped, a negative shift, mirrors it.
    [Theory]
    [InlineData(new[] { 100, 140 }, 120, 0, 0, 599)]   // 5.1 s gap after a 12.3 s run: joined
    [InlineData(new[] { 100, 160 }, 120, 0, 160, 599)] // 7.6 s gap, over half the 12.3 s run: the longer run wins
    [InlineData(new[] { 50, 60 }, 120, 0, 60, 599)]    // 1.4 s gap after a 6.1 s run: too short to join
    [InlineData(new[] { 480, 520 }, 120, 0, 0, 479)]   // 5.1 s gap before a 9.8 s run: the shorter run sets the limit
    [InlineData(new[] { 70, 100, 170, 220 }, 120, 0, 0, 599)]  // 8.5 s, 8.5 s, 47 s: the first two join, then the pair joins the third
    [InlineData(new[] { 380, 430, 500, 530 }, 120, 0, 0, 599)] // the same runs in reverse order join the same way
    [InlineData(new[] { 100, 140 }, 60, 0, 140, 599)]  // the joined run would pass MaximumIntroDuration: no join
    [InlineData(new[] { 0, 30, 130, 170 }, 72, 0, 170, 599)] // 70.5 s, but 74.2 s once its 3.7 s start snaps to 0: no join
    [InlineData(new[] { 0, 50, 150, 190 }, 120, 7, 50, 599)] // joined on a shifted alignment, which compares all 600 overlapping samples
    public void CompareEpisodes_JoinsALongGapOnlyBetweenTwoLongRuns(int[] gaps, int maximumIntroDuration, int shift, int expectedStartSample, int expectedEndSample)
    {
        var lhs = Enumerable.Range(0, 600).Select(i => (uint)(0x1000 + (i * 0x100))).ToArray();
        var differs = gaps.Chunk(2).ToArray();
        var rhs = Enumerable.Range(0, shift).Select(i => 0xF0000000u + (uint)i)
            .Concat(lhs.Select((point, i) => differs.Any(gap => i >= gap[0] && i < gap[1]) ? point ^ 0xFFu : point))
            .ToArray();
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            null!,
            null!,
            DatabaseTestHelpers.CreateTempSegmentDatabase(),
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumIntroDuration = maximumIntroDuration,
                MaximumFingerprintPointDifferences = 0,
                MaximumTimeSkip = 0.2,
                InvertedIndexShift = 0,
            });

        var (left, right) = analyzer.CompareEpisodes(Guid.NewGuid(), lhs, Guid.NewGuid(), rhs);

        Assert.Equal(expectedStartSample * ChromaprintConstants.SampleDuration, left.Start);
        Assert.Equal(expectedEndSample * ChromaprintConstants.SampleDuration, left.End);
        Assert.Equal((expectedStartSample + shift) * ChromaprintConstants.SampleDuration, right.Start);
        Assert.Equal((expectedEndSample + shift) * ChromaprintConstants.SampleDuration, right.End);

        var (swappedLeft, swappedRight) = analyzer.CompareEpisodes(Guid.NewGuid(), rhs, Guid.NewGuid(), lhs);

        Assert.Equal((right.Start, right.End), (swappedLeft.Start, swappedLeft.End));
        Assert.Equal((left.Start, left.End), (swappedRight.Start, swappedRight.End));
    }

    // Equal lengths on a shifted alignment: the shift costs the offset side its last samples,
    // so the comparison must stop at the end of the shorter overlap rather than read past it.
    [Fact]
    public void CompareEpisodes_ShiftedAlignmentOfEqualLengths_StopsAtTheEndOfTheOverlap()
    {
        const int Shift = 7;
        var lhs = Enumerable.Range(0, 600).Select(i => (uint)(0x1000 + (i * 0x100))).ToArray();
        var rhs = Enumerable.Range(0, Shift).Select(i => 0xF0000000u + (uint)i).Concat(lhs.Take(lhs.Length - Shift)).ToArray();
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            null!,
            null!,
            DatabaseTestHelpers.CreateTempSegmentDatabase(),
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumIntroDuration = 120,
                MaximumFingerprintPointDifferences = 0,
                InvertedIndexShift = 0,
            });

        var (left, right) = analyzer.CompareEpisodes(Guid.NewGuid(), lhs, Guid.NewGuid(), rhs);

        Assert.Equal((lhs.Length - Shift - 1) * ChromaprintConstants.SampleDuration, left.End);
        Assert.Equal((rhs.Length - 1) * ChromaprintConstants.SampleDuration, right.End);
    }

    // The longest region, a roll, sits at 130-290 s in one episode and 135-295 s in the other.
    // The second region matched on another alignment, as a styled end-title sequence of a
    // different length per episode does before the roll.
    [Theory]
    [InlineData(AnalysisMode.Credits, 20, 125, 15, 120, 1000, 20, 290, 15, 295)]     // 5 s and 15 s gaps before: joined
    [InlineData(AnalysisMode.Credits, 300, 340, 310, 350, 1000, 130, 340, 135, 350)] // 10 s and 15 s gaps after: joined
    [InlineData(AnalysisMode.Credits, 20, 125, 5, 110, 1000, 130, 290, 135, 295)]    // 25 s gap in one episode: a scene between, kept apart
    [InlineData(AnalysisMode.Credits, 315, 340, 320, 345, 1000, 130, 290, 135, 295)] // 25 s gaps after the roll: kept apart
    [InlineData(AnalysisMode.Credits, 20, 125, 300, 405, 1000, 130, 290, 135, 295)]  // before the roll in one episode, after it in the other
    [InlineData(AnalysisMode.Credits, 20, 125, 15, 120, 250, 130, 290, 135, 295)]    // the joined region would pass the maximum
    [InlineData(AnalysisMode.Credits, 6, 125, 2, 120, 294, 130, 290, 135, 295)]      // 293 s, but 295 s once its 2 s start snaps to 0
    [InlineData(AnalysisMode.Introduction, 20, 125, 15, 120, 1000, 130, 290, 135, 295)] // only credits join across alignments
    public void SelectSharedRegion_JoinsCreditsRegionsOfTwoAlignmentsWithinTheMergeGap(
        AnalysisMode mode,
        double otherLhsStart,
        double otherLhsEnd,
        double otherRhsStart,
        double otherRhsEnd,
        double maximumDuration,
        double expectedLhsStart,
        double expectedLhsEnd,
        double expectedRhsStart,
        double expectedRhsEnd)
    {
        var (left, right) = ChromaprintAnalyzer.SelectSharedRegion(
            Guid.NewGuid(),
            [new TimeRange(130, 290), new TimeRange(otherLhsStart, otherLhsEnd)],
            Guid.NewGuid(),
            [new TimeRange(135, 295), new TimeRange(otherRhsStart, otherRhsEnd)],
            mode,
            maximumDuration);

        Assert.Equal((expectedLhsStart, expectedLhsEnd), (left.Start, left.End));
        Assert.Equal((expectedRhsStart, expectedRhsEnd), (right.Start, right.End));
    }

    // The same roll with several regions of other alignments, each given as (lhs start, lhs end,
    // rhs start, rhs end) in list order. The result must not depend on that order.
    [Theory]
    [InlineData(new double[] { 60, 100, 55, 95, 105, 125, 100, 120 }, 1000, 60, 290, 55, 295)]  // the far region joins once the near one has
    [InlineData(new double[] { 112, 120, 117, 125, 40, 118, 45, 123 }, 1000, 40, 290, 45, 295)] // a fragment first does not shut out the region it overlaps
    [InlineData(new double[] { 40, 118, 45, 123, 112, 120, 117, 125 }, 1000, 40, 290, 45, 295)] // the same regions the other way round
    [InlineData(new double[] { 110, 180, 120, 190, 120, 190, 110, 180 }, 1000, 110, 290, 110, 295)] // starts that cross between the episodes both join
    [InlineData(new double[] { 120, 190, 110, 180, 110, 180, 120, 190 }, 1000, 110, 290, 110, 295)] // the same the other way round
    [InlineData(new double[] { 295, 320, 300, 325, 60, 125, 65, 130 }, 240, 60, 290, 65, 295)]  // two joins that fit apart but not together: the longer region
    [InlineData(new double[] { 60, 125, 65, 130, 295, 320, 300, 325 }, 240, 60, 290, 65, 295)]  // the same the other way round
    public void SelectSharedRegion_JoinsCreditsRegionsWhateverTheirOrder(double[] others, double maximumDuration, double expectedLhsStart, double expectedLhsEnd, double expectedRhsStart, double expectedRhsEnd)
    {
        var regions = others.Chunk(4).ToArray();
        var (left, right) = ChromaprintAnalyzer.SelectSharedRegion(
            Guid.NewGuid(),
            [new TimeRange(130, 290), .. regions.Select(region => new TimeRange(region[0], region[1]))],
            Guid.NewGuid(),
            [new TimeRange(135, 295), .. regions.Select(region => new TimeRange(region[2], region[3]))],
            AnalysisMode.Credits,
            maximumDuration);

        Assert.Equal((expectedLhsStart, expectedLhsEnd), (left.Start, left.End));
        Assert.Equal((expectedRhsStart, expectedRhsEnd), (right.Start, right.End));
    }

    // The roll of the theory above with a region before it, 5 s and 15 s away, and a hard boundary in
    // one episode (-1 for none). A start moved back across a boundary would lose what lies after it;
    // a region after the roll may still reach past one.
    [Theory]
    [InlineData(20, 125, 15, 120, 127, -1, 130, 290, 135, 295)]   // a boundary in the first episode refuses the join
    [InlineData(20, 125, 15, 120, -1, 128, 130, 290, 135, 295)]   // so does one in the second
    [InlineData(20, 125, 15, 120, 10, -1, 20, 290, 15, 295)]      // a boundary before the joined region's start is not crossed
    [InlineData(300, 340, 310, 350, 295, 297, 130, 340, 135, 350)] // a region after the roll joins across one
    public void SelectSharedRegion_NeverMovesACreditsStartBackAcrossAHardBoundary(double otherLhsStart, double otherLhsEnd, double otherRhsStart, double otherRhsEnd, double lhsBoundary, double rhsBoundary, double expectedLhsStart, double expectedLhsEnd, double expectedRhsStart, double expectedRhsEnd)
    {
        var (left, right) = ChromaprintAnalyzer.SelectSharedRegion(
            Guid.NewGuid(),
            [new TimeRange(130, 290), new TimeRange(otherLhsStart, otherLhsEnd)],
            Guid.NewGuid(),
            [new TimeRange(135, 295), new TimeRange(otherRhsStart, otherRhsEnd)],
            AnalysisMode.Credits,
            1000,
            lhsBoundary < 0 ? [] : [lhsBoundary],
            rhsBoundary < 0 ? [] : [rhsBoundary]);

        Assert.Equal((expectedLhsStart, expectedLhsEnd), (left.Start, left.End));
        Assert.Equal((expectedRhsStart, expectedRhsEnd), (right.Start, right.End));
    }

    // A longest region of 130-260 s and 131-261 s, leading titles at 0-125 s and a short trailing
    // match at 265-299.8 s and 264.5-299.3 s. Either join fits the 299 s maximum, both together do
    // not, and the leading titles, the longer region, join whichever order the alignments came in.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SelectSharedRegion_PrefersTheLongerOfTwoJoinsThatOnlyFitApart(bool leadingFirst)
    {
        (TimeRange Lhs, TimeRange Rhs) leading = (new TimeRange(0, 125), new TimeRange(0, 125));
        (TimeRange Lhs, TimeRange Rhs) trailing = (new TimeRange(265, 299.8), new TimeRange(264.5, 299.3));
        var others = leadingFirst ? new[] { leading, trailing } : [trailing, leading];

        var (left, right) = ChromaprintAnalyzer.SelectSharedRegion(
            Guid.NewGuid(),
            [new TimeRange(130, 260), .. others.Select(other => other.Lhs)],
            Guid.NewGuid(),
            [new TimeRange(131, 261), .. others.Select(other => other.Rhs)],
            AnalysisMode.Credits,
            299);

        Assert.Equal((0.0, 260.0), (left.Start, left.End));
        Assert.Equal((0.0, 261.0), (right.Start, right.End));
    }

    // Covers exact matches, every offset within InvertedIndexShift, unsigned wrap-around at 0 and
    // uint.MaxValue, and offsets just outside the window so the near-point bit filter never drops
    // a valid shift.
    [Theory]
    [InlineData(2, 0x100000u, 0, true)]
    [InlineData(2, 0x100000u, 1, true)]
    [InlineData(2, 0x100000u, 2, true)]
    [InlineData(2, 0x100000u, -1, true)]
    [InlineData(2, 0x100000u, -2, true)]
    [InlineData(2, 0x100000u, 3, false)]
    [InlineData(2, 0x100000u, -3, false)]
    [InlineData(2, 0u, -1, true)]
    [InlineData(2, 0u, -2, true)]
    [InlineData(2, 0u, -3, false)]
    [InlineData(2, uint.MaxValue, 1, true)]
    [InlineData(2, uint.MaxValue, 2, true)]
    [InlineData(2, uint.MaxValue, 3, false)]
    [InlineData(0, 0x100000u, 0, true)]
    [InlineData(0, 0x100000u, 1, false)]
    [InlineData(0, 0x100000u, -1, false)]
    [InlineData(33, 0x100000u, 33, true)]
    [InlineData(33, 0x100000u, 34, false)]
    [InlineData(-1, 0x100000u, 0, false)]
    public void CompareEpisodes_NearFilterMatchesValuesWithinShiftIncludingWrapAround(
        int shiftWindow,
        uint lhsBase,
        int rhsDelta,
        bool expectsMatch)
    {
        uint[] lhs = [.. Enumerable.Range(0, 200).Select(i => i == 0 ? lhsBase : unchecked(0x100000u + ((uint)i * 0x1000u)))];
        uint[] rhs = [.. lhs.Select((point, i) => i == 0 ? unchecked((uint)(lhsBase + rhsDelta)) : unchecked(point + 0x100u))];
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            null!,
            null!,
            DatabaseTestHelpers.CreateTempSegmentDatabase(),
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumFingerprintPointDifferences = 32,
                InvertedIndexShift = shiftWindow,
            });

        var (left, right) = analyzer.CompareEpisodes(Guid.NewGuid(), lhs, Guid.NewGuid(), rhs);

        if (expectsMatch)
        {
            Assert.True(left.Valid);
            Assert.Equal(0, left.Start);
            Assert.Equal(199 * ChromaprintConstants.SampleDuration, left.End);
            Assert.Equal((left.Start, left.End), (right.Start, right.End));
        }
        else
        {
            Assert.False(left.Valid);
            Assert.False(right.Valid);
        }
    }

    [Fact]
    public void CompareEpisodes_RebuildsCachedNearFilterWhenShiftWindowWidens()
    {
        // Offset by 8 so index 0 falls in a different NearBit bucket (value >> 3); reusing a
        // cached shift-0 filter after widening to 8 would miss the match.
        var lhsId = Guid.NewGuid();
        var rhsId = Guid.NewGuid();
        uint[] lhs = [.. Enumerable.Range(0, 200).Select(i => 0x100000u + ((uint)i * 0x1000u))];
        uint[] rhs = [.. lhs.Select((point, i) => i == 0 ? point + 8u : point + 0x100u)];
        var config = new PluginConfiguration
        {
            MinimumIntroDuration = 1,
            MaximumFingerprintPointDifferences = 32,
            InvertedIndexShift = 0,
        };
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            null!,
            null!,
            DatabaseTestHelpers.CreateTempSegmentDatabase(),
            config);

        var (narrowLeft, narrowRight) = analyzer.CompareEpisodes(lhsId, lhs, rhsId, rhs);
        Assert.False(narrowLeft.Valid);
        Assert.False(narrowRight.Valid);

        config.InvertedIndexShift = 8;
        var (wideLeft, wideRight) = analyzer.CompareEpisodes(lhsId, lhs, rhsId, rhs);
        Assert.True(wideLeft.Valid);
        Assert.Equal(0, wideLeft.Start);
        Assert.Equal(199 * ChromaprintConstants.SampleDuration, wideLeft.End);
        Assert.Equal((wideLeft.Start, wideLeft.End), (wideRight.Start, wideRight.End));
    }

    [Fact]
    public void CompareEpisodes_DoesNotMatchDigitalSilencePoint()
    {
        const uint DigitalSilence = 0x256df977u;
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            null!,
            null!,
            DatabaseTestHelpers.CreateTempSegmentDatabase(),
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumFingerprintPointDifferences = 6,
                InvertedIndexShift = 1,
            });

        // Two silent fingerprints share no audio.
        var silent = Enumerable.Repeat(DigitalSilence, 200).ToArray();
        var (silentLeft, silentRight) = analyzer.CompareEpisodes(Guid.NewGuid(), silent, Guid.NewGuid(), silent);
        Assert.False(silentLeft.Valid);
        Assert.False(silentRight.Valid);

        // A point within MaximumFingerprintPointDifferences bits of digital silence does not match it either.
        var nearSilent = Enumerable.Repeat(DigitalSilence ^ 1u, 200).ToArray();
        var (nearLeft, nearRight) = analyzer.CompareEpisodes(Guid.NewGuid(), silent, Guid.NewGuid(), nearSilent);
        Assert.False(nearLeft.Valid);
        Assert.False(nearRight.Valid);

        // Shared audio surrounded by digital silence matches only the audio range.
        var lhs = Enumerable.Repeat(DigitalSilence, 50)
            .Concat(Enumerable.Range(0, 100).Select(i => 0x1000u + ((uint)i * 0x100u)))
            .Concat(Enumerable.Repeat(DigitalSilence, 50))
            .ToArray();
        var (audioLeft, audioRight) = analyzer.CompareEpisodes(Guid.NewGuid(), lhs, Guid.NewGuid(), lhs);
        Assert.True(audioLeft.Valid);
        Assert.Equal(50 * ChromaprintConstants.SampleDuration, audioLeft.Start);
        Assert.Equal(149 * ChromaprintConstants.SampleDuration, audioLeft.End);
        Assert.Equal((audioLeft.Start, audioLeft.End), (audioRight.Start, audioRight.End));
    }
}
