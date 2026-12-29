// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.FFmpeg;

namespace IntroSkipper.Analyzers;

/// <summary>
/// Shared recap detection helpers.
/// </summary>
internal static class RecapDetectionHelper
{
    // A sting starting this close to 0:00 opens the episode, so there is no cold open to keep.
    private const double ColdOpenStartThreshold = 5;

    // The fade between a cold open and the recap is looked for this many seconds before the sting.
    private const double ColdOpenLeadInWindow = 10;

    /// <summary>
    /// Seconds of black that end a Chromaprint or subtitle recap. The black that ends a recap is
    /// usually longer than the cuts inside it, though no length separates them every time, and
    /// taking the first long enough run errs early rather than late. Both recap end tokens in
    /// <c>ConfigHasher</c> name it, so changing it bumps both.
    /// </summary>
    internal const double MinimumEndingBlackRun = 2;

    // Shared audio that opens the episode and is closed by black within this many seconds is a
    // network or studio logo. A recap has footage of its own between its sting and the black.
    private const double OpeningCardFadeWindow = 2;

    /// <summary>
    /// Gets the latest timestamp that recap boundary detection should scan.
    /// </summary>
    /// <param name="database">Segment database facade.</param>
    /// <param name="episode">Queued episode.</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The maximum recap boundary in seconds.</returns>
    internal static async Task<double> GetMaximumBoundaryAsync(
        IntroSkipperDatabase database,
        QueuedEpisode episode,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var maximumBoundary = Math.Min(episode.Duration, config.MaximumRecapDetectionDuration);
        var segments = await database.GetSegmentsAsync(
            episode.EpisodeId,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // A recap must end before the earliest stored introduction begins.
        foreach (var segment in segments)
        {
            if (segment.Type == AnalysisMode.Introduction)
            {
                maximumBoundary = Math.Min(maximumBoundary, TickConversions.ToSeconds(segment.StartTicks));
            }
        }

        return maximumBoundary;
    }

    /// <summary>
    /// Scans for recap black frames and applies adaptive threshold normalization to the
    /// full darkness distribution, so every recap consumer shares one definition of "black".
    /// </summary>
    /// <param name="ffmpegService">FFmpeg service.</param>
    /// <param name="episode">Queued episode.</param>
    /// <param name="maxRecapBoundary">The latest timestamp the scan should cover.</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The black frames that satisfy the normalized threshold.</returns>
    internal static async Task<BlackFrame[]> DetectAdaptiveBlackFramesAsync(
        IFFmpegService ffmpegService,
        QueuedEpisode episode,
        double maxRecapBoundary,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        // Request the scan unfiltered (minimum 0): NormalizeThreshold measures the content's
        // baseline darkness from the full distribution before the configured percentage applies.
        var blackFrames = await ffmpegService.DetectBlackFramesAsync(
            episode,
            new TimeRange(0, maxRecapBoundary),
            0,
            AnalysisMode.Recap,
            config,
            cancellationToken).ConfigureAwait(false);
        if (blackFrames.Length == 0)
        {
            return [];
        }

        var (minimum, _) = BlackFrameThresholdHelper.NormalizeThreshold(blackFrames, config.BlackFrameMinimumPercentage);
        return [.. blackFrames.Where(frame => frame.Percentage >= minimum)];
    }

    /// <summary>
    /// Builds a recap from 0 to the latest black frame within the allowed end window.
    /// </summary>
    /// <param name="episodeId">Episode id.</param>
    /// <param name="blackFrames">Black frames from the recap scan window.</param>
    /// <param name="minimumRecapEnd">Earliest allowed recap end in seconds.</param>
    /// <param name="maximumRecapBoundary">Latest allowed recap end in seconds.</param>
    /// <returns>The recap, or <see langword="null"/> when no black frame closes it.</returns>
    internal static Segment? BuildRecapFromBlackFrames(
        Guid episodeId,
        IReadOnlyList<BlackFrame> blackFrames,
        double minimumRecapEnd,
        double maximumRecapBoundary)
    {
        var end = LatestBlackFrameTime(blackFrames, minimumRecapEnd, maximumRecapBoundary);
        return end is null ? null : new Segment(episodeId, new TimeRange(0, end.Value));
    }

    /// <summary>
    /// Builds a recap around a shared Chromaprint sting. The end is the start of the first black
    /// run of at least <see cref="MinimumEndingBlackRun"/> seconds (<see cref="FirstBlackRunStart"/>)
    /// that starts after both the sting and <paramref name="minimumRecapDuration"/>, and no later
    /// than the boundary. The latest black frame before the boundary, where the black-frame
    /// fallback ends, often lies in a dark cold open or a network card after the recap. The start
    /// is 0 unless <paramref name="anchorToColdOpen"/> is set and the sting begins after
    /// <see cref="ColdOpenStartThreshold"/>; then it is the latest black frame within
    /// <see cref="ColdOpenLeadInWindow"/> before the sting, or the sting start when there is none.
    /// An anchored recap shorter than <paramref name="minimumRecapDuration"/> is rejected.
    /// A sting that opens the episode and is closed by black right away is a logo, which gives no
    /// recap (<see cref="IsOpeningCard"/>).
    /// The caller still runs the result through <see cref="TimeAdjustmentHelper"/>, so a start
    /// within the configured snap threshold of 0 snaps back to 0 and the intro start offset applies.
    /// Changing the end rule needs a new recap sting end token in <c>ConfigHasher</c>.
    /// </summary>
    /// <param name="episodeId">Episode id.</param>
    /// <param name="sting">Shared sting region for this episode.</param>
    /// <param name="blackFrames">Black frames from the recap scan window, in frame order.</param>
    /// <param name="minimumRecapDuration">Minimum recap length in seconds.</param>
    /// <param name="maximumRecapBoundary">Latest allowed recap end in seconds.</param>
    /// <param name="anchorToColdOpen">Whether a leading cold open moves the start off 0.</param>
    /// <returns>The recap, or <see langword="null"/> when the sting is an opening logo, no black run closes the recap or it is too short.</returns>
    internal static Segment? BuildRecapFromSting(
        Guid episodeId,
        Segment sting,
        IReadOnlyList<BlackFrame> blackFrames,
        int minimumRecapDuration,
        double maximumRecapBoundary,
        bool anchorToColdOpen)
    {
        if (IsOpeningCard(sting, blackFrames))
        {
            return null;
        }

        var end = FirstBlackRunStart(
            blackFrames,
            MinimumEndingBlackRun,
            Math.Max(minimumRecapDuration, Math.Ceiling(sting.End)),
            maximumRecapBoundary);
        if (end is null)
        {
            return null;
        }

        var recap = new Segment(episodeId, new TimeRange(0, end.Value));
        if (!anchorToColdOpen || sting.Start <= ColdOpenStartThreshold)
        {
            return recap;
        }

        recap.Start = LatestBlackFrameTime(blackFrames, sting.Start - ColdOpenLeadInWindow, sting.Start) ?? sting.Start;
        return recap.Duration < minimumRecapDuration ? null : recap;
    }

    /// <summary>
    /// Finds the first black run of at least <paramref name="minimumLength"/> seconds that starts
    /// in the closed interval [<paramref name="earliest"/>, <paramref name="latest"/>].
    /// </summary>
    /// <remarks>
    /// A run is a sequence of black frames with consecutive frame numbers; the recap scan numbers
    /// every decoded frame. A run of n frames lasts n frame intervals, through the start of the
    /// frame after its last, so 48 frames at 23.976 fps make a 2.002 s run. A single frame has no
    /// measurable interval and never counts.
    /// </remarks>
    /// <param name="blackFrames">The black frames from the recap scan, in frame order.</param>
    /// <param name="minimumLength">The shortest run, in seconds, that counts.</param>
    /// <param name="earliest">The earliest run start in seconds.</param>
    /// <param name="latest">The latest run start in seconds.</param>
    /// <returns>The start of the run in seconds, or <see langword="null"/> when no run qualifies.</returns>
    internal static double? FirstBlackRunStart(IReadOnlyList<BlackFrame> blackFrames, double minimumLength, double earliest, double latest)
    {
        foreach (var (start, _) in BlackRuns(blackFrames, minimumLength))
        {
            if (start >= earliest && start <= latest)
            {
                return start;
            }
        }

        return null;
    }

    // Whether the sting opens the episode and the first long black run to outlast it starts before
    // the sting ends, as for a logo on black, or within OpeningCardFadeWindow after it.
    private static bool IsOpeningCard(Segment sting, IReadOnlyList<BlackFrame> blackFrames)
    {
        if (sting.Start > ColdOpenStartThreshold)
        {
            return false;
        }

        foreach (var (start, end) in BlackRuns(blackFrames, MinimumEndingBlackRun))
        {
            if (end > sting.End)
            {
                return start < sting.End + OpeningCardFadeWindow;
            }
        }

        return false;
    }

    // The runs of consecutive black frames that last at least minimumLength seconds, in order.
    private static IEnumerable<(double Start, double End)> BlackRuns(IReadOnlyList<BlackFrame> blackFrames, double minimumLength)
    {
        var runFirst = 0;
        for (var next = 1; next <= blackFrames.Count; next++)
        {
            if (next < blackFrames.Count && blackFrames[next].Frame == blackFrames[next - 1].Frame + 1)
            {
                continue;
            }

            var start = blackFrames[runFirst].Time;
            var frames = next - runFirst;
            if (frames > 1)
            {
                var length = (blackFrames[next - 1].Time - start) * frames / (frames - 1);
                if (length >= minimumLength)
                {
                    yield return (start, start + length);
                }
            }

            runFirst = next;
        }
    }

    // The latest black frame time in the closed interval [minimum, maximum], if any.
    private static double? LatestBlackFrameTime(IReadOnlyList<BlackFrame> blackFrames, double minimum, double maximum)
    {
        double? latest = null;
        foreach (var frame in blackFrames)
        {
            if (frame.Time >= minimum && frame.Time <= maximum && (latest is null || frame.Time > latest))
            {
                latest = frame.Time;
            }
        }

        return latest;
    }
}
