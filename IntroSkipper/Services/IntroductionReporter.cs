// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

using IntroSkipper.Analyzers;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.FFmpeg;
using IntroSkipper.Helper;
using IntroSkipper.Manager;
using IntroSkipper.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace IntroSkipper.Services;

/// <summary>
/// Works out why an item has no introduction, when someone asks. It reruns chapter matching and
/// the audio comparison from saved data under the current settings, so it explains what a scan
/// would find now, not what an earlier scan saw.
/// </summary>
/// <remarks>
/// Writes nothing to the segment database and never extracts a fingerprint. It can run ffprobe:
/// once per looked-up episode to resolve the audio stream, and once to read embedded chapters.
/// Shared audio is reported before silence, keyframe and chapter snapping, which can move its ends.
/// </remarks>
/// <param name="loggerFactory">Logger factory.</param>
/// <param name="seasonResolver">Resolver of library items into seasons.</param>
/// <param name="ffmpegService">FFmpeg service.</param>
/// <param name="cacheService">Detection cache service.</param>
/// <param name="database">Segment database facade.</param>
public sealed class IntroductionReporter(
    ILoggerFactory loggerFactory,
    SeasonResolver seasonResolver,
    IFFmpegService ffmpegService,
    DetectionCacheService cacheService,
    IntroSkipperDatabase database)
{
    /// <summary>
    /// The most episodes one report compares with, nearest first, which bounds a request on a
    /// season with hundreds of episodes.
    /// </summary>
    internal const int MaximumComparisons = 25;

    /// <summary>
    /// The most episodes one report looks up a fingerprint for, nearest first. An episode whose
    /// saved fingerprint is of another audio stream costs an ffprobe without being compared.
    /// </summary>
    internal const int MaximumLookups = 50;

    /// <summary>
    /// The most pairs of other episodes one report compares with each other, closest numbers first.
    /// </summary>
    internal const int MaximumSeasonPairs = 60;

    private const AnalysisMode Mode = AnalysisMode.Introduction;

    /// <summary>
    /// Builds the report for an episode or movie.
    /// </summary>
    /// <param name="itemId">Episode or movie id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The report, or <see langword="null"/> when the id names no episode or movie.</returns>
    public async Task<IntroductionReport?> BuildAsync(Guid itemId, CancellationToken cancellationToken)
    {
        if (Plugin.Instance!.GetItem(itemId) is not { } item || item is not (Episode or Movie))
        {
            return null;
        }

        IntroductionReport Unresolved(ReportReason reason) => new(itemId, null, null, ReportRecordState.None, 0, 0, [new ReportFinding(reason)]);

        // The dashboard also lists items no pass resolves, so each gets a reason of its own.
        if (item.IsVirtualItem)
        {
            return Unresolved(ReportReason.MissingEpisode);
        }

        if (seasonResolver.PluginDisabledFor(item))
        {
            return Unresolved(ReportReason.LibraryDisabled);
        }

        if (seasonResolver.OwnersOf([itemId]) is not [var owner])
        {
            return Unresolved(ReportReason.NotReady);
        }

        var config = Plugin.Instance.Configuration;
        var season = seasonResolver.Resolve(owner, includeExcluded: true)
            .FirstOrDefault(candidate => candidate.Episodes.Any(episode => episode.EpisodeId == itemId));
        if (season is null)
        {
            return Unresolved(ReportReason.NotReady);
        }

        var episode = season.Episodes.First(candidate => candidate.EpisodeId == itemId);

        // A pass drops excluded episodes and files missing on disk before it compares.
        QueuedEpisode[] others = [.. season.Episodes.Where(candidate => candidate.EpisodeId != itemId && !candidate.IsExcluded && File.Exists(candidate.Path))];
        var isMovie = episode.Category == QueuedMediaCategory.Movie;

        var overrides = await database.GetAnalysisOverridesAsync(season.Key, cancellationToken).ConfigureAwait(false);
        var recheckRequest = await database.GetAnalysisRecheckRequestAsync(cancellationToken).ConfigureAwait(false);
        BaseItemAnalyzerTask.ApplySeasonInputs(season.Episodes, overrides, recheckRequest, config);
        foreach (var candidate in season.Episodes)
        {
            BaseItemAnalyzerTask.SetIntroductionWindow(candidate, config);
        }

        var snapshot = await database.GetSeasonQueueSnapshotAsync(season.Key, [itemId], cancellationToken).ConfigureAwait(false);
        var action = snapshot.AnalyzerActionByMode.TryGetValue(Mode, out var savedAction) ? savedAction : AnalyzerAction.Default;
        var ffmpegValid = await ffmpegService.CheckFFmpegVersionAsync(cancellationToken).ConfigureAwait(false);
        AnalysisRecord? record = snapshot.AnalysisRecords.TryGetValue((itemId, Mode), out var stored) ? stored : null;
        var recordState = record is not { } known || known.ConfigHash.Length == 0 ? ReportRecordState.None
            : IsCurrent(known.ConfigHash, episode, action, ffmpegValid, config) ? ReportRecordState.Current
            : ReportRecordState.OtherSettings;

        List<ReportFinding> findings = [];
        var compared = 0;
        IntroductionReport Report() => new(
            itemId,
            isMovie ? null : episode.SeasonNumber,
            isMovie ? null : episode.EpisodeNumber,
            recordState,
            compared,
            others.Length,
            findings);

        var rows = await database.GetSegmentsAsync(itemId, includeSuppressed: true, cancellationToken).ConfigureAwait(false);
        if (rows.FirstOrDefault(row => row.Type == Mode && row.State == SegmentState.Active) is { } active)
        {
            findings.Add(new ReportFinding(ReportReason.HasIntroduction, TickConversions.ToSeconds(active.StartTicks), TickConversions.ToSeconds(active.EndTicks)));
            return Report();
        }

        if (Obstacle(episode, record, action, config) is { } obstacle)
        {
            findings.Add(new ReportFinding(obstacle));
            return Report();
        }

        if (AnalysisEligibility.IsSeasonZeroOptedOut(episode, config))
        {
            findings.Add(new ReportFinding(ReportReason.SpecialsNotScanned));
        }

        var chapters = config.ChapterSource == ChapterSource.JellyfinTable
            ? Plugin.Instance.GetChapters(itemId)
            : await ffmpegService.GetEmbeddedChaptersAsync(episode, cancellationToken).ConfigureAwait(false);
        if (chapters is null)
        {
            findings.Add(new ReportFinding(ReportReason.ChaptersUnreadable));
            return Report();
        }

        episode.Chapters = chapters;
        if (await ExplainChaptersAsync(episode, rows, config, findings, cancellationToken).ConfigureAwait(false))
        {
            return Report();
        }

        if (isMovie)
        {
            findings.Add(new ReportFinding(ReportReason.MovieNotCompared));
        }
        else if (!ffmpegValid)
        {
            findings.Add(new ReportFinding(ReportReason.ChromaprintUnavailable));
        }
        else if (others.Length == 0)
        {
            findings.Add(new ReportFinding(ReportReason.NoOtherEpisodes));
        }
        else
        {
            compared = await ExplainSharedAudioAsync(episode, others, season, rows, config, findings, cancellationToken).ConfigureAwait(false);
        }

        return Report();
    }

    // What keeps the item out of analysis whatever its content, or null.
    private static ReportReason? Obstacle(QueuedEpisode episode, AnalysisRecord? record, AnalyzerAction action, PluginConfiguration config)
        => episode.IsExcluded ? ReportReason.Excluded
            : !File.Exists(episode.Path) ? ReportReason.FileMissing
            : !config.ScanIntroduction ? ReportReason.ScanDisabled
            : action == AnalyzerAction.None ? ReportReason.SeasonActionNone
            : record?.FileVersion is { } analyzed && episode.FileVersion is { } current && analyzed != current ? ReportReason.FileReplaced
            : null;

    // Whether the verifier would settle the record by its configuration hash: under either
    // chapter source, and also as made with Chromaprint while the capability check fails.
    private static bool IsCurrent(string storedHash, QueuedEpisode episode, AnalyzerAction action, bool ffmpegValid, PluginConfiguration config)
    {
        var inputs = BaseItemAnalyzerTask.HashInputs(episode, config);
        return Enum.GetValues<ChapterSource>().Any(source =>
            storedHash == ConfigHasher.Analysis(config, Mode, action, ffmpegValid, inputs, chapterSource: source)
            || storedHash == ConfigHasher.Analysis(config, Mode, action, ffmpegValid: true, inputs, chapterSource: source));
    }

    private static bool IsDeletedRange(double start, double end, IReadOnlyList<DbSegment> rows)
        => TickConversions.TryFromSecondsRange(start, end, out var startTicks, out var endTicks)
            && AutoSegmentAdmissionPolicy.Check(Mode, startTicks, endTicks, rows) == AutoSegmentRejection.Tombstone;

    // Returns true when a scan would store a chapter match, so no later analyzer runs.
    private async Task<bool> ExplainChaptersAsync(
        QueuedEpisode episode,
        IReadOnlyList<DbSegment> rows,
        PluginConfiguration config,
        List<ReportFinding> findings,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger<ChapterAnalyzer>();
        var (enabled, matches, nearMisses) = new ChapterAnalyzer(logger, ffmpegService, database, config).ExplainChapters(episode, Mode);
        if (!enabled)
        {
            findings.Add(new ReportFinding(ReportReason.ChapterMatchingOff));
            return false;
        }

        if (matches is [var match, ..])
        {
            // A chapter range is adjusted by the configured offsets alone, which runs no ffmpeg.
            var adjusted = await new TimeAdjustmentHelper(logger, config, Mode, ffmpegService)
                .AdjustIntroTimesAsync(episode, match, chapterSourced: true, cancellationToken).ConfigureAwait(false);
            if (!adjusted.Valid)
            {
                findings.Add(new ReportFinding(ReportReason.ChapterRemovedByOffsets, match.Start, match.End));
                return false;
            }

            findings.Add(new ReportFinding(ReportReason.ChapterMatched, adjusted.Start, adjusted.End));
            if (!IsDeletedRange(adjusted.Start, adjusted.End, rows))
            {
                return true;
            }

            findings.Add(new ReportFinding(ReportReason.BlockedByDeletedSegment, adjusted.Start, adjusted.End));
            return false;
        }

        if (nearMisses.Count == 0)
        {
            findings.Add(new ReportFinding(episode.Chapters.Count == 0 ? ReportReason.NoChapters : ReportReason.NoChapterNameMatched));
            return false;
        }

        findings.AddRange(nearMisses.Select(miss => new ReportFinding(miss.Reason, miss.Range.Start, miss.Range.End, miss.Limit, miss.Name)));
        return false;
    }

    // Returns how many episodes the audio was compared with.
    private async Task<int> ExplainSharedAudioAsync(
        QueuedEpisode episode,
        QueuedEpisode[] others,
        ResolvedSeason season,
        IReadOnlyList<DbSegment> rows,
        PluginConfiguration config,
        List<ReportFinding> findings,
        CancellationToken cancellationToken)
    {
        if (await ffmpegService.ReadCachedFingerprintAsync(episode, Mode, cancellationToken).ConfigureAwait(false) is not { Length: > 0 } points)
        {
            var failed = WarningManager.GetFingerprintFailures().Failures
                .Any(failure => failure.StartsWith(episode.EpisodeId.ToString("N"), StringComparison.Ordinal));
            findings.Add(new ReportFinding(failed ? ReportReason.FingerprintFailed : ReportReason.FingerprintMissing));
            return 0;
        }

        var analyzer = new ChromaprintAnalyzer(loggerFactory.CreateLogger<ChromaprintAnalyzer>(), ffmpegService, cacheService, database, config);
        var order = season.Episodes.Select((candidate, index) => (candidate.EpisodeId, index)).ToDictionary(entry => entry.EpisodeId, entry => entry.index);
        Dictionary<SharedAudioVerdict, (Segment Region, int EpisodeNumber)> longest = [];
        List<(QueuedEpisode Episode, uint[] Points)> comparedOthers = [];
        foreach (var other in others.OrderBy(candidate => Math.Abs(candidate.EpisodeNumber - episode.EpisodeNumber)).Take(MaximumLookups))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ffmpegService.ReadCachedFingerprintAsync(other, Mode, cancellationToken).ConfigureAwait(false) is not { Length: > 0 } otherPoints)
            {
                continue;
            }

            // The maximum applies to the later episode's region, so the pair keeps analysis order.
            var isFirst = order[episode.EpisodeId] < order[other.EpisodeId];
            var (lhs, rhs, verdict) = isFirst
                ? analyzer.ExplainIntroductionPair(episode.EpisodeId, points, other.EpisodeId, otherPoints)
                : analyzer.ExplainIntroductionPair(other.EpisodeId, otherPoints, episode.EpisodeId, points);
            var region = isFirst ? lhs : rhs;
            if (region.Valid && (!longest.TryGetValue(verdict, out var saved) || region.Duration > saved.Region.Duration))
            {
                longest[verdict] = (region, other.EpisodeNumber);
            }

            comparedOthers.Add((other, otherPoints));
            if (comparedOthers.Count == MaximumComparisons)
            {
                break;
            }
        }

        if (comparedOthers.Count == 0)
        {
            findings.Add(new ReportFinding(ReportReason.OtherFingerprintsMissing));
            return 0;
        }

        ReportFinding Finding(ReportReason reason, SharedAudioVerdict verdict, double? limit)
            => new(reason, longest[verdict].Region.Start, longest[verdict].Region.End, limit, OtherEpisodeNumber: longest[verdict].EpisodeNumber);

        if (longest.TryGetValue(SharedAudioVerdict.Accepted, out var accepted))
        {
            findings.Add(Finding(ReportReason.SharedAudioMatched, SharedAudioVerdict.Accepted, null));
            if (IsDeletedRange(accepted.Region.Start, accepted.Region.End, rows))
            {
                findings.Add(new ReportFinding(ReportReason.BlockedByDeletedSegment, accepted.Region.Start, accepted.Region.End));
            }
            else if (config.UseSettledSeasonChromaprintConsensus && SeasonReanalysisPlanner.IsSettledForReanalysis(season.Episodes, config, DateTime.UtcNow))
            {
                findings.Add(new ReportFinding(ReportReason.ConsensusNotChecked));
            }
        }
        else if (longest.ContainsKey(SharedAudioVerdict.TooLong))
        {
            findings.Add(Finding(ReportReason.SharedAudioTooLong, SharedAudioVerdict.TooLong, config.MaximumIntroDuration));
        }
        else
        {
            findings.Add(longest.ContainsKey(SharedAudioVerdict.TooShort)
                ? Finding(ReportReason.SharedAudioTooShort, SharedAudioVerdict.TooShort, config.MinimumIntroDuration)
                : new ReportFinding(ReportReason.NoSharedAudio));
            if (ExplainOtherEpisodes(analyzer, comparedOthers, order, cancellationToken) is { } seasonFinding)
            {
                findings.Add(seasonFinding);
            }
        }

        return comparedOthers.Count;
    }

    // Tells an item that differs from its season apart from a season whose episodes all differ.
    // Null when there is no other pair, or when a pair shares more than the maximum, which fits
    // neither case.
    private static ReportFinding? ExplainOtherEpisodes(
        ChromaprintAnalyzer analyzer,
        List<(QueuedEpisode Episode, uint[] Points)> others,
        Dictionary<Guid, int> order,
        CancellationToken cancellationToken)
    {
        // Neighbours share an intro most often, so they come first. Pairs keep analysis order.
        var inOrder = others.OrderBy(other => order[other.Episode.EpisodeId]).ToArray();
        var pairs = inOrder
            .SelectMany((lhs, index) => inOrder.Skip(index + 1).Select(rhs => (Lhs: lhs, Rhs: rhs)))
            .OrderBy(pair => Math.Abs(pair.Rhs.Episode.EpisodeNumber - pair.Lhs.Episode.EpisodeNumber))
            .Take(MaximumSeasonPairs);
        var compared = 0;
        var foundTooLong = false;
        foreach (var (lhs, rhs) in pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            compared++;
            var (_, _, verdict) = analyzer.ExplainIntroductionPair(lhs.Episode.EpisodeId, lhs.Points, rhs.Episode.EpisodeId, rhs.Points);
            if (verdict == SharedAudioVerdict.Accepted)
            {
                return new ReportFinding(ReportReason.OtherEpisodesMatch, ComparedPairs: compared);
            }

            foundTooLong |= verdict == SharedAudioVerdict.TooLong;
        }

        return compared == 0 || foundTooLong ? null : new ReportFinding(ReportReason.NoEpisodesMatch, ComparedPairs: compared);
    }
}
