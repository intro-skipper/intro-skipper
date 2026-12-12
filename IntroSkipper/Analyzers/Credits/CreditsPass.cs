// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.FFmpeg;
using Microsoft.Extensions.Logging;

namespace IntroSkipper.Analyzers.Credits;

/// <summary>
/// Runs credits analysis for a season, trusting recognized credits chapters that no story
/// follows by default and combining analyzer candidates for the other episodes.
/// </summary>
/// <remarks>
/// With chapter enhancement enabled, or when story follows the credits chapter, chapter matches,
/// the keyframe analyzer (black rolls from black-frame evidence and card credits from keyframe
/// visuals, over one keyframe scan) and the season-wide chromaprint comparison each contribute
/// candidates; <see cref="CreditsCandidateCombiner"/> merges the ones that overlap or nearly
/// touch and keeps the rest apart. Otherwise chapter matches settle an episode first. Episodes the
/// chapter pre-pass decided keep their results, whatever the outcome. Those it left open are
/// fingerprinted as references for their siblings; one it settled is a reference only when its
/// fingerprint is already cached.
/// Times are adjusted once per stored segment and every episode is written once.
/// </remarks>
/// <param name="loggerFactory">Logger factory for the analyzers.</param>
/// <param name="ffmpegService">FFmpeg service.</param>
/// <param name="cacheService">Detection cache service.</param>
/// <param name="database">Segment database facade.</param>
/// <param name="config">Plugin configuration.</param>
/// <param name="useLocalConsensus">Whether this run is a settled-season re-analysis.</param>
/// <param name="derivesPreview">
/// Whether the season derives its Preview from the credits end. Credits then extend to the
/// window end only from within <see cref="AnimePreviewDeriver.ShortestTailSeconds"/>, so a
/// preview shorter than the minimum credits duration stays outside them, and a Chromaprint
/// candidate that runs to the end ends where most of its neighbours' matches do
/// (<see cref="ChromaprintAnalyzer.EndBeforeSharedPreviews"/>), so a preview whose music only
/// the episodes of one story arc share stays outside them too.
/// </param>
internal sealed partial class CreditsPass(
    ILoggerFactory loggerFactory,
    IFFmpegService ffmpegService,
    DetectionCacheService cacheService,
    IntroSkipperDatabase database,
    PluginConfiguration config,
    bool useLocalConsensus = false,
    bool derivesPreview = false)
{
    private const AnalysisMode Mode = AnalysisMode.Credits;

    // How far before a Chromaprint start the black it opens on may begin, and how far from the
    // start that black may end (see StartOnBlackBeforeAsync).
    private const double BlackBeforeLookBackSeconds = 20;
    private const double BlackBeforeToleranceSeconds = 1;

    private readonly ILogger<CreditsPass> _logger = loggerFactory.CreateLogger<CreditsPass>();
    private readonly ILoggerFactory _loggerFactory = loggerFactory;
    private readonly IFFmpegService _ffmpegService = ffmpegService;
    private readonly DetectionCacheService _cacheService = cacheService;
    private readonly IntroSkipperDatabase _database = database;
    private readonly PluginConfiguration _config = config;
    private readonly bool _useLocalConsensus = useLocalConsensus;
    private readonly bool _derivesPreview = derivesPreview;

    /// <summary>
    /// Analyzes the season's credits.
    /// </summary>
    /// <remarks>
    /// Per-season BlackFrame and available Chromaprint actions bypass chapter matching; a
    /// BlackFrame action restricts the pass to the keyframe analyzer, which keeps all of its candidates.
    /// Chapter and unavailable Chromaprint actions follow the default chapter-first policy,
    /// including the enhancement option. An already-analyzed episode is reconsidered only
    /// when a new chromaprint candidate reaches outside its stored credits; authoritative
    /// chapters still prevent replacement.
    /// </remarks>
    /// <param name="items">The season's queued episodes, analyzed or not.</param>
    /// <param name="action">The season's analyzer action for credits.</param>
    /// <param name="ffmpegValid">Whether FFmpeg supports chromaprint.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when every episode has been written or marked failed.</returns>
    public async Task RunAsync(IReadOnlyList<QueuedEpisode> items, AnalyzerAction action, bool ffmpegValid, CancellationToken cancellationToken)
    {
        var chromaprintAvailable = ffmpegValid && items.Count > 1;
        var restriction = action switch
        {
            AnalyzerAction.BlackFrame => action,
            AnalyzerAction.Chromaprint when chromaprintAvailable => action,
            _ => AnalyzerAction.Default,
        };
        var useChapter = restriction is AnalyzerAction.Default;
        var useBlackFrame = restriction is AnalyzerAction.Default or AnalyzerAction.BlackFrame;
        var useChromaprint = chromaprintAvailable && restriction is AnalyzerAction.Default or AnalyzerAction.Chromaprint;

        var chapter = useChapter ? new ChapterAnalyzer(_loggerFactory.CreateLogger<ChapterAnalyzer>(), _ffmpegService, _database, _config) : null;
        var detectKeyframeCredits = useBlackFrame ? CreateKeyframeDetector() : null;
        var timeAdjustmentHelper = new TimeAdjustmentHelper(_logger, _config, Mode, _ffmpegService);
        var pendingItems = items.Where(e => e.IsAnalysisTarget && e.NeedsAnalysis(Mode)).ToList();

        // Found the first time a step needs them, inside that step's error handling, then reused.
        Dictionary<Guid, ChapterCredits> chapterCredits = [];
        ChapterCredits ChapterCreditsOf(ChapterAnalyzer analyzer, QueuedEpisode episode)
        {
            if (!chapterCredits.TryGetValue(episode.EpisodeId, out var credits))
            {
                credits = FindChapterCredits(analyzer, episode);
                chapterCredits[episode.EpisodeId] = credits;
            }

            return credits;
        }

        // A chapter match owns the episode even if admission rejects its write: falling through
        // to an empty combined result could otherwise clear standing Credits rows. Offset-
        // consumed, rejected, and failed episodes remain unsettled according to their state.
        HashSet<Guid> chapterHandled = [];
        if (chapter is not null)
        {
            foreach (var episode in pendingItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var credits = ChapterCreditsOf(chapter, episode);
                    if (!credits.Settles)
                    {
                        continue;
                    }

                    var chapterState = await chapter.StoreMatchesAsync(episode, Mode, credits.Matches, timeAdjustmentHelper, SegmentSource.Chapter, cancellationToken).ConfigureAwait(false);
                    episode.SetAnalyzed(Mode, chapterState);
                    chapterHandled.Add(episode.EpisodeId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    chapterHandled.Add(episode.EpisodeId);
                    episode.SetAnalyzed(Mode, EpisodeState.AnalysisFailed);
                    if (_logger.IsEnabled(LogLevel.Error))
                    {
                        var hint = TimeoutHint(ex);
                        LogErrorAnalyzingCredits(ex, episode.Name, hint);
                    }
                }
            }
        }

        // Runs only when an episode is pending without a chapter decision, since chapter-handled
        // results are never replaced. The whole season then goes to the comparison. Open episodes
        // are fingerprinted, including the ones the chapter step left open (offset-consumed,
        // refused or failed); settled ones, a chapter-settled one included, take part only with a
        // cached fingerprint, and every open episode is compared with its numbered neighbours, so a
        // two-episode season still has a reference and an open episode among chapter-settled
        // siblings is not left to compare only with another open one far away.
        Dictionary<Guid, Segment> chromaprintCandidates = [];
        HashSet<Guid> fingerprintFailures = [];
        HashSet<Guid> previewBoundaryChanges = [];
        HashSet<Guid> comparisonIncomplete = [];
        if (useChromaprint && pendingItems.Any(e => !chapterHandled.Contains(e.EpisodeId)))
        {
            try
            {
                // A Chromaprint region that joins one before a chapter's end would be capped there
                // and lose what lies after it, so the comparison gets each episode's hard boundaries,
                // shifted onto its fingerprint clock.
                var hardBoundaries = chapter is null
                    ? null
                    : items.ToDictionary(
                        episode => episode.EpisodeId,
                        episode => (IReadOnlyList<double>)[.. ChapterCreditsOf(chapter, episode).HardBoundaries.Select(boundary => boundary - episode.CreditsFingerprintStart)]);
                var chromaprintResult = await new ChromaprintAnalyzer(_loggerFactory.CreateLogger<ChromaprintAnalyzer>(), _ffmpegService, _cacheService, _database, _config, _useLocalConsensus, hardBoundaries, _derivesPreview)
                    .FindCandidatesAsync(items, Mode, cancellationToken).ConfigureAwait(false);
                chromaprintCandidates = chromaprintResult.Candidates;
                fingerprintFailures = chromaprintResult.FingerprintFailures;
                previewBoundaryChanges = chromaprintResult.PreviewBoundaryChanges;
                comparisonIncomplete = chromaprintResult.ComparisonIncomplete;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The season-wide comparison failed as a whole; the other analyzers still
                // write what they find below, and an episode they find nothing for stays
                // retriable.
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    var hint = TimeoutHint(ex);
                    LogChromaprintComparisonFailed(ex, hint);
                }

                fingerprintFailures = [.. items.Where(e => e.NeedsAnalysis(Mode)).Select(e => e.EpisodeId)];
            }
        }

        foreach (var episode in items.Where(e => e.IsAnalysisTarget))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The chromaprint comparison may pad with a user-provided neighbour; its
            // candidate is only there for the siblings.
            var hasChromaprintCandidate = chromaprintCandidates.TryGetValue(episode.EpisodeId, out var chromaprintCandidate);
            if (chapterHandled.Contains(episode.EpisodeId) || episode.GetAnalyzed(Mode) == EpisodeState.UserProvided || (!episode.NeedsAnalysis(Mode) && !hasChromaprintCandidate))
            {
                continue;
            }

            // An already-analyzed sibling re-derived from a changed season is re-scanned only
            // when its new shared-audio candidate reaches outside stored Credits. A vote-shortened
            // end changes the old boundary, even when the candidate is contained by the stored row.
            if (!episode.NeedsAnalysis(Mode) && !previewBoundaryChanges.Contains(episode.EpisodeId) && CandidateIsCoveredByStoredCredits(await StandingCreditsAsync(episode, cancellationToken).ConfigureAwait(false), chromaprintCandidate!))
            {
                continue;
            }

            // A failed analyzer costs the episode its candidate, not the pass. A result from the
            // other analyzers settles the episode like any other; with no result at all it is
            // marked failed so the next pass retries instead of recording a false "no credits".
            var analyzerFailed = fingerprintFailures.Contains(episode.EpisodeId);

            try
            {
                var candidates = new List<AttributedSegment>();
                IReadOnlyList<double> boundaries = [];
                if (chapter is not null)
                {
                    var credits = ChapterCreditsOf(chapter, episode);
                    if (!episode.NeedsAnalysis(Mode) && credits.Settles)
                    {
                        // A settled sibling's authoritative chapter stays over the re-derived
                        // candidate. Pending episodes reached here only because the pre-pass found
                        // no authoritative chapter for them.
                        continue;
                    }

                    candidates.AddRange(credits.Candidates);
                    boundaries = credits.HardBoundaries;
                }

                var (_, windowEnd) = episode.GetFingerprintRange(Mode);
                var minimumDuration = _config.MinimumCreditsDuration;
                double? windowEndReach = _derivesPreview
                    ? AnimePreviewDeriver.CreditsWindowEndReach(minimumDuration, _config.MinimumPreviewDuration)
                    : null;

                // The whole credits window, every time: black credits and card credits can sit anywhere in
                // it, before, between or after the other candidates, and the keyframe scan is cached so only
                // the first analysis of an episode pays for it.
                if (detectKeyframeCredits is not null)
                {
                    try
                    {
                        var keyframeCandidates = await detectKeyframeCredits(episode, cancellationToken).ConfigureAwait(false);
                        IReadOnlyList<Segment> previewChapters = chapter is null ? [] : ChapterCreditsOf(chapter, episode).PreviewChapters;
                        foreach (var keyframeCandidate in keyframeCandidates)
                        {
                            if (KeepCardCreditsBeforePreview(keyframeCandidate, previewChapters, minimumDuration) is { } candidate)
                            {
                                candidates.Add(candidate);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (_logger.IsEnabled(LogLevel.Warning))
                        {
                            var hint = TimeoutHint(ex);
                            LogKeyframeAnalysisFailed(ex, episode.Name, hint);
                        }

                        // Without the keyframe result, the other candidates alone could lose the
                        // roll the standing credits hold, so a failed keyframe scan never replaces
                        // them. A settled sibling stays settled; a pending episode is marked failed
                        // and the next pass retries it.
                        if ((await StandingCreditsAsync(episode, cancellationToken).ConfigureAwait(false)).Count > 0)
                        {
                            if (episode.NeedsAnalysis(Mode))
                            {
                                episode.SetAnalyzed(Mode, EpisodeState.AnalysisFailed);
                            }

                            continue;
                        }

                        analyzerFailed = true;
                    }
                }

                if (candidates.Count == 0
                    && comparisonIncomplete.Contains(episode.EpisodeId)
                    && !analyzerFailed)
                {
                    // A later shortcut batch may supply the missing comparison fingerprint.
                    // Do not persist this temporary lack of context as a durable NoSegments result.
                    episode.SetComparisonPending(Mode, true);
                    episode.SetAnalyzed(Mode, EpisodeState.NotAnalyzed);
                    continue;
                }

                // After the keyframe scan, so a scan that keeps the standing credits costs no probe.
                if (hasChromaprintCandidate)
                {
                    candidates.Add(new AttributedSegment(
                        await StartOnBlackBeforeAsync(episode, chromaprintCandidate!, boundaries, cancellationToken).ConfigureAwait(false),
                        SegmentSource.Chromaprint));
                }

                var state = await StoreCandidatesAsync(
                    episode,
                    CreditsCandidateCombiner.Combine(candidates, windowEnd, minimumDuration, windowEndReach),
                    timeAdjustmentHelper,
                    analyzerFailed,
                    comparisonIncomplete.Contains(episode.EpisodeId),
                    cancellationToken).ConfigureAwait(false);
                episode.SetAnalyzed(Mode, state);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                episode.SetAnalyzed(Mode, EpisodeState.AnalysisFailed);
                if (_logger.IsEnabled(LogLevel.Error))
                {
                    var hint = TimeoutHint(ex);
                    LogErrorAnalyzingCredits(ex, episode.Name, hint);
                }
            }
        }
    }

    private async Task<EpisodeState> StoreCandidatesAsync(
        QueuedEpisode episode,
        IReadOnlyList<AttributedSegment> candidates,
        TimeAdjustmentHelper timeAdjustmentHelper,
        bool analyzerFailed,
        bool comparisonIncomplete,
        CancellationToken cancellationToken)
    {
        var adjusted = new List<AttributedSegment>();
        foreach (var (segment, source) in candidates)
        {
            // A chapter range sits on authored marks: it is not snapped to another chapter,
            // silence or keyframe, but the configured offsets apply.
            var adjustedSegment = await timeAdjustmentHelper
                .AdjustIntroTimesAsync(episode, segment, source == SegmentSource.Chapter, cancellationToken)
                .ConfigureAwait(false);
            if (adjustedSegment.Valid)
            {
                adjusted.Add(new AttributedSegment(adjustedSegment, source));
            }
        }

        if (adjusted.Count == 0)
        {
            if (analyzerFailed)
            {
                return EpisodeState.AnalysisFailed;
            }

            if (comparisonIncomplete)
            {
                // Adjustment can invalidate a raw chapter candidate. Keep the old credits
                // and leave this target open while a later shortcut batch supplies context.
                episode.SetComparisonPending(Mode, true);
                return EpisodeState.NotAnalyzed;
            }

            LogNoCreditsFound(episode.Name);
            await _database.ReplaceAutoSegmentsAsync(episode.EpisodeId, Mode, [], episode.AnalysisConfigHash, cancellationToken).ConfigureAwait(false);
            return EpisodeState.NoSegments;
        }

        foreach (var (segment, source) in adjusted)
        {
            LogFoundCredits(episode.Name, segment.Start, segment.End, source);
        }

        // A result settles the episode even when admission refuses all of it. The refusal comes
        // from a tombstone, a user row or the intro overlap rule, and every retry would meet it again.
        await _database.ReplaceAutoSegmentsAsync(episode.EpisodeId, Mode, adjusted, episode.AnalysisConfigHash, cancellationToken).ConfigureAwait(false);
        return EpisodeState.Analyzed;
    }

    /// <summary>
    /// Finds the episode's credits chapter matches, the hard boundaries they draw, and whether they
    /// settle it without combined detection: enhancement is off, a chapter matched and no story follows it.
    /// </summary>
    /// <remarks>
    /// Story follows when at least the minimum credits duration runs from the end of the matches
    /// to the first preview chapter after them or the credits window end, whichever comes first.
    /// That room can hold closing cards after an epilogue, which a mid-episode ending chapter
    /// leaves out. The window ends before the file only under ProbeAudioDuration, which is for
    /// runtimes padded past the audio, so room past it is not counted as story, though the
    /// keyframe scan would still read black frames there.
    /// </remarks>
    private ChapterCredits FindChapterCredits(ChapterAnalyzer chapter, QueuedEpisode episode)
    {
        var matches = chapter.FindChapterCandidates(episode, Mode);
        var previewChapters = chapter.FindChapterCandidates(episode, AnalysisMode.Preview);
        var windowEnd = episode.GetFingerprintRange(Mode).End;
        var hardBoundaries = CreditsCandidateCombiner.HardBoundaries(matches, windowEnd);
        if (_config.EnhanceChapterCredits || matches.Count == 0)
        {
            return new ChapterCredits(matches, previewChapters, Settles: false, hardBoundaries);
        }

        var end = matches.Max(m => m.End);
        var storyEnd = Math.Min(chapter.FindFirstMatchStart(episode, AnalysisMode.Preview, end) ?? windowEnd, windowEnd);
        return new ChapterCredits(matches, previewChapters, Settles: storyEnd - end < _config.MinimumCreditsDuration, hardBoundaries);
    }

    /// <summary>
    /// Removes the portion of a keyframe card candidate inside an explicitly labeled Preview
    /// chapter, retaining any card credits that precede it.
    /// </summary>
    /// <param name="candidate">The candidate from keyframe visuals or black-frame evidence.</param>
    /// <param name="previewChapters">Chapter ranges recognized as Preview.</param>
    /// <param name="minimumCreditsDuration">The minimum duration of a Credits candidate.</param>
    /// <returns>The candidate unchanged, clipped before a Preview chapter, or <see langword="null"/> when it starts inside one or the clipped portion is too short.</returns>
    private static AttributedSegment? KeepCardCreditsBeforePreview(AttributedSegment candidate, IReadOnlyList<Segment> previewChapters, int minimumCreditsDuration)
    {
        if (candidate.Source != SegmentSource.KeyframeVisuals)
        {
            return candidate;
        }

        foreach (var preview in previewChapters.OrderBy(preview => preview.Start))
        {
            if (candidate.Segment.Start >= preview.End || preview.Start >= candidate.Segment.End)
            {
                continue;
            }

            if (candidate.Segment.Start >= preview.Start)
            {
                return null;
            }

            var clipped = new AttributedSegment(
                new Segment(candidate.Segment.EpisodeId, new TimeRange(candidate.Segment.Start, preview.Start)),
                candidate.Source);
            return clipped.Segment.Duration >= minimumCreditsDuration ? clipped : null;
        }

        return candidate;
    }

    /// <summary>
    /// The keyframe detector: the legacy black-frame analyzer under its toggle, otherwise the
    /// keyframe analyzer, which also finds the card candidate. One instance per season, since the
    /// legacy analyzer carries search state between episodes.
    /// </summary>
    private Func<QueuedEpisode, CancellationToken, Task<IReadOnlyList<AttributedSegment>>> CreateKeyframeDetector()
    {
        if (_config.UseLegacyBlackFrameAnalyzer)
        {
            var legacy = new BlackFrameAnalyzer(_loggerFactory.CreateLogger<BlackFrameAnalyzer>(), _ffmpegService, _config);
            return async (episode, cancellationToken) => await legacy.DetectCreditsAsync(episode, cancellationToken).ConfigureAwait(false) is { } credits
                ? [new AttributedSegment(credits, SegmentSource.BlackFrame)]
                : [];
        }

        return new KeyframeAnalyzer(_loggerFactory.CreateLogger<KeyframeAnalyzer>(), _ffmpegService, _cacheService, _config).DetectCreditsAsync;
    }

    /// <summary>
    /// The episode's active credits rows, whoever wrote them.
    /// </summary>
    private async Task<IReadOnlyList<DbSegment>> StandingCreditsAsync(QueuedEpisode episode, CancellationToken cancellationToken)
    {
        var rows = await _database.GetSegmentsAsync(episode.EpisodeId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. rows.Where(row => row.Type == Mode && row.State == SegmentState.Active)];
    }

    /// <summary>
    /// Whether a standing credits row already contains the candidate, allowing for the boundary
    /// movement time adjustment applies before storing.
    /// </summary>
    private bool CandidateIsCoveredByStoredCredits(IReadOnlyList<DbSegment> standing, Segment candidate)
    {
        var tolerance = Math.Max(_config.AdjustWindowInward, _config.AdjustWindowOutward);
        return standing.Any(row =>
            TickConversions.ToSeconds(row.StartTicks) <= candidate.Start + tolerance &&
            TickConversions.ToSeconds(row.EndTicks) >= candidate.End - tolerance);
    }

    /// <summary>
    /// The sentence a failure log appends when an ffmpeg scan timed out, naming the setting that
    /// raises the timeout. The season-level timeout warning shares it. Empty for any other failure.
    /// </summary>
    private static string TimeoutHint(Exception ex) =>
        ex is TimeoutException or FingerprintException { InnerException: TimeoutException }
            ? ". " + FFmpegProcessRunner.ScanTimeoutHint
            : string.Empty;

    /// <summary>
    /// Moves a Chromaprint credits candidate's start back to the black it opens on. Shared end
    /// titles often follow a cut to black that still carries each episode's own story sound, so the
    /// shared audio, and the match, starts only as the black ends. One blackdetect probe covers
    /// <see cref="BlackBeforeLookBackSeconds"/> before the start; the start moves to the beginning of
    /// the black that ends within <see cref="BlackBeforeToleranceSeconds"/> of it, counting intervals
    /// within that tolerance of each other as one black. A black that begins within that tolerance of
    /// where the probe begins may have begun earlier, so it moves nothing, and neither does a failed
    /// probe or a black that crosses one of the episode's hard <paramref name="boundaries"/>, where the
    /// combiner would cap the moved candidate and could drop it. The probe uses the configured black
    /// threshold and minimum.
    /// </summary>
    private async Task<Segment> StartOnBlackBeforeAsync(QueuedEpisode episode, Segment candidate, IReadOnlyList<double> boundaries, CancellationToken cancellationToken)
    {
        var (windowStart, _) = episode.GetFingerprintRange(Mode);
        var probe = new TimeRange(Math.Max(windowStart, candidate.Start - BlackBeforeLookBackSeconds), candidate.Start + BlackBeforeToleranceSeconds);
        BlackInterval[] intervals;
        try
        {
            intervals = await _ffmpegService.DetectBlackIntervalsAsync(episode, probe, _config.BlackFrameMinimumPercentage, _config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                var hint = TimeoutHint(ex);
                LogBlackBeforeProbeFailed(ex, episode.Name, hint);
            }

            return candidate;
        }

        // A title fading in can split one black into pieces a few frames apart, so pieces within
        // the tolerance of each other are walked back as one black.
        var reach = candidate.Start - BlackBeforeToleranceSeconds;
        double? start = null;
        foreach (var interval in intervals.Where(interval => interval.Start < candidate.Start).OrderByDescending(interval => interval.Start))
        {
            if (interval.End < reach)
            {
                break;
            }

            start = interval.Start;
            reach = start.Value - BlackBeforeToleranceSeconds;
        }

        // A seek lands blackdetect's first frame up to a frame or more after the probe start, so a
        // black reported that close to it was already running when the probe began.
        return start is not { } blackStart || blackStart < probe.Start + BlackBeforeToleranceSeconds
            || !CreditsCandidateCombiner.SameCap(boundaries, blackStart, candidate.Start)
            ? candidate
            : new Segment(candidate.EpisodeId) { Start = blackStart, End = candidate.End };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Black probe before the Chromaprint credits of {Episode} failed; keeping its start{Hint}")]
    private partial void LogBlackBeforeProbeFailed(Exception ex, string episode, string hint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No credits found for {Episode}")]
    private partial void LogNoCreditsFound(string episode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Found credits for {Episode} at {Start:F2}s to {End:F2}s ({Source})")]
    private partial void LogFoundCredits(string episode, double start, double end, SegmentSource source);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error analyzing {Episode} for credits{Hint}")]
    private partial void LogErrorAnalyzingCredits(Exception ex, string episode, string hint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Keyframe credits analysis failed for {Episode}{Hint}")]
    private partial void LogKeyframeAnalysisFailed(Exception ex, string episode, string hint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chromaprint credits comparison failed; continuing with the other analyzers{Hint}")]
    private partial void LogChromaprintComparisonFailed(Exception ex, string hint);

    private readonly record struct ChapterCredits(IReadOnlyList<Segment> Matches, IReadOnlyList<Segment> PreviewChapters, bool Settles, IReadOnlyList<double> HardBoundaries)
    {
        public List<AttributedSegment> Candidates => [.. Matches.Select(match => new AttributedSegment(match, SegmentSource.Chapter))];
    }
}
