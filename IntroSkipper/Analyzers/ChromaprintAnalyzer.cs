// SPDX-FileCopyrightText: 2022 ConfusedPolarBear
// SPDX-FileCopyrightText: 2024-2026 rlauuzo
// SPDX-FileCopyrightText: 2024-2026 AbandonedCart
// SPDX-FileCopyrightText: 2024-2026 Kilian von Pflugk
// SPDX-FileCopyrightText: 2026 mani
// SPDX-License-Identifier: GPL-3.0-only

using System.Numerics;
using IntroSkipper.Analyzers.Credits;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.FFmpeg;
using Microsoft.Extensions.Logging;

namespace IntroSkipper.Analyzers;

/// <summary>
/// Initializes a new instance of the <see cref="ChromaprintAnalyzer"/> class.
/// </summary>
/// <param name="logger">Logger.</param>
/// <param name="ffmpegService">FFmpeg service.</param>
/// <param name="cacheService">Detection cache service.</param>
/// <param name="database">Segment database facade.</param>
/// <param name="configuration">Plugin configuration, or <see langword="null"/> to use the active plugin configuration.</param>
/// <param name="applyLocalConsensus">Whether to require local group consensus for a settled-season re-analysis.</param>
/// <param name="hardBoundaries">Per episode, its <see cref="CreditsCandidateCombiner.HardBoundaries"/> shifted onto its fingerprint clock; a cross-alignment join keeps the cap its region's start had (<see cref="CreditsCandidateCombiner.SameCap"/>).</param>
/// <param name="derivesPreview">Whether the season derives its Preview from the credits end; credits candidates that leave no room for one are then put to a vote (<see cref="EndBeforeSharedPreviews"/>).</param>
internal sealed partial class ChromaprintAnalyzer(
    ILogger<ChromaprintAnalyzer> logger,
    IFFmpegService ffmpegService,
    DetectionCacheService cacheService,
    IntroSkipperDatabase database,
    PluginConfiguration? configuration = null,
    bool applyLocalConsensus = false,
    IReadOnlyDictionary<Guid, IReadOnlyList<double>>? hardBoundaries = null,
    bool derivesPreview = false) : IMediaFileAnalyzer
{
    // How many episodes, the ones numbered nearest, a credits candidate that leaves no room for a
    // derived preview is compared with again, and how many of them must share its credits audio
    // for their ends to outvote it (EndBeforeSharedPreviews).
    private const int PreviewVotePartners = 8;
    private const int PreviewVoteMinimum = 3;

    /// <summary>
    /// Minimum duration (seconds) for a shared recap card/sting to count as a candidate.
    /// </summary>
    private const double RecapCardMinimumDuration = 3.0;

    // Compare at most two successfully fingerprinted episodes away on either side. A local window
    // lets anime openings and endings change mid-season without one theme dominating the season.
    private const int ConsensusNeighborRadius = 2;
    private const double ConsensusMinimumRangeOverlap = 0.8;
    private const int ConsensusSupermajorityNumerator = 3;
    private const int ConsensusSupermajorityDenominator = 4;

    // Two runs on one shift sit on the same timeline in both episodes, so a gap between two long
    // runs is a slot of the same length in both: shared material with something laid over it, or
    // a gag that changes every episode inside a fixed title sequence.
    private const double BridgeMinimumRunDuration = 8.0;
    private const double BridgeMaximumGapShare = 0.5;

    // A shared region that starts this close to the start of its fingerprint starts at 0.
    private const double StartSnapSeconds = 5;

    private readonly PluginConfiguration _config = configuration ?? Plugin.Instance?.Configuration ?? new PluginConfiguration();
    private readonly ILogger<ChromaprintAnalyzer> _logger = logger;
    private readonly IFFmpegService _ffmpegService = ffmpegService;
    private readonly DetectionCacheService _cacheService = cacheService;
    private readonly IntroSkipperDatabase _database = database;
    private readonly bool _applyLocalConsensus = applyLocalConsensus;
    private readonly IReadOnlyDictionary<Guid, IReadOnlyList<double>>? _hardBoundaries = hardBoundaries;
    private readonly bool _derivesPreview = derivesPreview;
    private readonly Dictionary<Guid, Dictionary<uint, int>> _invertedIndexCache = [];

    // Per-episode recap inputs, reused across every pair the episode takes part in: the
    // boundary is a segment read and the frames an ffmpeg scan, both inside the O(n^2) loop.
    private readonly Dictionary<Guid, double> _recapBoundaryCache = [];
    private readonly Dictionary<Guid, IReadOnlyList<BlackFrame>> _recapBlackFrameCache = [];
    private AnalysisMode _analysisMode;

    /// <inheritdoc />
    public Task<IReadOnlyList<QueuedEpisode>> AnalyzeMediaFiles(
        IReadOnlyList<QueuedEpisode> analysisQueue,
        AnalysisMode mode,
        CancellationToken cancellationToken)
        => AnalyzeMediaFiles(analysisQueue, mode, [], cancellationToken);

    /// <summary>
    /// Analyzes the write targets while allowing other queued episodes to contribute cached or
    /// freshly extracted fingerprints to the season comparison without receiving result writes.
    /// </summary>
    /// <param name="analysisQueue">Episodes eligible for analysis and result writes.</param>
    /// <param name="mode">Analysis mode.</param>
    /// <param name="comparisonReferences">Additional episodes used only as fingerprint neighbors.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The episodes still eligible for analysis.</returns>
    internal async Task<IReadOnlyList<QueuedEpisode>> AnalyzeMediaFiles(
        IReadOnlyList<QueuedEpisode> analysisQueue,
        AnalysisMode mode,
        IReadOnlyList<QueuedEpisode> comparisonReferences,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<QueuedEpisode> comparisonQueue = analysisQueue;
        if (comparisonReferences.Count > 0)
        {
            var combinedQueue = analysisQueue.ToList();
            var includedIds = analysisQueue.Select(episode => episode.EpisodeId).ToHashSet();
            combinedQueue.AddRange(comparisonReferences.Where(episode => includedIds.Add(episode.EpisodeId)));
            comparisonQueue = combinedQueue;
        }

        var result = await FindCandidatesAsync(comparisonQueue, mode, cancellationToken).ConfigureAwait(false);
        var seasonIntros = result.Candidates;
        var fingerprintFailures = result.FingerprintFailures;
        foreach (var episode in analysisQueue.Where(e => e.IsAnalysisTarget && fingerprintFailures.Contains(e.EpisodeId)))
        {
            episode.SetAnalyzed(mode, EpisodeState.AnalysisFailed);
        }

        foreach (var episode in analysisQueue.Where(e => e.IsAnalysisTarget
            && result.ComparisonIncomplete.Contains(e.EpisodeId)
            && !fingerprintFailures.Contains(e.EpisodeId)))
        {
            // A shortcut batch can fingerprint its target before a usable sibling fingerprint
            // is available. Keep it pending so a later batch can reuse the cached target.
            episode.SetComparisonPending(mode, true);
            episode.SetAnalyzed(mode, EpisodeState.NotAnalyzed);
        }

        foreach (var episode in analysisQueue.Where(e => e.IsAnalysisTarget
            && e.NeedsAnalysis(mode)
            && !fingerprintFailures.Contains(e.EpisodeId)
            && !result.ComparisonIncomplete.Contains(e.EpisodeId)
            && e.GetAnalyzed(mode) != EpisodeState.AnalysisFailed))
        {
            episode.SetComparisonPending(mode, false);
            episode.SetAnalyzed(mode, EpisodeState.NoSegments);
        }

        if (seasonIntros.Count == 0)
        {
            return analysisQueue;
        }

        var timeAdjustmentHelper = new TimeAdjustmentHelper(_logger, _config, mode, _ffmpegService);

        foreach (var currentEpisode in analysisQueue.Where(e => e.IsAnalysisTarget))
        {
            // A user-provided neighbour is padded into the comparison only for its fingerprint.
            if (currentEpisode.GetAnalyzed(mode) == EpisodeState.UserProvided ||
                !seasonIntros.TryGetValue(currentEpisode.EpisodeId, out var intro))
            {
                continue;
            }

            // A settled sibling is re-derived only from a Chromaprint result; one another
            // analyzer settled keeps its rows and was compared only for its fingerprint.
            if (!currentEpisode.NeedsAnalysis(mode)
                && (await _database.GetSegmentsAsync(currentEpisode.EpisodeId, cancellationToken: cancellationToken).ConfigureAwait(false))
                    .Any(row => row.Type == mode && row.Source != SegmentSource.Chromaprint))
            {
                continue;
            }

            // Keyframe snapping can fail on every pass for one file, such as one whose tags push
            // the codec probe's stream mapping past its capture; that fails only this episode.
            Segment adjustedIntro;
            try
            {
                adjustedIntro = await timeAdjustmentHelper.AdjustIntroTimesAsync(currentEpisode, intro, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                currentEpisode.SetAnalyzed(mode, EpisodeState.AnalysisFailed);
                LogErrorAdjustingIntro(ex, mode, currentEpisode.Name);
                continue;
            }

            if (!adjustedIntro.Valid)
            {
                await _database.ReplaceAutoSegmentsAsync(currentEpisode.EpisodeId, mode, [], SegmentSource.Chromaprint, currentEpisode.AnalysisConfigHash, cancellationToken).ConfigureAwait(false);
                currentEpisode.SetAnalyzed(mode, EpisodeState.NoSegments);
                continue;
            }

            // A write a tombstone, a user segment or a higher-ranked current row refused leaves
            // the episode to the analyzers after this one, as a refused chapter write does.
            var written = await _database.ReplaceAutoSegmentsAsync(currentEpisode.EpisodeId, mode, [adjustedIntro], SegmentSource.Chromaprint, currentEpisode.AnalysisConfigHash, cancellationToken).ConfigureAwait(false);
            if (written > 0)
            {
                currentEpisode.SetAnalyzed(mode, EpisodeState.Analyzed);
            }
        }

        return analysisQueue;
    }

    /// <summary>
    /// Finds the shared-audio candidate of every episode in the season without adjusting
    /// times or writing. The credits pass combines these with other analyzers' candidates
    /// for the episodes no credits chapter settled.
    /// </summary>
    /// <remarks>
    /// Compares analysis targets with the other targets and reusable cached fingerprints in
    /// their season. A shortcut batch never probes an unselected sibling just to build context;
    /// an unselected sibling without a cached fingerprint leaves the target pending until a
    /// later batch supplies a comparison pair. An episode whose fingerprint fails gets no
    /// candidate and, when it still needed analysis, is reported in the result's failures.
    /// </remarks>
    /// <param name="analysisQueue">The season's queued media files, analyzed or not.</param>
    /// <param name="mode">Analysis mode.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Raw candidates, fingerprint failures, candidates shortened by the shared-preview vote, and targets without a usable comparison pair.</returns>
    internal async Task<ChromaprintCandidates> FindCandidatesAsync(
        IReadOnlyList<QueuedEpisode> analysisQueue,
        AnalysisMode mode,
        CancellationToken cancellationToken)
    {
        // All intros for this season.
        var seasonIntros = new Dictionary<Guid, Segment>();
        var fingerprintFailures = new HashSet<Guid>();
        var previewBoundaryChanges = new HashSet<Guid>();
        var comparisonIncomplete = new HashSet<Guid>();

        // Episodes that need analysis (not yet analyzed or not user-provided) plus already-analyzed
        // episodes that still have a fingerprint cache and can be re-analyzed.
        var targets = analysisQueue.Where(e => e.IsAnalysisTarget && e.NeedsAnalysis(mode)).ToList();
        if (targets.Count == 0)
        {
            return new ChromaprintCandidates(seasonIntros, fingerprintFailures, previewBoundaryChanges, comparisonIncomplete);
        }

        Dictionary<Guid, uint[]> cachedContextFingerprints = [];
        bool TryReadContextFingerprint(QueuedEpisode episode)
        {
            if (cachedContextFingerprints.ContainsKey(episode.EpisodeId))
            {
                return true;
            }

            if (!_cacheService.TryReadCachedFingerprint(episode, mode, out var fingerprint))
            {
                return false;
            }

            cachedContextFingerprints.Add(episode.EpisodeId, fingerprint);
            return true;
        }

        var episodeAnalysisQueue = analysisQueue.Where(e =>
            (e.IsAnalysisTarget && e.NeedsAnalysis(mode)) ||
            (!e.IsAnalysisTarget && !e.FileChanged && TryReadContextFingerprint(e)) ||
            (e.IsAnalysisTarget && e.GetAnalyzed(mode) == EpisodeState.Analyzed && _cacheService.HasCachedFingerprint(e, mode))).ToList();

        var regularPass = analysisQueue.All(episode => episode.IsAnalysisTarget);
        if (episodeAnalysisQueue.Count == 1)
        {
            var currentEpisode = episodeAnalysisQueue[0];
            episodeAnalysisQueue.AddRange(analysisQueue
                .Where(episode => (regularPass || episode.IsAnalysisTarget)
                    && episode != currentEpisode
                    && Math.Abs(episode.EpisodeNumber - currentEpisode.EpisodeNumber) <= 1
                    && !episodeAnalysisQueue.Contains(episode)));
        }

        // In regular passes, compare every open episode with its immediate numbered
        // neighbours, including settled siblings without cached fingerprints. Shortcut batches
        // remain bounded: they can use selected targets and cached siblings, but do not probe an
        // unselected remote item solely to widen comparison context.
        var open = episodeAnalysisQueue.Where(episode => episode.NeedsAnalysis(mode)).ToList();
        var compared = episodeAnalysisQueue.Select(episode => episode.EpisodeId).ToHashSet();
        episodeAnalysisQueue.AddRange(analysisQueue.Where(episode =>
            !compared.Contains(episode.EpisodeId)
            && open.Any(candidate => Math.Abs(episode.EpisodeNumber - candidate.EpisodeNumber) <= 1)
            && (regularPass
                || (episode.IsAnalysisTarget && episode.NeedsAnalysis(mode))
                || (!episode.IsAnalysisTarget && !episode.FileChanged && TryReadContextFingerprint(episode)))));

        _analysisMode = mode;

        // Cache of all fingerprints for this season.
        var fingerprintCache = new Dictionary<Guid, uint[]>();
        var comparableEpisodes = new HashSet<Guid>();

        // Compute fingerprints for all episodes in the season
        foreach (var episode in episodeAnalysisQueue)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                fingerprintCache[episode.EpisodeId] = cachedContextFingerprints.TryGetValue(episode.EpisodeId, out var cachedFingerprint)
                    ? cachedFingerprint
                    : await _ffmpegService.FingerprintAsync(episode, mode, cancellationToken).ConfigureAwait(false);
            }
            catch (FingerprintException ex)
            {
                if (ex.InnerException is TimeoutException)
                {
                    LogFingerprintTimeout(ex, episode.Name, episode.AnalysisPath);
                }
                else
                {
                    LogCaughtFingerprintError(ex, episode.AnalysisPath);
                }

                WarningManager.RecordFingerprintFailure($"{episode.EpisodeId:N}: {ex.Message}");

                // Keep a transient fingerprint failure retriable. A completed neighbor may be
                // included only to provide a comparison fingerprint; do not discard its valid result.
                fingerprintCache[episode.EpisodeId] = [];
                if (episode.NeedsAnalysis(mode))
                {
                    fingerprintFailures.Add(episode.EpisodeId);
                }
            }
        }

        for (var current = 0; current < episodeAnalysisQueue.Count; current++)
        {
            var currentEpisode = episodeAnalysisQueue[current];

            // Search through all remaining episodes.
            for (var remaining = current + 1; remaining < episodeAnalysisQueue.Count; remaining++)
            {
                var remainingEpisode = episodeAnalysisQueue[remaining];

                if (fingerprintCache[currentEpisode.EpisodeId].Length > 0 && fingerprintCache[remainingEpisode.EpisodeId].Length > 0)
                {
                    comparableEpisodes.Add(currentEpisode.EpisodeId);
                    comparableEpisodes.Add(remainingEpisode.EpisodeId);
                }

                // Compare the current episode to all remaining episodes in the queue.
                var (currentIntro, remainingIntro) = CompareEpisodes(
                    currentEpisode.EpisodeId,
                    fingerprintCache[currentEpisode.EpisodeId],
                    remainingEpisode.EpisodeId,
                    fingerprintCache[remainingEpisode.EpisodeId]);

                var maxDuration = GetMaximumSegmentDuration(remainingEpisode);

                // Ignore this comparison result if:
                // - one of the intros isn't valid, or
                // - the introduction exceeds the maximum for this mode
                if (
                    !remainingIntro.Valid ||
                    remainingIntro.Duration > maxDuration)
                {
                    // A valid shared region can still exceed the maximum; log it so an overlong
                    // opening is not mistaken for a failed match.
                    if (remainingIntro.Valid)
                    {
                        LogSharedRegionTooLong(
                            currentEpisode.EpisodeId,
                            remainingEpisode.EpisodeId,
                            _analysisMode,
                            remainingIntro.Duration,
                            maxDuration);
                    }

                    continue;
                }

                if (_analysisMode == AnalysisMode.Recap)
                {
                    currentIntro = await BuildRecapFromChromaprintCandidateAsync(
                        currentEpisode,
                        currentIntro,
                        cancellationToken).ConfigureAwait(false) ?? new Segment(currentEpisode.EpisodeId);
                    remainingIntro = await BuildRecapFromChromaprintCandidateAsync(
                        remainingEpisode,
                        remainingIntro,
                        cancellationToken).ConfigureAwait(false) ?? new Segment(remainingEpisode.EpisodeId);

                    if (!currentIntro.Valid || !remainingIntro.Valid ||
                        currentIntro.Duration > maxDuration ||
                        remainingIntro.Duration > maxDuration)
                    {
                        continue;
                    }
                }

                /* Since the FingerprintAsync() function returns an array of Chromaprint points without time
                 * information, the times reported from the index search function start from 0.
                 *
                 * While this is desired behavior for detecting introductions, it breaks credit
                 * detection, as the audio we're analyzing was extracted from some point into the file.
                 *
                 * To fix this, add the starting time of the fingerprint to the reported time range.
                 */
                if (_analysisMode == AnalysisMode.Credits)
                {
                    currentIntro.Start += currentEpisode.CreditsFingerprintStart;
                    currentIntro.End += currentEpisode.CreditsFingerprintStart;
                    remainingIntro.Start += remainingEpisode.CreditsFingerprintStart;
                    remainingIntro.End += remainingEpisode.CreditsFingerprintStart;
                }

                // Only save the discovered intro if it is the first one for this episode or
                // beats the saved one (see IsBetterCandidate).
                if (
                    !seasonIntros.TryGetValue(currentIntro.EpisodeId, out var savedCurrentIntro) ||
                    IsBetterCandidate(currentIntro, savedCurrentIntro, _analysisMode, _config.AnchorRecapToColdOpen, _config.EndSnapThreshold))
                {
                    seasonIntros[currentIntro.EpisodeId] = currentIntro;
                }

                if (
                    !seasonIntros.TryGetValue(remainingIntro.EpisodeId, out var savedRemainingIntro) ||
                    IsBetterCandidate(remainingIntro, savedRemainingIntro, _analysisMode, _config.AnchorRecapToColdOpen, _config.EndSnapThreshold))
                {
                    seasonIntros[remainingIntro.EpisodeId] = remainingIntro;
                }

                // One shared region settles most modes. An anchored recap keeps comparing: the
                // first pair may have matched an opening logo at 0:00 while a later pair holds
                // the sting after the cold open, which IsBetterCandidate prefers.
                if (_analysisMode != AnalysisMode.Recap || !_config.AnchorRecapToColdOpen)
                {
                    break;
                }
            }
        }

        // Before the consensus, so it confirms the voted range, which the neighbours' own pair
        // matches support, rather than the region only the episode sharing its preview does.
        if (_derivesPreview && _analysisMode == AnalysisMode.Credits)
        {
            previewBoundaryChanges = EndBeforeSharedPreviews(episodeAnalysisQueue, fingerprintCache, seasonIntros, cancellationToken);
        }

        if (_applyLocalConsensus && (_analysisMode is AnalysisMode.Introduction or AnalysisMode.Credits))
        {
            seasonIntros = ConfirmLocalConsensus(episodeAnalysisQueue, fingerprintCache, seasonIntros, mode, cancellationToken);
        }

        comparisonIncomplete.UnionWith(targets.Where(target => !comparableEpisodes.Contains(target.EpisodeId)).Select(target => target.EpisodeId));
        return new ChromaprintCandidates(seasonIntros, fingerprintFailures, previewBoundaryChanges, comparisonIncomplete);
    }

    /// <summary>
    /// In a season that derives its previews from the credits end, ends a credits candidate that
    /// leaves no room for the preview where most of the episodes numbered nearest end their match.
    /// </summary>
    /// <remarks>
    /// An episode keeps the longest region any one partner shares with it (<see cref="IsBetterCandidate"/>).
    /// Within a story arc, consecutive episodes can close on the same next-episode preview music
    /// over different pictures, so their pair matches the ending and the preview as one region to
    /// the end of the file, while every other episode shares only the ending. A candidate whose
    /// tail is shorter than the derived preview minimum is compared again with up to
    /// <see cref="PreviewVotePartners"/> episodes numbered nearest to it. Each partner whose match
    /// overlaps the candidate by at least the minimum credits duration, so shares its credits
    /// audio, votes with the end of its match. With at least <see cref="PreviewVoteMinimum"/>
    /// votes, the candidate ends at the latest end a strict majority of them reach, when that
    /// leaves a tail of a derived preview's length and at least the minimum credits duration before
    /// it. A majority reaching the end keeps the candidate, so a season whose credits run to the end
    /// of every file is unchanged. Only the fingerprints already extracted are compared again.
    /// </remarks>
    /// <param name="episodes">Episodes whose fingerprints took part in the season comparison.</param>
    /// <param name="fingerprints">The fingerprints already extracted for those episodes; an empty one is a failed extraction.</param>
    /// <param name="candidates">The season's credits candidates, in file seconds; ended in place.</param>
    /// <param name="cancellationToken">Token used to stop pair comparisons.</param>
    /// <returns>The episode ids whose candidates were shortened by the vote.</returns>
    internal HashSet<Guid> EndBeforeSharedPreviews(
        IReadOnlyList<QueuedEpisode> episodes,
        IReadOnlyDictionary<Guid, uint[]> fingerprints,
        Dictionary<Guid, Segment> candidates,
        CancellationToken cancellationToken)
    {
        HashSet<Guid> changedCandidates = [];
        _analysisMode = AnalysisMode.Credits;
        var minimumTail = AnimePreviewDeriver.MinimumDuration(_config.MinimumPreviewDuration);
        var minimumCredits = _config.MinimumCreditsDuration;
        List<QueuedEpisode> usable = [.. episodes.Where(episode => fingerprints.TryGetValue(episode.EpisodeId, out var points) && points.Length > 0)];

        foreach (var episode in usable)
        {
            var windowEnd = episode.GetFingerprintRange(AnalysisMode.Credits).End;
            if (!candidates.TryGetValue(episode.EpisodeId, out var candidate) || windowEnd - candidate.End >= minimumTail)
            {
                continue;
            }

            List<double> ends = [];
            foreach (var partner in usable
                .Where(partner => partner.EpisodeId != episode.EpisodeId)
                .OrderBy(partner => Math.Abs(partner.EpisodeNumber - episode.EpisodeNumber))
                .ThenBy(partner => partner.EpisodeNumber)
                .Take(PreviewVotePartners))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (match, _) = CompareEpisodes(episode.EpisodeId, fingerprints[episode.EpisodeId], partner.EpisodeId, fingerprints[partner.EpisodeId]);
                if (!match.Valid || match.Duration > GetMaximumSegmentDuration(episode))
                {
                    continue;
                }

                var start = match.Start + episode.CreditsFingerprintStart;
                var end = match.End + episode.CreditsFingerprintStart;
                if (Math.Min(end, candidate.End) - Math.Max(start, candidate.Start) >= minimumCredits)
                {
                    ends.Add(end);
                }
            }

            if (ends.Count < PreviewVoteMinimum)
            {
                continue;
            }

            // Latest first: the end at index n/2 is reached by n/2 + 1 votes, a strict majority.
            ends.Sort((left, right) => right.CompareTo(left));
            var majorityEnd = ends[ends.Count / 2];
            var tail = windowEnd - majorityEnd;
            if (tail >= minimumTail && tail <= _config.MaximumPreviewDuration && majorityEnd - candidate.Start >= minimumCredits)
            {
                LogCreditsEndedBeforeSharedPreview(episode.EpisodeId, candidate.End, majorityEnd, ends.Count);
                candidates[episode.EpisodeId] = new Segment(episode.EpisodeId, new TimeRange(candidate.Start, majorityEnd));
                changedCandidates.Add(episode.EpisodeId);
            }
        }

        return changedCandidates;
    }

    /// <summary>
    /// Keeps season-selected Introduction and Credits ranges only when each forms a local
    /// connected group across the configured number of distinct episodes, capped at the number
    /// of usable fingerprints. Comparable pattern groups may lower that target to their smallest
    /// group size so a mid-season theme change does not invalidate both patterns. This is used
    /// during settled-season re-analysis; each pair is limited to two successfully fingerprinted
    /// positions.
    /// </summary>
    /// <param name="episodes">Episodes whose fingerprints took part in the season comparison.</param>
    /// <param name="fingerprints">The fingerprints already extracted for those episodes.</param>
    /// <param name="candidates">Candidates selected by the existing season comparison.</param>
    /// <param name="mode">Analysis mode whose duration limits and time offsets apply.</param>
    /// <param name="cancellationToken">Token used to stop pair comparisons.</param>
    /// <returns>Locally confirmed candidates.</returns>
    internal Dictionary<Guid, Segment> ConfirmLocalConsensus(
        IReadOnlyList<QueuedEpisode> episodes,
        IReadOnlyDictionary<Guid, uint[]> fingerprints,
        IReadOnlyDictionary<Guid, Segment> candidates,
        AnalysisMode mode,
        CancellationToken cancellationToken)
    {
        _analysisMode = mode;
        if (candidates.Count == 0)
        {
            return [];
        }

        var orderedEpisodes = episodes
            .Where(episode =>
                fingerprints.TryGetValue(episode.EpisodeId, out var fingerprint) &&
                fingerprint.Length > 0)
            .OrderBy(episode => episode.EpisodeNumber)
            .ThenBy(episode => episode.EpisodeId)
            .ToList();
        var maximumGroupSize = Math.Min(_config.SettledSeasonChromaprintConsensusEpisodes, orderedEpisodes.Count);

        var localCandidates = new Dictionary<ConsensusRangeKey, Segment>();
        var matchingNeighbors = new Dictionary<ConsensusRangeKey, HashSet<ConsensusRangeKey>>();

        for (var leftIndex = 0; leftIndex < orderedEpisodes.Count; leftIndex++)
        {
            var leftEpisode = orderedEpisodes[leftIndex];
            var leftFingerprint = fingerprints[leftEpisode.EpisodeId];
            var lastNeighbor = Math.Min(orderedEpisodes.Count - 1, leftIndex + ConsensusNeighborRadius);
            for (var rightIndex = leftIndex + 1; rightIndex <= lastNeighbor; rightIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rightEpisode = orderedEpisodes[rightIndex];
                var rightFingerprint = fingerprints[rightEpisode.EpisodeId];

                var (leftCandidate, rightCandidate) = CompareEpisodes(
                    leftEpisode.EpisodeId,
                    leftFingerprint,
                    rightEpisode.EpisodeId,
                    rightFingerprint);

                var leftCandidateValid = leftCandidate.Valid &&
                    leftCandidate.Duration <= GetMaximumSegmentDuration(leftEpisode);
                var rightCandidateValid = rightCandidate.Valid &&
                    rightCandidate.Duration <= GetMaximumSegmentDuration(rightEpisode);

                if (mode == AnalysisMode.Credits)
                {
                    leftCandidate.Start += leftEpisode.CreditsFingerprintStart;
                    leftCandidate.End += leftEpisode.CreditsFingerprintStart;
                    rightCandidate.Start += rightEpisode.CreditsFingerprintStart;
                    rightCandidate.End += rightEpisode.CreditsFingerprintStart;
                }

                if (leftCandidateValid)
                {
                    KeepBetterCandidate(localCandidates, leftCandidate);
                }

                if (rightCandidateValid)
                {
                    KeepBetterCandidate(localCandidates, rightCandidate);
                }

                if (leftCandidateValid && rightCandidateValid)
                {
                    var leftRange = GetConsensusRangeKey(leftCandidate);
                    var rightRange = GetConsensusRangeKey(rightCandidate);
                    AddNeighbor(matchingNeighbors, leftRange, rightRange);
                    AddNeighbor(matchingNeighbors, rightRange, leftRange);
                }
            }
        }

        // Consensus confirms the season-selected ranges; it must not introduce a new endpoint
        // from a local pair that the season comparison itself did not select.
        foreach (var candidate in candidates.Values)
        {
            KeepBetterCandidate(localCandidates, candidate);
        }

        // Pairwise comparisons can find slightly different endpoints for the same opening in
        // different episode pairs. Join those compatible ranges within each episode so that
        // their neighboring pair matches contribute to one local group. Requiring the ranges
        // to overlap by most of the longer range keeps a longer cold open from borrowing the
        // consensus of a shorter intro that merely starts at the same time.
        foreach (var episodeRanges in localCandidates.Values.GroupBy(candidate => candidate.EpisodeId))
        {
            var ranges = episodeRanges.ToArray();
            for (var leftIndex = 0; leftIndex < ranges.Length; leftIndex++)
            {
                for (var rightIndex = leftIndex + 1; rightIndex < ranges.Length; rightIndex++)
                {
                    if (!AreConsensusRangesCompatible(ranges[leftIndex], ranges[rightIndex]))
                    {
                        continue;
                    }

                    var leftRange = GetConsensusRangeKey(ranges[leftIndex]);
                    var rightRange = GetConsensusRangeKey(ranges[rightIndex]);
                    AddNeighbor(matchingNeighbors, leftRange, rightRange);
                    AddNeighbor(matchingNeighbors, rightRange, leftRange);
                }
            }
        }

        var groups = new List<List<ConsensusRangeKey>>();
        var visited = new HashSet<ConsensusRangeKey>();
        foreach (var rangeKey in matchingNeighbors.Keys)
        {
            if (!visited.Add(rangeKey))
            {
                continue;
            }

            var group = new List<ConsensusRangeKey>();
            var pending = new Stack<ConsensusRangeKey>();
            pending.Push(rangeKey);
            while (pending.TryPop(out var currentRangeKey))
            {
                group.Add(currentRangeKey);
                foreach (var neighborKey in matchingNeighbors[currentRangeKey])
                {
                    if (visited.Add(neighborKey))
                    {
                        pending.Push(neighborKey);
                    }
                }
            }

            groups.Add(group);
        }

        // A season may contain multiple themes. When there are multiple comparably supported
        // patterns, lower the configured target to the smallest such group so each pattern can
        // qualify. A small, isolated pattern cannot lower the target for a larger group.
        var groupEpisodeCounts = groups
            .Select(group => group.Select(key => key.EpisodeId).Distinct().Count())
            .Where(count => count > 0)
            .ToArray();
        var largestGroupSize = groupEpisodeCounts.DefaultIfEmpty(0).Max();
        var comparableGroupSizes = groupEpisodeCounts
            .Where(count => count * 2 >= largestGroupSize)
            .ToArray();
        var minimumGroupSize = comparableGroupSizes.Length > 1
            ? Math.Min(maximumGroupSize, comparableGroupSizes.Min())
            : maximumGroupSize;
        var supermajoritySize =
            ((orderedEpisodes.Count * ConsensusSupermajorityNumerator) + (ConsensusSupermajorityDenominator - 1)) /
            ConsensusSupermajorityDenominator;
        if (largestGroupSize >= supermajoritySize)
        {
            minimumGroupSize = Math.Min(minimumGroupSize, largestGroupSize);
        }

        minimumGroupSize = Math.Max(
            PluginConfiguration.MinimumSettledSeasonChromaprintConsensusEpisodes,
            minimumGroupSize);

        var supportedRanges = new HashSet<ConsensusRangeKey>();
        foreach (var group in groups)
        {
            if (group.Select(key => key.EpisodeId).Distinct().Count() < minimumGroupSize)
            {
                continue;
            }

            foreach (var memberRange in group)
            {
                supportedRanges.Add(memberRange);
            }
        }

        var confirmed = new Dictionary<Guid, Segment>();

        foreach (var candidate in candidates.Values)
        {
            if (supportedRanges.Contains(GetConsensusRangeKey(candidate)))
            {
                KeepBetterCandidate(confirmed, candidate);
            }
        }

        var removed = candidates.Keys.Count(id => !confirmed.ContainsKey(id));
        if (removed > 0)
        {
            LogCandidatesWithoutLocalConsensus(_logger, mode, minimumGroupSize, removed, confirmed.Count);
        }

        return confirmed;
    }

    private static ConsensusRangeKey GetConsensusRangeKey(Segment candidate)
        => new(
            candidate.EpisodeId,
            (long)Math.Round(candidate.Start, MidpointRounding.AwayFromZero),
            (long)Math.Round(candidate.End, MidpointRounding.AwayFromZero));

    private static bool AreConsensusRangesCompatible(Segment left, Segment right)
    {
        var overlap = Math.Max(0, Math.Min(left.End, right.End) - Math.Max(left.Start, right.Start));
        var longerDuration = Math.Max(left.Duration, right.Duration);
        return longerDuration > 0 && overlap / longerDuration >= ConsensusMinimumRangeOverlap;
    }

    private static void AddNeighbor(
        Dictionary<ConsensusRangeKey, HashSet<ConsensusRangeKey>> matchingNeighbors,
        ConsensusRangeKey rangeKey,
        ConsensusRangeKey neighborKey)
    {
        if (!matchingNeighbors.TryGetValue(rangeKey, out var neighbors))
        {
            neighbors = [];
            matchingNeighbors.Add(rangeKey, neighbors);
        }

        neighbors.Add(neighborKey);
    }

    private void KeepBetterCandidate(Dictionary<ConsensusRangeKey, Segment> candidates, Segment candidate)
    {
        var rangeKey = GetConsensusRangeKey(candidate);
        if (!candidates.TryGetValue(rangeKey, out var saved) ||
            IsBetterCandidate(candidate, saved, _analysisMode, _config.AnchorRecapToColdOpen, _config.EndSnapThreshold))
        {
            candidates[rangeKey] = candidate;
        }
    }

    private void KeepBetterCandidate(Dictionary<Guid, Segment> candidates, Segment candidate)
    {
        if (!candidates.TryGetValue(candidate.EpisodeId, out var saved) ||
            IsBetterCandidate(candidate, saved, _analysisMode, _config.AnchorRecapToColdOpen, _config.EndSnapThreshold))
        {
            candidates[candidate.EpisodeId] = candidate;
        }
    }

    /// <summary>
    /// Analyze two episodes to find an introduction sequence shared between them.
    /// </summary>
    /// <param name="lhsId">First episode id.</param>
    /// <param name="lhsPoints">First episode fingerprint points.</param>
    /// <param name="rhsId">Second episode id.</param>
    /// <param name="rhsPoints">Second episode fingerprint points.</param>
    /// <returns>Intros for the first and second episodes.</returns>
    internal (Segment Lhs, Segment Rhs) CompareEpisodes(
        Guid lhsId,
        uint[] lhsPoints,
        Guid rhsId,
        uint[] rhsPoints)
    {
        // Creates an inverted fingerprint point index for both episodes.
        // For every point which is a 100% match, search for an introduction at that point.
        var (lhsRanges, rhsRanges) = SearchInvertedIndex(lhsId, lhsPoints, rhsId, rhsPoints);

        if (lhsRanges.Count > 0)
        {
            return SelectSharedRegion(lhsId, lhsRanges, rhsId, rhsRanges, _analysisMode, MaximumRegionDuration(Math.Min(lhsPoints.Length, rhsPoints.Length)), HardBoundaries(lhsId), HardBoundaries(rhsId));
        }

        LogSharedIntroNotFound(lhsId, rhsId);

        return (new Segment(lhsId), new Segment(rhsId));
    }

    /// <summary>
    /// Returns the minimum shared-region duration for the given analysis mode.
    /// </summary>
    /// <param name="mode">Analysis mode.</param>
    /// <param name="configuration">Plugin configuration containing the mode-specific minimum duration.</param>
    /// <returns>Minimum region duration in seconds.</returns>
    internal static double GetMinimumRegionDuration(AnalysisMode mode, PluginConfiguration configuration)
        => mode switch
        {
            AnalysisMode.Recap => RecapCardMinimumDuration,
            AnalysisMode.Credits => configuration.MinimumCreditsDuration,
            _ => configuration.MinimumIntroDuration,
        };

    /// <summary>
    /// Selects which shared audio region should be returned for the given analysis mode.
    /// Recap uses the earliest qualifying shared card/sting; other modes use the longest region.
    /// Credits grow it by the regions of other alignments within the credits merge gap on the
    /// same side in both episodes. A region starting within 5 s of the episode start is snapped to 0.
    /// </summary>
    /// <param name="lhsId">First episode id.</param>
    /// <param name="lhsRanges">First episode shared timecodes.</param>
    /// <param name="rhsId">Second episode id.</param>
    /// <param name="rhsRanges">Second episode shared timecodes, index-aligned with <paramref name="lhsRanges"/>.</param>
    /// <param name="mode">Analysis mode.</param>
    /// <param name="maximumDuration">The longest a credits region may grow to by joining, in seconds, measured from its snapped start.</param>
    /// <param name="lhsBoundaries">The first episode's hard boundaries on the ranges' clock; a join keeps the cap its start had.</param>
    /// <param name="rhsBoundaries">The second episode's, likewise.</param>
    /// <returns>Segments for the first and second episodes; invalid segments when there is no pair.</returns>
    internal static (Segment Lhs, Segment Rhs) SelectSharedRegion(
        Guid lhsId,
        List<TimeRange> lhsRanges,
        Guid rhsId,
        List<TimeRange> rhsRanges,
        AnalysisMode mode,
        double maximumDuration,
        IReadOnlyList<double>? lhsBoundaries = null,
        IReadOnlyList<double>? rhsBoundaries = null)
    {
        var pairCount = Math.Min(lhsRanges.Count, rhsRanges.Count);
        if (pairCount == 0)
        {
            return (new Segment(lhsId), new Segment(rhsId));
        }

        // The lists are index-aligned pairs from the same shift, so the pair is picked by the
        // left-hand range alone.
        var selected = 0;
        for (var i = 1; i < pairCount; i++)
        {
            var better = mode == AnalysisMode.Recap
                ? lhsRanges[i].Start < lhsRanges[selected].Start
                : lhsRanges[i].Duration > lhsRanges[selected].Duration;
            if (better)
            {
                selected = i;
            }
        }

        var lhs = new TimeRange(lhsRanges[selected]);
        var rhs = new TimeRange(rhsRanges[selected]);
        var (seedLhs, seedRhs) = (lhsRanges[selected], rhsRanges[selected]);

        // An end-title sequence whose styled part runs a few seconds longer in one episode matches
        // on one alignment and the roll after it on another, so the longest region holds only the
        // roll. A region of another alignment joins it when it lies past the same edge of the longest
        // region in both episodes, before its start or after its end, and reaches within the gap the
        // credits combiner merges across of the region joined so far: the combiner would merge the
        // two were both its candidates. A longer gap in either episode is a scene that plays between
        // them. The side is read against the longest region and the reach against the joined one,
        // and a region may overlap the joined one, so whichever joins first, every region on a side
        // within reach joins. Longer regions are tried first, which decides only between two joins
        // that fit the maximum apart but not together. A region joins once, so the passes end.
        List<int> others = [.. Enumerable.Range(0, pairCount).Where(i => i != selected).OrderByDescending(i => lhsRanges[i].Duration).ThenBy(i => lhsRanges[i].Start)];
        for (var joined = mode == AnalysisMode.Credits; joined;)
        {
            joined = false;
            foreach (var i in others.ToList())
            {
                var (otherLhs, otherRhs) = (lhsRanges[i], rhsRanges[i]);
                var before = otherLhs.Start < seedLhs.Start && otherRhs.Start < seedRhs.Start
                    && CreditsCandidateCombiner.WithinMergeGap(otherLhs.End, lhs.Start) && CreditsCandidateCombiner.WithinMergeGap(otherRhs.End, rhs.Start);
                var after = otherLhs.End > seedLhs.End && otherRhs.End > seedRhs.End
                    && CreditsCandidateCombiner.WithinMergeGap(lhs.End, otherLhs.Start) && CreditsCandidateCombiner.WithinMergeGap(rhs.End, otherRhs.Start);
                if (!before && !after)
                {
                    continue;
                }

                var joinedLhs = new TimeRange(Math.Min(lhs.Start, otherLhs.Start), Math.Max(lhs.End, otherLhs.End));
                var joinedRhs = new TimeRange(Math.Min(rhs.Start, otherRhs.Start), Math.Max(rhs.End, otherRhs.End));
                if (Math.Max(SnappedDuration(joinedLhs.Start, joinedLhs.End), SnappedDuration(joinedRhs.Start, joinedRhs.End)) <= maximumDuration
                    && CreditsCandidateCombiner.SameCap(lhsBoundaries ?? [], joinedLhs.Start, lhs.Start)
                    && CreditsCandidateCombiner.SameCap(rhsBoundaries ?? [], joinedRhs.Start, rhs.Start))
                {
                    (lhs, rhs) = (joinedLhs, joinedRhs);
                    others.Remove(i);
                    joined = true;
                }
            }
        }

        if (lhs.Start <= StartSnapSeconds)
        {
            lhs.Start = 0;
        }

        if (rhs.Start <= StartSnapSeconds)
        {
            rhs.Start = 0;
        }

        return (new Segment(lhsId, lhs), new Segment(rhsId, rhs));
    }

    /// <summary>
    /// Decides whether a candidate found in a later episode pair replaces the one already saved
    /// for the same episode. Longer wins. The exception is an anchored recap: a start beyond the
    /// start snap threshold means a sting past the cold open was found, and it beats a candidate
    /// that snaps to 0:00 whichever is longer.
    /// </summary>
    /// <param name="candidate">Newly found segment.</param>
    /// <param name="saved">Segment already saved for the same episode.</param>
    /// <param name="mode">Analysis mode.</param>
    /// <param name="anchorRecapToColdOpen">Whether recaps are anchored to the cold open.</param>
    /// <param name="endSnapThreshold">Configured episode boundary snap threshold in seconds.</param>
    /// <returns><see langword="true"/> when <paramref name="candidate"/> should replace <paramref name="saved"/>.</returns>
    internal static bool IsBetterCandidate(Segment candidate, Segment saved, AnalysisMode mode, bool anchorRecapToColdOpen, double endSnapThreshold)
    {
        if (mode == AnalysisMode.Recap && anchorRecapToColdOpen)
        {
            var candidateSnaps = TimeAdjustmentHelper.IsWithinStartSnapThreshold(candidate.Start, endSnapThreshold);
            var savedSnaps = TimeAdjustmentHelper.IsWithinStartSnapThreshold(saved.Start, endSnapThreshold);
            if (candidateSnaps != savedSnaps)
            {
                return !candidateSnaps;
            }
        }

        return candidate.Duration > saved.Duration;
    }

    private int GetMaximumSegmentDuration(QueuedEpisode episode)
    {
        return _analysisMode switch
        {
            AnalysisMode.Introduction => _config.MaximumIntroDuration,
            AnalysisMode.Recap => _config.MaximumRecapDetectionDuration,
            AnalysisMode.Credits => (int)(episode.Duration - episode.CreditsFingerprintStart - 1), // dont allow perfect matches to avoid false positives from duplicates
            _ => (int)episode.Duration
        };
    }

    private async Task<Segment?> BuildRecapFromChromaprintCandidateAsync(
        QueuedEpisode episode,
        Segment card,
        CancellationToken cancellationToken)
    {
        if (!card.Valid)
        {
            return null;
        }

        if (!_recapBoundaryCache.TryGetValue(episode.EpisodeId, out var maximumBoundary))
        {
            maximumBoundary = await RecapDetectionHelper.GetMaximumBoundaryAsync(
                _database,
                episode,
                _config,
                cancellationToken).ConfigureAwait(false);
            _recapBoundaryCache[episode.EpisodeId] = maximumBoundary;
        }

        if (maximumBoundary <= card.End)
        {
            return null;
        }

        if (!_recapBlackFrameCache.TryGetValue(episode.EpisodeId, out var blackFrames))
        {
            // Share the adaptive scan with ChapterAnalyzer so both recap consumers agree on
            // which frames count as black instead of diverging by analyzer order.
            blackFrames = await RecapDetectionHelper.DetectAdaptiveBlackFramesAsync(
                _ffmpegService,
                episode,
                maximumBoundary,
                _config,
                cancellationToken).ConfigureAwait(false);
            _recapBlackFrameCache[episode.EpisodeId] = blackFrames;
        }

        return RecapDetectionHelper.BuildRecapFromSting(
            episode.EpisodeId,
            card,
            blackFrames,
            _config.MinimumRecapDetectionDuration,
            maximumBoundary,
            _config.AnchorRecapToColdOpen);
    }

    /// <summary>
    /// Search for a shared introduction sequence using inverted indexes.
    /// </summary>
    /// <param name="lhsId">LHS ID.</param>
    /// <param name="lhsPoints">Left episode fingerprint points.</param>
    /// <param name="rhsId">RHS ID.</param>
    /// <param name="rhsPoints">Right episode fingerprint points.</param>
    /// <returns>List of shared TimeRanges between the left and right episodes.</returns>
    private (List<TimeRange> Lhs, List<TimeRange> Rhs) SearchInvertedIndex(
        Guid lhsId,
        uint[] lhsPoints,
        Guid rhsId,
        uint[] rhsPoints)
    {
        var lhsRanges = new List<TimeRange>();
        var rhsRanges = new List<TimeRange>();

        // Generate inverted indexes for the left and right episodes.
        var lhsIndex = CreateInvertedIndex(lhsId, lhsPoints);
        var rhsIndex = CreateInvertedIndex(rhsId, rhsPoints);
        var indexShifts = new HashSet<int>();

        // For all audio points in the left episode, check if the right episode has a point which matches exactly.
        // If an exact match is found, calculate the shift that must be used to align the points.
        foreach (var (originalPoint, lhsPosition) in lhsIndex)
        {
            for (var i = -1 * _config.InvertedIndexShift; i <= _config.InvertedIndexShift; i++)
            {
                if (rhsIndex.TryGetValue((uint)(originalPoint + i), out var rhsPosition))
                {
                    indexShifts.Add(rhsPosition - lhsPosition);
                }
            }
        }

        // Use all discovered shifts to compare the episodes.
        foreach (var shift in indexShifts)
        {
            var (lhsIndexContiguous, rhsIndexContiguous) = FindContiguous(lhsPoints, rhsPoints, shift);
            if (lhsIndexContiguous.End > 0 && rhsIndexContiguous.End > 0)
            {
                lhsRanges.Add(lhsIndexContiguous);
                rhsRanges.Add(rhsIndexContiguous);
            }
        }

        return (lhsRanges, rhsRanges);
    }

    /// <summary>
    /// Finds the longest contiguous region of similar audio between two fingerprints using the provided shift amount.
    /// </summary>
    /// <remarks>
    /// A run-length pass over the sample positions: a run continues while the gap between two
    /// similar samples is at most <see cref="PluginConfiguration.MaximumTimeSkip"/>. A longer gap
    /// still joins two neighbouring runs, outside Recap, when both last at least 8 s, the gap is at most half of
    /// the shorter one and the joined run stays within the mode's maximum duration. A joined run
    /// can join again, against its own length. The longest run wins, the earlier one on a tie.
    /// </remarks>
    /// <param name="lhs">First fingerprint to compare.</param>
    /// <param name="rhs">Second fingerprint to compare.</param>
    /// <param name="shiftAmount">Amount to shift one fingerprint by.</param>
    /// <returns>The shared range in each fingerprint, or two empty ranges when none is long enough.</returns>
    private (TimeRange Lhs, TimeRange Rhs) FindContiguous(
        uint[] lhs,
        uint[] rhs,
        int shiftAmount)
    {
        var leftOffset = shiftAmount < 0 ? -shiftAmount : 0;
        var rightOffset = shiftAmount > 0 ? shiftAmount : 0;
        var upperLimit = Math.Min(lhs.Length - leftOffset, rhs.Length - rightOffset);

        // Sample positions on the LHS.
        List<(int Start, int End)> runs = [];
        for (var i = 0; i < upperLimit; i++)
        {
            var lhsPosition = i + leftOffset;
            if (BitOperations.PopCount(lhs[lhsPosition] ^ rhs[i + rightOffset]) > _config.MaximumFingerprintPointDifferences)
            {
                continue;
            }

            if (runs.Count > 0 && (lhsPosition - runs[^1].End) * ChromaprintConstants.SampleDuration <= _config.MaximumTimeSkip)
            {
                runs[^1] = (runs[^1].Start, lhsPosition);
            }
            else
            {
                runs.Add((lhsPosition, lhsPosition));
            }
        }

        // Every RHS position is its LHS position plus the shift.
        var positionShift = rightOffset - leftOffset;

        // A join only lengthens runs, so passes repeat until none joins, whichever side is longer.
        // A join past the mode maximum would get the whole comparison discarded, so it is refused,
        // measured from where SelectSharedRegion will start it on each side. A recap needs only where
        // its sting starts, and a join can carry the sting's end past the closing black run or the
        // boundary its rebuild reads, which costs the pair the recap, so a recap never joins.
        var maximumDuration = MaximumRegionDuration(Math.Min(lhs.Length, rhs.Length));
        var joined = _analysisMode != AnalysisMode.Recap;
        while (joined)
        {
            joined = false;
            for (var i = 0; i + 1 < runs.Count; i++)
            {
                var (start, end) = (runs[i].Start, runs[i + 1].End);
                if (Bridges(runs[i], runs[i + 1])
                    && Math.Max(
                        SnappedDuration(start * ChromaprintConstants.SampleDuration, end * ChromaprintConstants.SampleDuration),
                        SnappedDuration((start + positionShift) * ChromaprintConstants.SampleDuration, (end + positionShift) * ChromaprintConstants.SampleDuration)) <= maximumDuration)
                {
                    runs[i] = (runs[i].Start, runs[i + 1].End);
                    runs.RemoveAt(i + 1);
                    joined = true;
                }
            }
        }

        var bestStart = -1;
        var bestEnd = -1;
        foreach (var (start, end) in runs)
        {
            if (bestStart < 0 || end - start > bestEnd - bestStart)
            {
                (bestStart, bestEnd) = (start, end);
            }
        }

        if (bestStart < 0 || (bestEnd - bestStart) * ChromaprintConstants.SampleDuration < GetMinimumRegionDuration(_analysisMode, _config))
        {
            return (new TimeRange(), new TimeRange());
        }

        return (
            new TimeRange(bestStart * ChromaprintConstants.SampleDuration, bestEnd * ChromaprintConstants.SampleDuration),
            new TimeRange((bestStart + positionShift) * ChromaprintConstants.SampleDuration, (bestEnd + positionShift) * ChromaprintConstants.SampleDuration));
    }

    private IReadOnlyList<double> HardBoundaries(Guid episodeId)
        => _hardBoundaries?.GetValueOrDefault(episodeId) ?? [];

    // The bound GetMaximumSegmentDuration later applies to a match. A credits fingerprint covers
    // the credits window, whose length stands in for the episode's window minus 1 s.
    private double MaximumRegionDuration(int fingerprintLength)
        => _analysisMode switch
        {
            AnalysisMode.Introduction => _config.MaximumIntroDuration,
            AnalysisMode.Credits => (fingerprintLength * ChromaprintConstants.SampleDuration) - 1,
            _ => double.MaxValue,
        };

    // A region's length once SelectSharedRegion snaps its start, in seconds.
    private static double SnappedDuration(double start, double end)
        => end - (start <= StartSnapSeconds ? 0 : start);

    private static bool Bridges((int Start, int End) left, (int Start, int End) right)
    {
        var shorter = Math.Min(left.End - left.Start, right.End - right.Start) * ChromaprintConstants.SampleDuration;
        return shorter >= BridgeMinimumRunDuration
            && (right.Start - left.End) * ChromaprintConstants.SampleDuration <= shorter * BridgeMaximumGapShare;
    }

    /// <summary>
    /// Transforms a Chromaprint into an inverted index of fingerprint points to the last index it appeared at.
    /// </summary>
    /// <param name="id">Episode ID.</param>
    /// <param name="fingerprint">Chromaprint fingerprint.</param>
    /// <returns>Inverted index.</returns>
    private Dictionary<uint, int> CreateInvertedIndex(Guid id, uint[] fingerprint)
    {
        if (_invertedIndexCache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        var invIndex = new Dictionary<uint, int>();

        for (int i = 0; i < fingerprint.Length; i++)
        {
            // Get the current point.
            var point = fingerprint[i];

            // Append the current sample's timecode to the collection for this point.
            invIndex[point] = i;
        }

        _invertedIndexCache[id] = invIndex;

        return invIndex;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Caught fingerprint error for \"{Path}\"")]
    private partial void LogCaughtFingerprintError(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chromaprint fingerprint scan for {Episode} (\"{Path}\") timed out. " + FFmpegProcessRunner.ScanTimeoutHint)]
    private partial void LogFingerprintTimeout(Exception exception, string episode, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error adjusting the {Mode} boundaries for {Episode}")]
    private partial void LogErrorAdjustingIntro(Exception exception, AnalysisMode mode, string episode);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Unable to find a shared introduction sequence between {LHS} and {RHS}")]
    private partial void LogSharedIntroNotFound(Guid lhs, Guid rhs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Discarding the {Mode} region shared between {LHS} and {RHS}: {Duration:F2}s exceeds the maximum of {Maximum}s")]
    private partial void LogSharedRegionTooLong(Guid lhs, Guid rhs, AnalysisMode mode, double duration, int maximum);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Mode} Chromaprint consensus removed {RemovedCount} candidate(s) without range-specific support from a {MinimumGroupSize}-episode local group; {ConfirmedCount} candidate(s) remain")]
    private static partial void LogCandidatesWithoutLocalConsensus(ILogger logger, AnalysisMode mode, int minimumGroupSize, int removedCount, int confirmedCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Credits of {Episode} end at {End:F2}s instead of {SharedEnd:F2}s, where most of {Votes} neighbours end their match: the rest is a preview only some share")]
    private partial void LogCreditsEndedBeforeSharedPreview(Guid episode, double sharedEnd, double end, int votes);

    private readonly record struct ConsensusRangeKey(Guid EpisodeId, long StartSecond, long EndSecond);
}

/// <summary>
/// The outcome of a season-wide chromaprint comparison.
/// </summary>
/// <param name="Candidates">The raw candidate per episode id, in file seconds.</param>
/// <param name="FingerprintFailures">The episodes that still needed analysis and whose fingerprint failed.</param>
/// <param name="PreviewBoundaryChanges">The episode ids whose candidates were shortened by the shared-preview vote.</param>
/// <param name="ComparisonIncomplete">The analysis targets that had no usable comparison pair.</param>
internal sealed record ChromaprintCandidates(
    Dictionary<Guid, Segment> Candidates,
    HashSet<Guid> FingerprintFailures,
    HashSet<Guid> PreviewBoundaryChanges,
    HashSet<Guid> ComparisonIncomplete);
