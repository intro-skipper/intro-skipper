// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only
namespace IntroSkipper.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Analyzers;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.FFmpeg;
using IntroSkipper.Helper;
using IntroSkipper.Manager;
using IntroSkipper.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IntroSkipper.Tests.StubFFmpegService;

public sealed class TestBaseItemAnalyzerTaskOrchestration
{
    // Enabling subtitle detection reuses the Chromaprint recap and rescans only subtitles.
    // Disabling it leaves subtitle-found recaps nothing to stand on: the analyzers ranked
    // below subtitles never ran for them, so they get the full chain.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubtitleSettingChange_ReusesAChromaprintRecap_AndReanalyzesASubtitleRecap(bool subtitleEnabled)
    {
        var previousConfig = new PluginConfiguration { EnableSubtitleRecapDetection = !subtitleEnabled };
        var config = new PluginConfiguration { EnableSubtitleRecapDetection = subtitleEnabled };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var previousHash = ConfigHasher.Analysis(previousConfig, AnalysisMode.Recap, AnalyzerAction.Default, ffmpegValid: true);
        var seasonId = Guid.NewGuid();
        var episodes = Enumerable.Range(1, 2).Select(number => new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = seasonId,
            SeasonNumber = 1,
            EpisodeNumber = number,
            Name = $"Episode {number}",
            Duration = 180,
            Path = $"/media/episode-{number}.mkv",
        }).ToArray();
        foreach (var episode in episodes)
        {
            await database.ReplaceAutoSegmentsAsync(
                episode.EpisodeId,
                AnalysisMode.Recap,
                [new Segment(episode.EpisodeId, new TimeRange(subtitleEnabled ? 5 : 30, subtitleEnabled ? 15 : 40))],
                subtitleEnabled ? SegmentSource.Chromaprint : SegmentSource.Subtitle,
                previousHash);

            await database.MarkItemsAnalyzedAsync(AnalysisMode.Recap, [episode.EpisodeId], previousHash);
        }

        var snapshot = await database.GetSeasonQueueSnapshotAsync(episodes[0].SeasonId, episodes.Select(episode => episode.EpisodeId).ToArray());
        foreach (var episode in episodes)
        {
            new QueueVerifier(config, [AnalysisMode.Recap], snapshot, ffmpegValid: true, new SeasonHashInputs(string.Empty)).Classify(episode);
            Assert.True(episode.NeedsSubtitleOnlyReanalysis(AnalysisMode.Recap));
        }

        var ffmpeg = new StubFFmpegService
        {
            Subtitles = _ => new([], Complete: true),
            Fingerprints = (episode, _) => [.. Enumerable.Range(0, 400).Select(i => (uint)((episode.EpisodeNumber << 20) + i))],
        };
        var task = CreateTask(ffmpeg, database);

        await task.AnalyzeItemsAsync(episodes, AnalysisMode.Recap, AnalyzerAction.Default, true, CancellationToken.None);

        Assert.Equal(subtitleEnabled ? 0 : episodes.Length, ffmpeg.FingerprintCalls);
        Assert.All(episodes, episode => Assert.Equal(
            subtitleEnabled ? EpisodeState.Analyzed : EpisodeState.NotAnalyzed,
            episode.GetAnalyzed(AnalysisMode.Recap)));
        foreach (var episode in episodes)
        {
            var segments = await database.GetSegmentsAsync(episode.EpisodeId);
            if (subtitleEnabled)
            {
                Assert.Equal(SegmentSource.Chromaprint, Assert.Single(segments).Source);
            }
            else
            {
                Assert.Empty(segments);
            }
        }
    }

    [Fact]
    public async Task SubtitleOnlyRecapEpisode_RemainsChromaprintComparisonReference()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = true,
            ChapterAnalyzerRecapPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var seasonId = Guid.NewGuid();
        var subtitleOnly = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = seasonId,
            SeasonNumber = 1,
            EpisodeNumber = 1,
            Name = "Subtitle-only episode",
            Duration = 180,
            Path = "/media/episode-1.mkv",
        };
        var conventional = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = seasonId,
            SeasonNumber = 1,
            EpisodeNumber = 2,
            Name = "Conventional episode",
            Duration = 180,
            Path = "/media/episode-2.mkv",
        };
        await database.ReplaceAutoSegmentsAsync(
            subtitleOnly.EpisodeId,
            AnalysisMode.Recap,
            [new Segment(subtitleOnly.EpisodeId, new TimeRange(20, 40))],
            SegmentSource.Chromaprint,
            "previous-hash");
        subtitleOnly.MarkSubtitleOnlyReanalysis(AnalysisMode.Recap);
        var ffmpeg = new StubFFmpegService
        {
            Fingerprints = (_, _) => [1, 2, 3, 4],
            Subtitles = _ => new([], Complete: true),
        };
        var task = CreateTask(ffmpeg, database);

        await task.AnalyzeItemsAsync([subtitleOnly, conventional], AnalysisMode.Recap, AnalyzerAction.Default, true, CancellationToken.None);

        Assert.Equal(2, ffmpeg.FingerprintCalls);
        Assert.Equal(EpisodeState.Analyzed, subtitleOnly.GetAnalyzed(AnalysisMode.Recap));
        Assert.Equal(SegmentSource.Chromaprint, Assert.Single(await database.GetSegmentsAsync(subtitleOnly.EpisodeId)).Source);
    }

    [Fact]
    public async Task SubtitleOnlyRecapRefresh_InvalidPatternDoesNotSettleNewHash()
    {
        const string previousHash = "previous-subtitle-hash";
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = true,
            SubtitleRecapPattern = "[",
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Name = "Episode",
            Duration = 180,
        };
        await database.ReplaceAutoSegmentsAsync(
            episode.EpisodeId,
            AnalysisMode.Recap,
            [new Segment(episode.EpisodeId, new TimeRange(30, 45))],
            SegmentSource.Subtitle,
            previousHash);
        await database.MarkItemsAnalyzedAsync(AnalysisMode.Recap, [episode.EpisodeId], previousHash);
        episode.MarkSubtitleOnlyReanalysis(AnalysisMode.Recap);
        var task = CreateTask(new StubFFmpegService(), database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Recap, AnalyzerAction.Default, false, CancellationToken.None);

        Assert.Equal(EpisodeState.AnalysisFailed, episode.GetAnalyzed(AnalysisMode.Recap));
        Assert.Equal(SubtitleOutcome.Unresolved, episode.GetSubtitleOutcome(AnalysisMode.Recap));
        Assert.Equal(SegmentSource.Subtitle, Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId)).Source);
        var snapshot = await database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        Assert.Equal(previousHash, snapshot.AnalysisRecords[(episode.EpisodeId, AnalysisMode.Recap)].ConfigHash);
    }

    [Theory]
    [InlineData(AnalyzerAction.Chromaprint, false, true)]
    [InlineData(AnalyzerAction.Default, true, true)]
    [InlineData(AnalyzerAction.Chromaprint, false, false)]
    [InlineData(AnalyzerAction.Default, true, false)]
    public async Task SubtitleOnlyRecapRefresh_PreservesPreferredChromaprintResult(AnalyzerAction action, bool preferChromaprint, bool ffmpegValid)
    {
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = true,
            PreferChromaprint = preferChromaprint,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Name = "Episode",
            Duration = 180,
        };
        await database.ReplaceAutoSegmentsAsync(
            episode.EpisodeId,
            AnalysisMode.Recap,
            [new Segment(episode.EpisodeId, new TimeRange(20, 40))],
            SegmentSource.Chromaprint,
            "old-hash");
        episode.MarkSubtitleOnlyReanalysis(AnalysisMode.Recap);
        var extractionCalled = false;
        var task = CreateTask(
            new StubFFmpegService
            {
                Subtitles = _ =>
                {
                    extractionCalled = true;
                    return new([], Complete: true);
                },
            },
            database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Recap, action, ffmpegValid, CancellationToken.None);

        Assert.False(extractionCalled);
        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Recap));
        var recap = Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId));
        Assert.Equal(SegmentSource.Chromaprint, recap.Source);
    }

    // A Chromaprint recap the season prefers runs before subtitle matching. A subtitle recap
    // an earlier configuration left is stale and must not block it, whether or not its cue
    // still matches.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreferredChromaprint_ReplacesAStaleSubtitleRecap(bool cueMatches)
    {
        var config = StingConfig();
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var (a, c) = await StingEpisodesAsync(database);
        await database.ReplaceAutoSegmentsAsync(a.EpisodeId, AnalysisMode.Recap, [new Segment(a.EpisodeId, new TimeRange(10, 100))], SegmentSource.Subtitle, "old-recap-hash");
        var ffmpeg = StingFfmpeg(_ => new(cueMatches ? [new SubtitleCue(10, 13, "Previously on the show")] : [], Complete: true));

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync([a, c], AnalysisMode.Recap, AnalyzerAction.Default, true, CancellationToken.None);

        var recap = Assert.Single(await ActiveRowsAsync(database, a.EpisodeId, AnalysisMode.Recap));
        Assert.Equal((SegmentSource.Chromaprint, a.AnalysisConfigHash), (recap.Source, recap.ConfigHash));
    }

    // A subtitle recap from an incomplete scan stands under the current hash, and the episode
    // was left unrecorded so a later pass retries the scan. The preferred Chromaprint recap
    // ranks below it, so its write is refused, which must not settle the episode before the
    // subtitle analyzer gets the retry.
    [Fact]
    public async Task BlockedPreferredChromaprintWrite_LeavesTheSubtitleRetry()
    {
        var config = StingConfig();
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var (a, c) = await StingEpisodesAsync(database);
        var hash = ConfigHasher.Analysis(config, AnalysisMode.Recap, AnalyzerAction.Default, true);
        await database.ReplaceAutoSegmentsAsync(a.EpisodeId, AnalysisMode.Recap, [new Segment(a.EpisodeId, new TimeRange(10, 100))], SegmentSource.Subtitle, hash);
        var ffmpeg = StingFfmpeg(episode => new(episode.EpisodeId == a.EpisodeId ? [new SubtitleCue(20, 23, "Previously on the show")] : [], Complete: true));

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync([a, c], AnalysisMode.Recap, AnalyzerAction.Default, true, CancellationToken.None);

        var recap = Assert.Single(await ActiveRowsAsync(database, a.EpisodeId, AnalysisMode.Recap));
        Assert.Equal((SegmentSource.Subtitle, 20d), (recap.Source, TickConversions.ToSeconds(recap.StartTicks)));
    }

    // A tombstone at 20-50 s refuses the preferred Chromaprint intro of one episode, which
    // Chromaprint quantizes to start at 19.94 s. That episode is left to the chapter
    // analyzer after it, which finds an intro the tombstone does not cover; the other
    // episode keeps the Chromaprint intro.
    [Fact]
    public async Task IntroductionMode_TombstoneRefusesTheChromaprintIntro_LeavesTheEpisodeToTheChapterAnalyzer()
    {
        var config = StingConfig();
        ChapterInfo[] chapters =
        [
            new() { Name = "Episode", StartPositionTicks = 0 },
            new() { Name = "Opening", StartPositionTicks = DatabaseTestHelpers.Ticks(100) },
            new() { Name = "Episode", StartPositionTicks = DatabaseTestHelpers.Ticks(130) },
        ];
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var seasonId = Guid.NewGuid();
        var a = StingEpisode(seasonId, "A", 1);
        var c = StingEpisode(seasonId, "C", 2);
        a.Chapters = chapters;
        c.Chapters = chapters;
        await database.ReplaceAutoSegmentsAsync(a.EpisodeId, AnalysisMode.Introduction, [new Segment(a.EpisodeId, new TimeRange(20, 50))], SegmentSource.Chromaprint, "old-hash");
        await database.DeleteSegmentAsync(a.EpisodeId, Assert.Single(await database.GetSegmentsAsync(a.EpisodeId)).Id);
        var ffmpeg = new StubFFmpegService { Fingerprints = (episode, _) => Fingerprint(episode, 120, 20, 50) };

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync([a, c], AnalysisMode.Introduction, AnalyzerAction.Default, true, CancellationToken.None);

        var introA = Assert.Single(await ActiveRowsAsync(database, a.EpisodeId, AnalysisMode.Introduction));
        Assert.Equal((SegmentSource.Chapter, 100d), (introA.Source, TickConversions.ToSeconds(introA.StartTicks)));
        Assert.Equal(SegmentSource.Chromaprint, Assert.Single(await ActiveRowsAsync(database, c.EpisodeId, AnalysisMode.Introduction)).Source);
    }

    /// <summary>
    /// Credits the user authored never enter the credits pass, so the Preview mode has to
    /// refresh the derived preview when the preview minimum changes: a stale one goes, an
    /// eligible one appears. The derived minimum is the preview minimum capped at
    /// <see cref="AnimePreviewDeriver.ShortestTailSeconds"/>, so the 4 s tail tests values under it.
    /// </summary>
    [Theory]
    [InlineData(3, 5, false)]
    [InlineData(5, 3, true)]
    public async Task PreviewMode_RefreshesDerivedPreviewOverUserProvidedCredits(int before, int after, bool expectPreview)
    {
        var config = new PluginConfiguration
        {
            AnimePreviewFromCreditsEnd = true,
            MinimumPreviewDuration = before,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeriesId = Guid.NewGuid(),
            SeasonNumber = 1,
            EpisodeNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Name = "Episode 1",
            Path = "/media/episode-1.mkv",
            Duration = 1320,
            CreditsFingerprintStart = 870,
            CreditsFingerprintEnd = 1320,
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.SeedUserSegmentAsync(episode.EpisodeId, AnalysisMode.Credits, TimeSpan.FromSeconds(900).Ticks, TimeSpan.FromSeconds(1316).Ticks);
        await AnimePreviewDeriver.DeriveAsync(database, [episode], before, CancellationToken.None);
        await database.MarkItemsAnalyzedAsync(AnalysisMode.Credits, [episode.EpisodeId], ConfigHasher.Analysis(config, AnalysisMode.Credits, AnalyzerAction.Default, false));
        await database.MarkItemsAnalyzedAsync(AnalysisMode.Preview, [episode.EpisodeId], ConfigHasher.Analysis(config, AnalysisMode.Preview, AnalyzerAction.Default, false));

        // A fresh scan classifies from stored state, not from the seeding run's in-memory state.
        config.MinimumPreviewDuration = after;
        episode.SetAnalyzed(AnalysisMode.Credits, EpisodeState.NotAnalyzed);
        episode.SetAnalyzed(AnalysisMode.Preview, EpisodeState.NotAnalyzed);
        var snapshot = await database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        new QueueVerifier(config, [AnalysisMode.Credits, AnalysisMode.Preview], snapshot, false, new SeasonHashInputs(string.Empty)).Classify(episode);
        Assert.Equal(EpisodeState.UserProvided, episode.GetAnalyzed(AnalysisMode.Credits));
        Assert.Equal(EpisodeState.NotAnalyzed, episode.GetAnalyzed(AnalysisMode.Preview));

        var task = CreateTask(new StubFFmpegService(), database);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Credits, AnalyzerAction.Default, false, CancellationToken.None);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var rows = await database.GetSegmentsAsync(episode.EpisodeId);
        Assert.Equal(SegmentSource.User, Assert.Single(rows, s => s.Type == AnalysisMode.Credits).Source);
        Assert.Equal(expectPreview, rows.Any(s => s.Type == AnalysisMode.Preview));
    }

    /// <summary>
    /// Gintama: a 10 s next-episode preview after the ending, under the 15 s preview minimum.
    /// The credits pass of a season that derives previews leaves such a tail out of the
    /// credits, so the derive takes it for the preview.
    /// </summary>
    [Fact]
    public async Task PreviewMode_DerivesATailShorterThanThePreviewMinimum()
    {
        var config = new PluginConfiguration
        {
            AnimePreviewFromCreditsEnd = true,
            MinimumPreviewDuration = 15,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
            EnableSubtitlePreviewDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeriesId = Guid.NewGuid(),
            SeasonNumber = 1,
            EpisodeNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Name = "Episode 1",
            Path = "/media/episode-1.mkv",
            Duration = 1320,
        };
        await database.ReplaceAutoSegmentsAsync(episode.EpisodeId, AnalysisMode.Credits, [new Segment(episode.EpisodeId, new TimeRange(1220, 1310))], SegmentSource.Chromaprint);

        await CreateTask(new StubFFmpegService(), database).AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId), segment => segment.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.CreditsDerived, preview.Source);
        Assert.Equal((1310d, 1320d), (TickConversions.ToSeconds(preview.StartTicks), TickConversions.ToSeconds(preview.EndTicks)));
    }

    [Fact]
    public async Task PreviewMode_DerivesFromFailedCreditsUnderTheRetainedCreditsHash()
    {
        var config = new PluginConfiguration
        {
            AnimePreviewFromCreditsEnd = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
            EnableSubtitlePreviewDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeriesId = Guid.NewGuid(),
            SeasonNumber = 1,
            EpisodeNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Name = "Episode 1",
            Path = "/media/episode-1.mkv",
            Duration = 1320,
        };
        const string PreviousCreditsHash = "previous-credits-config";
        const string CurrentCreditsHash = "current-credits-config";
        episode.SetAnalyzed(AnalysisMode.Credits, EpisodeState.AnalysisFailed);
        episode.SetAnalyzed(AnalysisMode.Preview, EpisodeState.NotAnalyzed);
        await database.ReplaceAutoSegmentsAsync(
            episode.EpisodeId,
            AnalysisMode.Credits,
            [new Segment(episode.EpisodeId, new TimeRange(900, 1000))],
            SegmentSource.BlackFrame,
            PreviousCreditsHash);

        await CreateTask(new StubFFmpegService(), database).AnalyzeItemsAsync(
            [episode],
            AnalysisMode.Preview,
            AnalyzerAction.Default,
            ffmpegValid: false,
            cancellationToken: CancellationToken.None,
            creditsConfigHashes: new Dictionary<Guid, string> { [episode.EpisodeId] = CurrentCreditsHash });

        var preview = Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId), segment => segment.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.CreditsDerived, preview.Source);
        Assert.Equal(PreviousCreditsHash, preview.ConfigHash);
    }

    [Fact]
    public async Task PreviewMode_SubtitlePreviewSupersedesBlackFrameDerivedPreview()
    {
        var config = new PluginConfiguration
        {
            AnimePreviewFromCreditsEnd = true,
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var episodeId = Guid.NewGuid();
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeriesId = Guid.NewGuid(),
            SeasonNumber = 1,
            EpisodeNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Name = "Episode 1",
            Path = "/media/episode-1.mkv",
            Duration = 180,
            AnalysisConfigHash = "subtitle-preview",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Credits,
            [new Segment(episodeId, new TimeRange(140, 160))],
            SegmentSource.BlackFrame,
            configHash: "black-frame-credits");
        await AnimePreviewDeriver.DeriveAsync(
            database,
            [episode],
            config.MinimumPreviewDuration,
            CancellationToken.None,
            settlePreviewState: false);

        var ffmpeg = new StubFFmpegService
        {
            Subtitles = _ => new([new SubtitleCue(100, 103, "Here's the preview")], Complete: true),
        };
        var task = CreateTask(ffmpeg, database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episodeId), segment => segment.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.Subtitle, preview.Source);
        Assert.Equal(100, TickConversions.ToSeconds(preview.StartTicks));
        Assert.Equal(180, TickConversions.ToSeconds(preview.EndTicks));
        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Preview));
    }

    [Theory]
    [InlineData(AnalysisMode.Recap)]
    [InlineData(AnalysisMode.Preview)]
    public async Task ChapterMatchTakesPrecedenceOverSubtitleMatch(AnalysisMode mode)
    {
        var isRecap = mode == AnalysisMode.Recap;
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = isRecap,
            EnableSubtitlePreviewDetection = !isRecap,
            MinimumRecapDuration = 5,
            MaximumRecapDuration = 120,
            MinimumPreviewDuration = 5,
            AnimePreviewFromCreditsEnd = !isRecap,
            EnableSponsorBlockChapterDetection = false,
        };
        ChapterInfo[] chapters = isRecap
            ? [
                new() { Name = "Recap", StartPositionTicks = DatabaseTestHelpers.Ticks(5) },
                new() { Name = "Opening", StartPositionTicks = DatabaseTestHelpers.Ticks(30) },
            ]
            : [new() { Name = "Preview", StartPositionTicks = DatabaseTestHelpers.Ticks(60) }];
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var episodeId = Guid.NewGuid();
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Category = isRecap ? QueuedMediaCategory.Episode : QueuedMediaCategory.AnimeEpisode,
            Duration = 180,
            Path = "/media/episode-1.mkv",
            Chapters = chapters,
        };
        var configHash = ConfigHasher.Analysis(config, mode, AnalyzerAction.Default, ffmpegValid: false);
        var subtitleStart = isRecap ? 6 : 100;
        var subtitleEnd = isRecap ? 30 : 180;
        var chapterStart = isRecap ? 5 : 60;
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        if (isRecap)
        {
            await database.SeedUserSegmentAsync(episodeId, AnalysisMode.Introduction, DatabaseTestHelpers.Ticks(30), DatabaseTestHelpers.Ticks(40));
        }

        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            mode,
            [new Segment(episodeId, new TimeRange(subtitleStart, subtitleEnd))],
            SegmentSource.Subtitle,
            configHash);
        if (!isRecap)
        {
            await database.ReplaceAutoSegmentsAsync(
                episodeId,
                AnalysisMode.Preview,
                [new Segment(episodeId, new TimeRange(140, 180))],
                SegmentSource.CreditsDerived,
                configHash: "credits-derived");
        }
        var subtitleWasExtracted = false;
        var ffmpeg = new StubFFmpegService
        {
            Subtitles = _ =>
            {
                subtitleWasExtracted = true;
                return new(
                    [new SubtitleCue(subtitleStart, subtitleStart + 3, isRecap ? "Previously on the show" : "Here's the preview")],
                    Complete: true);
            },
            KeyFrames = (_, _, _) => [],
        };
        var task = CreateTask(ffmpeg, database);

        await task.AnalyzeItemsAsync([episode], mode, AnalyzerAction.Default, false, CancellationToken.None);

        var segment = Assert.Single(await database.GetSegmentsAsync(episodeId), row => row.Type == mode);
        Assert.Equal(SegmentSource.Chapter, segment.Source);
        Assert.Equal(chapterStart, TickConversions.ToSeconds(segment.StartTicks));
        Assert.False(subtitleWasExtracted);
    }

    /// <summary>
    /// 12.0.5.0 could store a chapter preview and a credits-derived one for the same episode.
    /// A reopened Preview mode writes the chapter match again, which retires the derived row,
    /// so the episode serves one preview.
    /// </summary>
    [Fact]
    public async Task PreviewMode_ChapterMatchRetiresTheDerivedPreviewBesideIt()
    {
        var config = new PluginConfiguration { AnimePreviewFromCreditsEnd = true, EnableSponsorBlockChapterDetection = false };
        ChapterInfo[] chapters =
        [
            new() { Name = "Episode", StartPositionTicks = 0 },
            new() { Name = "Ending", StartPositionTicks = DatabaseTestHelpers.Ticks(100) },
            new() { Name = "Preview", StartPositionTicks = DatabaseTestHelpers.Ticks(150) },
        ];
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Duration = 180,
            Path = "/media/episode-1.mkv",
            Chapters = chapters,
        };
        using var segmentDb = new TempSegmentDb();
        var database = segmentDb.Database;
        await database.ReplaceAutoSegmentsAsync(episode.EpisodeId, AnalysisMode.Credits, [new Segment(episode.EpisodeId, new TimeRange(100, 140))], SegmentSource.Chapter, "credits");
        await database.ReplaceAutoSegmentsAsync(episode.EpisodeId, AnalysisMode.Preview, [new Segment(episode.EpisodeId, new TimeRange(150, 180))], SegmentSource.Chapter, "old-config");

        // The facade refuses to store both, so the derived row goes in directly.
        await using (var db = segmentDb.Context())
        {
            db.Segments.Add(new DbSegment(episode.EpisodeId, AnalysisMode.Preview, DatabaseTestHelpers.Ticks(140), DatabaseTestHelpers.Ticks(180), SegmentSource.CreditsDerived, "credits"));
            await db.SaveChangesAsync();
        }

        await CreateTask(new StubFFmpegService(), database).AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId), s => s.Type == AnalysisMode.Preview);
        Assert.Equal((SegmentSource.Chapter, 150d), (preview.Source, TickConversions.ToSeconds(preview.StartTicks)));
        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Preview));
    }

    [Fact]
    public async Task RejectedChapterPreview_LeavesCreditsFallbackAndAllowsSubtitleCandidate()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            MaximumPreviewDuration = 120,
            EnableSponsorBlockChapterDetection = false,
            SnapToKeyframe = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var episodeId = Guid.NewGuid();
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Preview,
            [new Segment(episodeId, new TimeRange(60, 90))],
            SegmentSource.Chapter);
        var blocker = Assert.Single(await database.GetSegmentsAsync(episodeId));
        await database.DeleteSegmentAsync(episodeId, blocker.Id);
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Preview,
            [new Segment(episodeId, new TimeRange(140, 180))],
            SegmentSource.CreditsDerived,
            configHash: "credits-derived");
        Assert.Equal(
            0,
            await database.ReplaceAutoSegmentsAsync(
                episodeId,
                AnalysisMode.Preview,
                [new Segment(episodeId, new TimeRange(60, 90))],
                SegmentSource.Chapter,
                "chapter-preview"));
        Assert.Equal(
            SegmentSource.CreditsDerived,
            Assert.Single(await database.GetSegmentsAsync(episodeId)).Source);
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Duration = 180,
            Path = "/media/episode-1.mkv",
            AnalysisConfigHash = "subtitle-preview",
            Chapters =
            [
                new ChapterInfo { Name = "Preview", StartPositionTicks = DatabaseTestHelpers.Ticks(60) },
                new ChapterInfo { Name = "Episode", StartPositionTicks = DatabaseTestHelpers.Ticks(90) },
            ],
        };
        var ffmpeg = new StubFFmpegService
        {
            Subtitles = _ => new([new SubtitleCue(100, 103, "Here's the preview")], Complete: true),
        };
        var task = CreateTask(ffmpeg, database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episodeId), segment => segment.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.Subtitle, preview.Source);
        Assert.Equal(100, TickConversions.ToSeconds(preview.StartTicks));
    }

    // A chapter preview found under another chapter pattern is stale. The current pattern
    // finds no chapter, so the subtitle match is the result, and the stale row must not
    // outrank it.
    [Fact]
    public async Task StaleChapterPreview_GivesWayToAMatchingSubtitleCue()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            MaximumPreviewDuration = 150,
            ChapterAnalyzerPreviewPattern = "^Next Episode$",
            EnableSponsorBlockChapterDetection = false,
            SnapToKeyframe = false,
        };
        ChapterInfo[] chapters =
        [
            new() { Name = "Episode", StartPositionTicks = 0 },
            new() { Name = "Preview", StartPositionTicks = DatabaseTestHelpers.Ticks(60) },
        ];
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), SeasonId = Guid.NewGuid(), SeasonNumber = 1, Duration = 180, Path = "/media/episode-1.mkv", Chapters = chapters };
        await database.ReplaceAutoSegmentsAsync(episode.EpisodeId, AnalysisMode.Preview, [new Segment(episode.EpisodeId, new TimeRange(60, 180))], SegmentSource.Chapter, "old-chapter-pattern-hash");
        var ffmpeg = new StubFFmpegService { Subtitles = _ => new([new SubtitleCue(100, 103, "Here's the preview")], Complete: true) };

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await ActiveRowsAsync(database, episode.EpisodeId, AnalysisMode.Preview));
        Assert.Equal((SegmentSource.Subtitle, 100d), (preview.Source, TickConversions.ToSeconds(preview.StartTicks)));
    }

    [Fact]
    public async Task SubtitleRecapRunsBeforeBlackFrameFallback()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = true,
            DetectRecapUsingBlackFrames = true,
            MinimumRecapDuration = 5,
            MaximumRecapDuration = 120,
            EnableSponsorBlockChapterDetection = false,
        };

        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var episodeId = Guid.NewGuid();
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.SeedUserSegmentAsync(
            episodeId,
            AnalysisMode.Introduction,
            DatabaseTestHelpers.Ticks(70),
            DatabaseTestHelpers.Ticks(90));
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Duration = 180,
            IntroFingerprintEnd = 120,
            Path = "/media/episode-1.mkv",
            AnalysisConfigHash = "subtitle-recap",

            // A chapter the recap pattern does not match ends the subtitle recap.
            Chapters = [new ChapterInfo { Name = "Chapter 2", StartPositionTicks = DatabaseTestHelpers.Ticks(40) }],
        };
        var ffmpeg = new StubFFmpegService
        {
            Subtitles = _ => new([new SubtitleCue(10, 13, "Previously on the show")], Complete: true),
        };
        var task = CreateTask(ffmpeg, database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Recap, AnalyzerAction.Default, false, CancellationToken.None);

        var recap = Assert.Single(await database.GetSegmentsAsync(episodeId), segment => segment.Type == AnalysisMode.Recap);
        Assert.Equal(SegmentSource.Subtitle, recap.Source);
        Assert.DoesNotContain(ffmpeg.Calls, call => call is RangeScan);
    }

    [Theory]
    [InlineData(SegmentSource.Chapter)]
    [InlineData(SegmentSource.Chromaprint)]
    public async Task PreviewMode_SubtitleExtractionFailurePreservesStaleFallback(SegmentSource source)
    {
        var config = new PluginConfiguration
        {
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var episodeId = Guid.NewGuid();
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Duration = 180,
            Path = "/media/episode-1.mkv",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Preview,
            [new Segment(episodeId, new TimeRange(100, 180))],
            source,
            configHash: "old-config");
        var task = CreateTask(new StubFFmpegService { Subtitles = _ => new([], Complete: false) }, database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episodeId));
        Assert.Equal(source, preview.Source);
        Assert.Equal("old-config", preview.ConfigHash);
        Assert.Equal(EpisodeState.AnalysisFailed, episode.GetAnalyzed(AnalysisMode.Preview));
    }

    [Fact]
    public async Task PreviewMode_SubtitleFailureStillDerivesCreditsFallbackAndRemainsRetryable()
    {
        var config = new PluginConfiguration
        {
            AnimePreviewFromCreditsEnd = true,
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var episodeId = Guid.NewGuid();
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Duration = 180,
            Path = "/media/episode-1.mkv",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Credits,
            [new Segment(episodeId, new TimeRange(80, 100))],
            SegmentSource.BlackFrame);
        var task = CreateTask(new StubFFmpegService { Subtitles = _ => new([], Complete: false) }, database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episodeId), segment => segment.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.CreditsDerived, preview.Source);
        Assert.Equal(100, TickConversions.ToSeconds(preview.StartTicks));
        Assert.Equal(180, TickConversions.ToSeconds(preview.EndTicks));
        Assert.Equal(EpisodeState.AnalysisFailed, episode.GetAnalyzed(AnalysisMode.Preview));
    }

    [Fact]
    public async Task PreviewMode_PartialSubtitleMatchRemainsTheOnlyPreviewAndRetryable()
    {
        var config = new PluginConfiguration
        {
            AnimePreviewFromCreditsEnd = true,
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var episodeId = Guid.NewGuid();
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Category = QueuedMediaCategory.AnimeEpisode,
            Duration = 180,
            Path = "/media/episode-1.mkv",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Credits,
            [new Segment(episodeId, new TimeRange(80, 100))],
            SegmentSource.BlackFrame);
        var task = CreateTask(
            new StubFFmpegService
            {
                Subtitles = _ => new([new SubtitleCue(110, 113, "Here's the preview")], Complete: false),
            },
            database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episodeId), segment => segment.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.Subtitle, preview.Source);
        Assert.Equal(110, TickConversions.ToSeconds(preview.StartTicks));
        Assert.Equal(180, TickConversions.ToSeconds(preview.EndTicks));
        Assert.Equal(EpisodeState.AnalysisFailed, episode.GetAnalyzed(AnalysisMode.Preview));
    }

    /// <summary>
    /// With no chapter or black run after the cue to end it, whether the intro came first or
    /// the episode has none, the match has no end. Every retry would find the same, so the
    /// prior subtitle recap stays as the fallback and the mode settles instead of reopening
    /// on every pass.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecapMode_SubtitleRecapWithoutAnEnd_KeepsTheStaleRecapAndSettles(bool introFirst)
    {
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = true,
            MinimumRecapDuration = 5,
            MaximumRecapDuration = 120,
            ChapterAnalyzerRecapPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, Array.Empty<ChapterInfo>());

        // The recap window spans the whole episode, as a season pass sets it for an episode
        // shorter than five minutes.
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Duration = 180,
            IntroFingerprintEnd = 180,
            Path = "/media/episode-1.mkv",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        if (introFirst)
        {
            await database.SeedUserSegmentAsync(episode.EpisodeId, AnalysisMode.Introduction, DatabaseTestHelpers.Ticks(20), DatabaseTestHelpers.Ticks(30));
        }

        await database.ReplaceAutoSegmentsAsync(
            episode.EpisodeId,
            AnalysisMode.Recap,
            [new Segment(episode.EpisodeId, new TimeRange(5, 15))],
            SegmentSource.Subtitle,
            configHash: "old-config");
        var ffmpeg = new StubFFmpegService
        {
            Subtitles = _ => new([new SubtitleCue(30, 33, "Previously on the story")], Complete: true),
            RangeBlackFrames = (_, _, _, _, _) => [],
        };

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync([episode], AnalysisMode.Recap, AnalyzerAction.Default, false, CancellationToken.None);

        var recap = Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId), segment => segment.Type == AnalysisMode.Recap);
        Assert.Equal((5d, 15d, "old-config"), (TickConversions.ToSeconds(recap.StartTicks), TickConversions.ToSeconds(recap.EndTicks), recap.ConfigHash));
        var snapshot = await database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        Assert.Equal(episode.AnalysisConfigHash, snapshot.AnalysisRecords[(episode.EpisodeId, AnalysisMode.Recap)].ConfigHash);
    }

    [Fact]
    public async Task RecapSubtitleFailure_DoesNotChangePreviewAnalysisState()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitleRecapDetection = true,
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerRecapPattern = string.Empty,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, Array.Empty<ChapterInfo>());
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = Guid.NewGuid(),
            SeasonNumber = 1,
            Duration = 180,
            Path = "/media/episode-1.mkv",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var previewTask = CreateTask(new StubFFmpegService { Subtitles = _ => new([new SubtitleCue(100, 103, "Here's the preview")], Complete: true) }, database);
        await previewTask.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var recapTask = CreateTask(new StubFFmpegService { Subtitles = _ => new([], Complete: false) }, database);
        await recapTask.AnalyzeItemsAsync([episode], AnalysisMode.Recap, AnalyzerAction.Default, false, CancellationToken.None);

        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Preview));
        Assert.Equal(EpisodeState.AnalysisFailed, episode.GetAnalyzed(AnalysisMode.Recap));
        Assert.Equal(SubtitleOutcome.Unresolved, episode.GetSubtitleOutcome(AnalysisMode.Recap));
        Assert.NotEqual(SubtitleOutcome.Unresolved, episode.GetSubtitleOutcome(AnalysisMode.Preview));
    }

    // The user deleted a chapter preview at 101-180 s. The subtitle match at 100-180 s
    // re-detects it within the tombstone's tolerance and is refused. The credits-derived
    // preview starts 11 s earlier, beyond the tolerance, so admission kept it; it stays,
    // and Preview settles with a record.
    [Fact]
    public async Task RejectedSubtitleMatch_PreservesRowsAndSettlesTheMode()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            ChapterAnalyzerPreviewPattern = string.Empty,
            EnableSponsorBlockChapterDetection = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, Array.Empty<ChapterInfo>());
        var episodeId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var episode = new QueuedEpisode
        {
            EpisodeId = episodeId,
            SeasonId = seasonId,
            SeasonNumber = 1,
            Duration = 180,
            Path = "/media/episode-1.mkv",
        };
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Preview,
            [new Segment(episodeId, new TimeRange(101, 180))],
            SegmentSource.Chapter);
        var blocker = Assert.Single(await database.GetSegmentsAsync(episodeId));
        await database.DeleteSegmentAsync(episodeId, blocker.Id);
        await database.ReplaceAutoSegmentsAsync(
            episodeId,
            AnalysisMode.Preview,
            [new Segment(episodeId, new TimeRange(90, 180))],
            SegmentSource.CreditsDerived,
            configHash: "credits");
        var task = CreateTask(new StubFFmpegService { Subtitles = _ => new([new SubtitleCue(100, 103, "Here's the preview")], Complete: true) }, database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        var preview = Assert.Single(await database.GetSegmentsAsync(episodeId));
        Assert.Equal(SegmentSource.CreditsDerived, preview.Source);
        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Preview));
        var snapshot = await database.GetSeasonQueueSnapshotAsync(seasonId, [episodeId]);
        Assert.Equal(episode.AnalysisConfigHash, snapshot.AnalysisRecords[(episodeId, AnalysisMode.Preview)].ConfigHash);
        var nextPass = new QueuedEpisode { EpisodeId = episodeId };
        new QueueVerifier(config, [AnalysisMode.Preview], snapshot, false, new SeasonHashInputs(string.Empty, PreviewFromCreditsEnd: false)).Classify(nextPass);
        Assert.Equal(EpisodeState.Analyzed, nextPass.GetAnalyzed(AnalysisMode.Preview));
    }

    // A rejected subtitle match settled an episode with a stale chapter preview standing. A
    // new episode reopens the season; the settled episode is not analyzed again, so the
    // cleanup after the chain must leave its row alone.
    [Fact]
    public async Task RejectedMatchSettledEarlier_KeepsItsRowsWhenTheSeasonReopens()
    {
        var config = new PluginConfiguration
        {
            EnableSubtitlePreviewDetection = true,
            MinimumPreviewDuration = 5,
            MaximumPreviewDuration = 150,
            ChapterAnalyzerPreviewPattern = "^Next Episode$",
            EnableSponsorBlockChapterDetection = false,
            SnapToKeyframe = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, Array.Empty<ChapterInfo>());
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        QueuedEpisode Episode(Guid id, int number) => new() { EpisodeId = id, SeasonId = seasonId, SeasonNumber = 1, EpisodeNumber = number, Duration = 180, Path = $"/media/episode-{number}.mkv" };
        await database.ReplaceAutoSegmentsAsync(episodeId, AnalysisMode.Preview, [new Segment(episodeId, new TimeRange(100, 180))], SegmentSource.Subtitle, "old-hash");
        await database.DeleteSegmentAsync(episodeId, Assert.Single(await database.GetSegmentsAsync(episodeId)).Id);
        await database.ReplaceAutoSegmentsAsync(episodeId, AnalysisMode.Preview, [new Segment(episodeId, new TimeRange(20, 60))], SegmentSource.Chapter, "old-hash");
        var task = CreateTask(new StubFFmpegService { Subtitles = _ => new([new SubtitleCue(100, 103, "Here's the preview")], Complete: true) }, database);
        await task.AnalyzeItemsAsync([Episode(episodeId, 1)], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);
        Assert.Single(await ActiveRowsAsync(database, episodeId, AnalysisMode.Preview));

        var settled = Episode(episodeId, 1);
        settled.SetAnalyzed(AnalysisMode.Preview, EpisodeState.Analyzed);
        await task.AnalyzeItemsAsync([settled, Episode(Guid.NewGuid(), 2)], AnalysisMode.Preview, AnalyzerAction.Default, false, CancellationToken.None);

        Assert.Single(await ActiveRowsAsync(database, episodeId, AnalysisMode.Preview));
    }

    // A chapter preview was found while subtitle Preview detection was on. Turning detection
    // off settles the episode without a rescan and keeps the preview under its old hash. A
    // new episode then reopens the season; the settled episode is not analyzed again, so the
    // cleanup before the chain must leave its preview alone.
    [Fact]
    public async Task SubtitleOnlyPassSettledEarlier_KeepsItsRowsWhenTheSeasonReopens()
    {
        var previousConfig = new PluginConfiguration { EnableSubtitlePreviewDetection = true };
        var config = new PluginConfiguration();
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, Array.Empty<ChapterInfo>());
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var previousHash = ConfigHasher.Analysis(previousConfig, AnalysisMode.Preview, AnalyzerAction.Default, ffmpegValid: true);
        await database.ReplaceAutoSegmentsAsync(episodeId, AnalysisMode.Preview, [new Segment(episodeId, new TimeRange(1740, 1790))], SegmentSource.Chapter, previousHash);
        await database.MarkItemsAnalyzedAsync(AnalysisMode.Preview, [episodeId], previousHash);
        var task = CreateTask(new StubFFmpegService(), database);

        // Classifies the season's episodes as a pass would, then runs Preview over them.
        async Task<QueuedEpisode[]> PassAsync(params Guid[] ids)
        {
            var verifier = new QueueVerifier(config, [AnalysisMode.Preview], await database.GetSeasonQueueSnapshotAsync(seasonId, ids), ffmpegValid: true, new SeasonHashInputs(string.Empty));
            QueuedEpisode[] episodes = [.. ids.Select((id, index) => new QueuedEpisode { EpisodeId = id, SeasonId = seasonId, SeasonNumber = 1, EpisodeNumber = index + 1, Duration = 1800, Path = $"/media/episode-{index + 1}.mkv" })];
            foreach (var episode in episodes)
            {
                verifier.Classify(episode);
            }

            await task.AnalyzeItemsAsync(episodes, AnalysisMode.Preview, AnalyzerAction.Default, true, CancellationToken.None);
            return episodes;
        }

        Assert.Equal(EpisodeState.Analyzed, (await PassAsync(episodeId))[0].GetAnalyzed(AnalysisMode.Preview));
        await PassAsync(episodeId, Guid.NewGuid());

        Assert.Single(await ActiveRowsAsync(database, episodeId, AnalysisMode.Preview));
    }

    /// <summary>
    /// The watcher queues changed items by their own id and the run analyzes the season
    /// holding each one. A scan hands over the ids of the episodes it erased.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnalyzeItemsAsync_ScopedToAnEpisodeIdOrASeasonId_AnalyzesThatSeason(bool byEpisodeId)
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = true,
            ScanCredits = false,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
        };
        using var pluginScope = EntrypointTestHelpers.CreatePluginScope(config);
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var seasonId = Guid.NewGuid();
            var episode = JellyfinItems.Episode(Guid.NewGuid(), Guid.NewGuid(), seasonId, path: mediaPath);
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(episode));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var database = DatabaseTestHelpers.CreateTempSegmentDatabase();

            // A season whose analyzer action is None runs no analyzer and records the
            // episode as analyzed, the only trace a run leaves without media to scan.
            await database.SetAnalyzerActionAsync(seasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [AnalysisMode.Introduction] = AnalyzerAction.None });
            var resolver = EntrypointTestHelpers.CreateSeasonResolver(libraryManager);
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                resolver,
                new StubFFmpegService { VersionCheck = () => false },
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                database);

            await analyzer.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [byEpisodeId ? episode.Id : seasonId]);

            var snapshot = await database.GetSeasonQueueSnapshotAsync(seasonId, [episode.Id]);
            Assert.Contains((episode.Id, AnalysisMode.Introduction), snapshot.AnalysisRecords.Keys);
        }
        finally
        {
            File.Delete(mediaPath);
        }
    }

    [Theory]
    [InlineData(AnalyzerAction.None)]
    [InlineData(AnalyzerAction.Default)]
    public async Task AnalyzeItemsAsync_RecordsTheEpisodesItOpened_UnderTheSeasonsRequest(AnalyzerAction action)
    {
        var config = new PluginConfiguration();
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var seasonId = Guid.NewGuid();
        QueuedEpisode Episode(int number, EpisodeState state)
        {
            var episode = new QueuedEpisode
            {
                EpisodeId = Guid.NewGuid(),
                SeasonId = seasonId,
                SeasonNumber = 1,
                EpisodeNumber = number,
                Name = $"Episode {number}",
                Duration = 1320,
                Chapters = [],
                RecheckRequest = "r0",
            };
            episode.SetAnalyzed(AnalysisMode.Commercial, state);
            return episode;
        }

        var opened = Episode(1, EpisodeState.NotAnalyzed);
        var noSegments = Episode(2, EpisodeState.NoSegments);
        var settled = Episode(3, EpisodeState.Analyzed);
        var userProvided = Episode(4, EpisodeState.UserProvided);
        await database.MarkItemsAnalyzedAsync(AnalysisMode.Commercial, [noSegments.EpisodeId, settled.EpisodeId], "old");
        await database.RequestAnalysisRecheckAsync();

        await CreateTask(new StubFFmpegService(), database).AnalyzeItemsAsync([opened, noSegments, settled, userProvided], AnalysisMode.Commercial, action, false, CancellationToken.None);

        var records = (await database.GetSeasonQueueSnapshotAsync(seasonId, [opened.EpisodeId, noSegments.EpisodeId, settled.EpisodeId, userProvided.EpisodeId])).AnalysisRecords;
        var expected = new RecordHashes(
            ConfigHasher.Analysis(config, AnalysisMode.Commercial, action, false),
            ConfigHasher.Keep(AnalysisMode.Commercial, action, false, new SeasonHashInputs("r0", PreviewFromCreditsEnd: false)));
        Assert.Equal(expected, Hashes(records[(opened.EpisodeId, AnalysisMode.Commercial)]));
        Assert.Equal(expected, Hashes(records[(noSegments.EpisodeId, AnalysisMode.Commercial)]));
        Assert.Equal("old", records[(settled.EpisodeId, AnalysisMode.Commercial)].ConfigHash);
        Assert.DoesNotContain((userProvided.EpisodeId, AnalysisMode.Commercial), records.Keys);

        static RecordHashes Hashes(AnalysisRecord record) => new(record.ConfigHash, record.KeepHash!);
    }

    [Fact]
    public async Task AnalyzeItemsAsync_SubtitleOnlyReopen_KeepsTheRecordOfASiblingNoAnalyzerReran()
    {
        var config = new PluginConfiguration();
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var seasonId = Guid.NewGuid();
        QueuedEpisode Episode(int number) => new()
        {
            EpisodeId = Guid.NewGuid(),
            SeasonId = seasonId,
            SeasonNumber = 1,
            EpisodeNumber = number,
            Name = $"Episode {number}",
            Duration = 1320,
            Chapters = [],
        };

        var subtitleOnly = Episode(1);
        var noSegments = Episode(2);
        await database.ReplaceAutoSegmentsAsync(
            subtitleOnly.EpisodeId,
            AnalysisMode.Recap,
            [new Segment(subtitleOnly.EpisodeId, new TimeRange(20, 40))],
            SegmentSource.Chapter,
            "old");
        subtitleOnly.MarkSubtitleOnlyReanalysis(AnalysisMode.Recap);
        noSegments.SetAnalyzed(AnalysisMode.Recap, EpisodeState.NoSegments);
        await database.MarkItemsAnalyzedAsync(AnalysisMode.Recap, [noSegments.EpisodeId], "old");
        var ffmpeg = new StubFFmpegService();

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync([subtitleOnly, noSegments], AnalysisMode.Recap, AnalyzerAction.Default, true, CancellationToken.None);

        var records = (await database.GetSeasonQueueSnapshotAsync(seasonId, [subtitleOnly.EpisodeId, noSegments.EpisodeId])).AnalysisRecords;
        Assert.Equal(0, ffmpeg.FingerprintCalls);
        Assert.Contains((subtitleOnly.EpisodeId, AnalysisMode.Recap), records.Keys);
        Assert.Equal("old", records[(noSegments.EpisodeId, AnalysisMode.Recap)].ConfigHash);
    }

    [Fact]
    public async Task SeasonPass_Recheck_ConfirmsACurrentRecordWithoutRewritingIt()
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = true,
            ScanCredits = false,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
            KeepExistingAnalysis = true,
        };
        using var pluginScope = EntrypointTestHelpers.CreatePluginScope(config);
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var seasonId = Guid.NewGuid();
            var episode = JellyfinItems.Episode(Guid.NewGuid(), Guid.NewGuid(), seasonId, path: mediaPath);
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(episode));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
            await database.SetAnalyzerActionAsync(seasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [AnalysisMode.Introduction] = AnalyzerAction.None });
            var configHash = ConfigHasher.Analysis(config, AnalysisMode.Introduction, AnalyzerAction.None, false);
            await database.MarkItemsAnalyzedAsync(AnalysisMode.Introduction, [(episode.Id, (long?)null)], new RecordHashes(configHash, "keep-before-the-request"));
            await database.RequestAnalysisRecheckAsync();
            var request = await database.GetAnalysisRecheckRequestAsync();
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                new StubFFmpegService { VersionCheck = () => false },
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                database);

            await analyzer.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [seasonId]);

            var record = (await database.GetSeasonQueueSnapshotAsync(seasonId, [episode.Id])).AnalysisRecords[(episode.Id, AnalysisMode.Introduction)];
            Assert.Equal(configHash, record.ConfigHash);
            Assert.Equal(ConfigHasher.Keep(AnalysisMode.Introduction, AnalyzerAction.None, false, new SeasonHashInputs(request, PreviewFromCreditsEnd: false)), record.KeepHash);
        }
        finally
        {
            File.Delete(mediaPath);
        }
    }

    // A record without a keep hash is kept as it stands with the option on, so a re-check made
    // before the first pass that keeps it would otherwise leave a stale result in place.
    [Fact]
    public async Task SeasonPass_RecheckBeforeTheFirstKeptPass_RerunsAStaleRecordWithoutKeepHash()
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = true,
            ScanCredits = false,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
            KeepExistingAnalysis = true,
        };
        using var pluginScope = EntrypointTestHelpers.CreatePluginScope(config);
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var seasonId = Guid.NewGuid();
            var episode = JellyfinItems.Episode(Guid.NewGuid(), Guid.NewGuid(), seasonId, path: mediaPath);
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(episode));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            using var segmentDb = new TempSegmentDb();
            var database = segmentDb.Database;
            await database.SetAnalyzerActionAsync(seasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [AnalysisMode.Introduction] = AnalyzerAction.None });

            // The constructor the legacy import and a segment restore write through leaves the keep hash null.
            await using (var context = segmentDb.Context())
            {
                context.AnalyzedItems.Add(new DbAnalyzedItem(episode.Id, AnalysisMode.Introduction, "cfg-from-an-older-release"));
                await context.SaveChangesAsync();
            }

            await database.RequestAnalysisRecheckAsync();
            var request = await database.GetAnalysisRecheckRequestAsync();
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                new StubFFmpegService { VersionCheck = () => false },
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                database);

            await analyzer.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [seasonId]);

            var record = (await database.GetSeasonQueueSnapshotAsync(seasonId, [episode.Id])).AnalysisRecords[(episode.Id, AnalysisMode.Introduction)];
            Assert.Equal(ConfigHasher.Analysis(config, AnalysisMode.Introduction, AnalyzerAction.None, false), record.ConfigHash);
            Assert.Equal(ConfigHasher.Keep(AnalysisMode.Introduction, AnalyzerAction.None, false, new SeasonHashInputs(request, PreviewFromCreditsEnd: false)), record.KeepHash);
        }
        finally
        {
            File.Delete(mediaPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeasonPass_UnsetPreviewChoice_FollowsTheOldSwitchUntilTheMigrationCompletes(bool migrated)
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = false,
            ScanCredits = false,
            ScanRecap = false,
            ScanPreview = true,
            ScanCommercial = false,
            AnimePreviewFromCreditsEnd = true,
        };
        using var pluginScope = EntrypointTestHelpers.CreatePluginScope(config);
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var seriesId = Guid.NewGuid();
            var seasonId = Guid.NewGuid();
            var series = JellyfinItems.Series(seriesId);
            series.Genres = ["Anime"];
            var episode = JellyfinItems.Episode(Guid.NewGuid(), seriesId, seasonId, path: mediaPath);
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(series, episode));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var database = DatabaseTestHelpers.CreateTempSegmentDatabase();

            await database.SetAnalyzerActionAsync(seasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [AnalysisMode.Preview] = AnalyzerAction.None });
            await database.ReplaceAutoSegmentsAsync(episode.Id, AnalysisMode.Preview, [new Segment(episode.Id, new TimeRange(200, 240))], SegmentSource.CreditsDerived);
            if (migrated)
            {
                await database.CompletePreviewSettingMigrationAsync([]);
            }

            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                new StubFFmpegService { VersionCheck = () => false },
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                database);

            await analyzer.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [seasonId]);

            Assert.Equal(!migrated, (await database.GetSegmentsAsync(episode.Id)).Any(segment => segment.Type == AnalysisMode.Preview));
        }
        finally
        {
            File.Delete(mediaPath);
        }
    }

    /// <summary>
    /// A season that throws is skipped, not the pass: the other seasons in scope are still
    /// analyzed and recorded, and the failed one is left unrecorded for the next pass.
    /// </summary>
    [Fact]
    public async Task AnalyzeItemsAsync_SkipsASeasonThatThrows_AndAnalyzesTheRest()
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = false,
            ScanCredits = true,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
            ProbeAudioDuration = true,
        };
        using var pluginScope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var brokenPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        var soundPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(brokenPath, string.Empty);
        await File.WriteAllTextAsync(soundPath, string.Empty);
        try
        {
            var broken = JellyfinItems.Movie(Guid.NewGuid(), name: "Broken", path: brokenPath);
            var sound = JellyfinItems.Movie(Guid.NewGuid(), name: "Sound", path: soundPath);
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], [broken, sound]);
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
            var ffmpeg = new StubFFmpegService
            {
                VersionCheck = () => false,
                AudioDuration = path => path == brokenPath ? throw new IOException("probe failed") : 1300,
                KeyframeScan = (_, _) => [],
                RangeBlackFrames = (_, _, _, _, _) => [],
                Silence = (_, _, _) => [],
            };
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                ffmpeg,
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                database);

            await analyzer.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None);

            var brokenSnapshot = await database.GetSeasonQueueSnapshotAsync(broken.Id, [broken.Id]);
            Assert.Empty(brokenSnapshot.AnalysisRecords);
            var soundSnapshot = await database.GetSeasonQueueSnapshotAsync(sound.Id, [sound.Id]);
            Assert.Contains((sound.Id, AnalysisMode.Credits), soundSnapshot.AnalysisRecords.Keys);
        }
        finally
        {
            File.Delete(brokenPath);
            File.Delete(soundPath);
        }
    }

    /// <summary>
    /// The credits window is set when the season enters the credits pass, for the settled
    /// sibling too since its cached fingerprints are keyed by the same window, and the
    /// audio duration is probed only when the setting is on.
    /// </summary>
    [Theory]
    [InlineData(true, 2, 1300)]
    [InlineData(false, 0, 1320)]
    public async Task CreditsMode_SetsTheCreditsWindowForEverySeasonEpisode(bool probeAudioDuration, int expectedProbes, int expectedEnd)
    {
        var config = new PluginConfiguration { ProbeAudioDuration = probeAudioDuration };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var (ffmpeg, task) = CreateCreditsRun(config);
        var settled = CreditsEpisode(episodeNumber: 1);
        settled.SetAnalyzed(AnalysisMode.Credits, EpisodeState.NoSegments);
        var pending = CreditsEpisode(episodeNumber: 2);

        await task.AnalyzeItemsAsync([settled, pending], AnalysisMode.Credits, AnalyzerAction.Default, ffmpegValid: false, CancellationToken.None);

        Assert.Equal(expectedProbes, ffmpeg.ProbeCalls);
        Assert.All(new[] { settled, pending }, episode =>
        {
            Assert.Equal(expectedEnd, episode.CreditsFingerprintEnd);
            Assert.Equal(expectedEnd - config.MaximumCreditsDuration, episode.CreditsFingerprintStart);
        });
    }

    [Fact]
    public async Task CreditsMode_DoesNotProbeASettledSeason()
    {
        var config = new PluginConfiguration { ProbeAudioDuration = true };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var (ffmpeg, task) = CreateCreditsRun(config);
        var settled = CreditsEpisode(episodeNumber: 1);
        settled.SetAnalyzed(AnalysisMode.Credits, EpisodeState.NoSegments);

        await task.AnalyzeItemsAsync([settled], AnalysisMode.Credits, AnalyzerAction.Default, ffmpegValid: false, CancellationToken.None);

        Assert.Equal(0, ffmpeg.ProbeCalls);
        Assert.Equal(0, settled.CreditsFingerprintEnd);
    }

    [Fact]
    public async Task CreditsMode_KeyframeFailurePreservesCreditsFromAnOlderConfigHash()
    {
        var config = new PluginConfiguration { ProbeAudioDuration = false };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var episodes = new[] { CreditsEpisode(1), CreditsEpisode(2) };
        const string PreviousHash = "previous-credits-config";
        await database.ReplaceAutoSegmentsAsync(
            episodes[0].EpisodeId,
            AnalysisMode.Credits,
            [new Segment(episodes[0].EpisodeId, new TimeRange(900, 1000))],
            SegmentSource.BlackFrame,
            PreviousHash);
        var previous = Assert.Single(await database.GetSegmentsAsync(episodes[0].EpisodeId));
        var ffmpeg = new StubFFmpegService
        {
            Fingerprints = (episode, _) => [.. Enumerable.Range(0, 400).Select(index => (uint)((episode.EpisodeNumber * 1000) + index))],
            KeyframeScan = (episode, _) => episode.EpisodeNumber == 1 ? throw new IOException("keyframe scan failed") : [],
            RangeBlackFrames = (_, _, _, _, _) => [],
        };

        await CreateTask(ffmpeg, database).AnalyzeItemsAsync(episodes, AnalysisMode.Credits, AnalyzerAction.Default, ffmpegValid: true, CancellationToken.None);

        var kept = Assert.Single(await database.GetSegmentsAsync(episodes[0].EpisodeId));
        Assert.Equal((previous.Id, PreviousHash, SegmentSource.BlackFrame), (kept.Id, kept.ConfigHash, kept.Source));
        Assert.Equal(EpisodeState.AnalysisFailed, episodes[0].GetAnalyzed(AnalysisMode.Credits));
    }

    [Fact]
    public async Task AnalyzeItemsSliceAsync_MakesForwardProgressWhenDemandIsAlreadyPending()
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = true,
            ScanCredits = false,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
            MaxParallelism = 1,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var seriesId = Guid.NewGuid();
            var season1Id = Guid.NewGuid();
            var season2Id = Guid.NewGuid();
            var items = JellyfinItems.WithParents(
                JellyfinItems.Episode(Guid.NewGuid(), seriesId, season1Id, path: mediaPath, seasonNumber: 1, episodeNumber: 1),
                JellyfinItems.Episode(Guid.NewGuid(), seriesId, season2Id, path: mediaPath, seasonNumber: 2, episodeNumber: 1));
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Shows")], items);
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var ffmpeg = new StubFFmpegService { VersionCheck = () => false };
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                ffmpeg,
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                DatabaseTestHelpers.CreateTempSegmentDatabase());
            var progress = new RecordingProgress();
            var session = new BaseItemAnalyzerTask.LibrarySliceSession(progress);

            // Even with constant demand, each slice runs at least one season.
            Assert.False(await analyzer.AnalyzeItemsSliceAsync(progress, CancellationToken.None, shouldYield: () => true, session: session));
            Assert.Single(session.AttemptedSeasons);
            Assert.DoesNotContain(100, progress.Values);

            // Slice 2 runs the final remaining season and completes.
            Assert.True(await analyzer.AnalyzeItemsSliceAsync(progress, CancellationToken.None, shouldYield: () => true, session: session));
            Assert.Equal(2, session.AttemptedSeasons.Count);
            Assert.Equal(100, progress.Values[^1]);
        }
        finally
        {
            File.Delete(mediaPath);
        }
    }

    [Fact]
    public async Task AnalyzeItemsSliceAsync_ReportsZeroInitially_AndSkipsUnresolvableOwnerOnResume()
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = true,
            ScanCredits = false,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
            MaxParallelism = 1,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var failingSeriesId = Guid.NewGuid();
            var series1Id = Guid.NewGuid();
            var series2Id = Guid.NewGuid();
            var items = JellyfinItems.WithParents(
                JellyfinItems.Episode(Guid.NewGuid(), failingSeriesId, Guid.NewGuid(), path: mediaPath, seasonNumber: 1, episodeNumber: 1),
                JellyfinItems.Episode(Guid.NewGuid(), series1Id, Guid.NewGuid(), path: mediaPath, seasonNumber: 1, episodeNumber: 1),
                JellyfinItems.Episode(Guid.NewGuid(), series2Id, Guid.NewGuid(), path: mediaPath, seasonNumber: 1, episodeNumber: 1));
            List<VirtualFolderInfo> folders = [JellyfinItems.Folder("Shows")];
            var inner = EntrypointTestHelpers.FakeLibraryManager.Create(folders, items);
            var failingQueries = 0;
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create(
                folders,
                query =>
                {
                    if (query?.AncestorIds is { Length: 1 } ids && ids[0] == failingSeriesId)
                    {
                        Interlocked.Increment(ref failingQueries);
                        throw new InvalidOperationException("broken series");
                    }

                    return [.. inner.GetItemList(query!, false)];
                },
                id => inner.GetItemById(id));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var ffmpeg = new StubFFmpegService { VersionCheck = () => false };
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                ffmpeg,
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                DatabaseTestHelpers.CreateTempSegmentDatabase());
            var progress = new RecordingProgress();
            var session = new BaseItemAnalyzerTask.LibrarySliceSession(progress);

            // Slice 1 starts at 0%, skips the broken series (marking it complete), runs one valid
            // season, then yields before the second valid season.
            Assert.False(await analyzer.AnalyzeItemsSliceAsync(progress, CancellationToken.None, shouldYield: () => true, session: session));
            Assert.Equal(0, progress.Values[0]);
            Assert.DoesNotContain(100, progress.Values);
            Assert.Contains(failingSeriesId, session.CompletedOwners.Keys);
            Assert.Equal(1, failingQueries);

            // Slice 2 skips the already-completed broken series without querying it again.
            Assert.True(await analyzer.AnalyzeItemsSliceAsync(progress, CancellationToken.None, shouldYield: () => false, session: session));
            Assert.Equal(1, failingQueries);
            Assert.Equal(100, progress.Values[^1]);
        }
        finally
        {
            File.Delete(mediaPath);
        }
    }

    [Fact]
    public async Task AnalyzeItemsSliceAsync_ResumedSlice_ReusesSessionModesFfmpegCheckAndOwners_AndPreservesFingerprintWarnings()
    {
        WarningManager.ResetFingerprintFailures();
        var mediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(mediaPath, string.Empty);
        try
        {
            var config = new PluginConfiguration
            {
                ScanIntroduction = true,
                ScanCredits = false,
                ScanRecap = false,
                ScanPreview = false,
                ScanCommercial = false,
                MaxParallelism = 1,
            };
            using var scope = EntrypointTestHelpers.CreatePluginScope(config, []);
            var series1Id = Guid.NewGuid();
            var season1Id = Guid.NewGuid();
            var episode1Id = Guid.NewGuid();
            var series2Id = Guid.NewGuid();
            var season2Id = Guid.NewGuid();
            var episode2Id = Guid.NewGuid();
            var items = JellyfinItems.WithParents(
                JellyfinItems.Episode(episode1Id, series1Id, season1Id, path: mediaPath, seasonNumber: 1, episodeNumber: 1),
                JellyfinItems.Episode(episode2Id, series2Id, season2Id, path: mediaPath, seasonNumber: 1, episodeNumber: 1));
            List<VirtualFolderInfo> folders = [JellyfinItems.Folder("Shows")];
            var inner = EntrypointTestHelpers.FakeLibraryManager.Create(folders, items);
            var enumerateReturnsEmpty = false;
            var libraryManager = EntrypointTestHelpers.FakeLibraryManager.Create(
                folders,
                query => enumerateReturnsEmpty && query?.ParentId != Guid.Empty && query?.AncestorIds is null or { Length: 0 }
                    ? []
                    : [.. inner.GetItemList(query!, false)],
                id => inner.GetItemById(id));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", libraryManager);
            var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
            var ffmpeg = new StubFFmpegService
            {
                VersionCheck = () => false,
                KeyframeScan = (_, _) => [],
                RangeBlackFrames = (_, _, _, _, _) => [],
                Silence = (_, _, _) => [],
            };
            var analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                EntrypointTestHelpers.CreateSeasonResolver(libraryManager),
                ffmpeg,
                DatabaseTestHelpers.CreateTempCacheService(),
                cacheDatabase: null!,
                database);
            var progress = new RecordingProgress();
            var session = new BaseItemAnalyzerTask.LibrarySliceSession(progress);

            Assert.False(await analyzer.AnalyzeItemsSliceAsync(progress, CancellationToken.None, shouldYield: () => true, session: session));
            Assert.Equal(1, ffmpeg.VersionCheckCalls);
            Assert.Contains(series1Id, session.CompletedOwners.Keys);
            Assert.Equal([0, 50], progress.Values);

            WarningManager.RecordFingerprintFailure("slice-1 failure");
            // Change scan modes and simulate a transient empty library enumeration before resuming.
            config.ScanCredits = true;
            enumerateReturnsEmpty = true;

            Assert.True(await analyzer.AnalyzeItemsSliceAsync(progress, CancellationToken.None, shouldYield: () => false, session: session));

            Assert.Equal(1, ffmpeg.VersionCheckCalls);
            var series2Snapshot = await database.GetSeasonQueueSnapshotAsync(season2Id, [episode2Id]);
            Assert.Contains((episode2Id, AnalysisMode.Introduction), series2Snapshot.AnalysisRecords.Keys);
            Assert.DoesNotContain((episode2Id, AnalysisMode.Credits), series2Snapshot.AnalysisRecords.Keys);
            Assert.Equal(["slice-1 failure"], WarningManager.GetFingerprintFailures().Failures);
            Assert.Equal([0, 50, 99, 100], progress.Values);
        }
        finally
        {
            WarningManager.ResetFingerprintFailures();
            File.Delete(mediaPath);
        }
    }

    private static readonly Guid CreditsSeasonId = Guid.NewGuid();

    private static QueuedEpisode CreditsEpisode(int episodeNumber) => new()
    {
        EpisodeId = Guid.NewGuid(),
        SeasonId = CreditsSeasonId,
        SeriesId = Guid.NewGuid(),
        SeasonNumber = 1,
        EpisodeNumber = episodeNumber,
        Name = $"Episode {episodeNumber}",
        Path = $"/media/episode-{episodeNumber}.mkv",
        Duration = 1320,
    };

    // A credits run without chromaprint whose scans find nothing, so only the window
    // and the probe are observable.
    private static (StubFFmpegService Ffmpeg, BaseItemAnalyzerTask Task) CreateCreditsRun(PluginConfiguration config)
    {
        var ffmpeg = new StubFFmpegService
        {
            VersionCheck = () => false,
            AudioDuration = _ => 1300,
            KeyframeScan = (_, _) => [],
            RangeBlackFrames = (_, _, _, _, _) => [],
            Silence = (_, _, _) => [],
        };
        return (ffmpeg, CreateTask(ffmpeg, DatabaseTestHelpers.CreateTempSegmentDatabase()));
    }

    // The task a pass builds, for per-mode analysis of verified episodes, which never
    // reaches the season resolver or the detection-cache database.
    private static BaseItemAnalyzerTask CreateTask(StubFFmpegService ffmpeg, IntroSkipperDatabase database) => new(
        NullLoggerFactory.Instance,
        seasonResolver: null!,
        ffmpeg,
        DatabaseTestHelpers.CreateTempCacheService(),
        cacheDatabase: null!,
        database);

    private static async Task<List<DbSegment>> ActiveRowsAsync(IntroSkipperDatabase database, Guid episodeId, AnalysisMode mode)
        => [.. (await database.GetSegmentsAsync(episodeId)).Where(segment => segment.Type == mode && segment.State == SegmentState.Active)];

    // Chromaprint preferred over the chapter analyzer, with exact fingerprint matching and no
    // boundary adjustment. Recaps come from a Chromaprint sting, with subtitle recap detection
    // on and no recap chapter pattern.
    private static PluginConfiguration StingConfig() => new()
    {
        PreferChromaprint = true,
        EnableSubtitleRecapDetection = true,
        ChapterAnalyzerRecapPattern = string.Empty,
        EnableSponsorBlockChapterDetection = false,
        DetectRecapUsingBlackFrames = false,
        MinimumRecapDuration = 5,
        MaximumRecapDuration = 120,
        AnchorRecapToColdOpen = true,
        MaximumFingerprintPointDifferences = 0,
        MaximumTimeSkip = 0.2,
        InvertedIndexShift = 0,
        AdjustIntroBasedOnChapters = false,
        AdjustIntroBasedOnSilence = false,
        SnapToKeyframe = false,
    };

    private static QueuedEpisode StingEpisode(Guid seasonId, string name, int number) => new()
    {
        EpisodeId = Guid.NewGuid(),
        SeasonId = seasonId,
        SeasonNumber = 1,
        EpisodeNumber = number,
        Name = name,
        Duration = 1800,
        IntroFingerprintEnd = 240,
        Path = $"/media/{name}.mkv",
    };

    // Two episodes of one season, each with a user intro at 100 s that bounds its recap.
    private static async Task<(QueuedEpisode A, QueuedEpisode C)> StingEpisodesAsync(IntroSkipperDatabase database)
    {
        var seasonId = Guid.NewGuid();
        var a = StingEpisode(seasonId, "A", 1);
        var c = StingEpisode(seasonId, "C", 2);
        foreach (var episode in new[] { a, c })
        {
            await database.SeedUserSegmentAsync(episode.EpisodeId, AnalysisMode.Introduction, DatabaseTestHelpers.Ticks(100), DatabaseTestHelpers.Ticks(130));
        }

        return (a, c);
    }

    // The episodes share a 5 s sting at 35 s, and Chromaprint builds their recap around it from
    // the fade at 28 s to the black run at 90 s (BlackFrameFixtures.RecapBlackFrames).
    private static StubFFmpegService StingFfmpeg(Func<QueuedEpisode, SubtitleScan> subtitles) => new()
    {
        Fingerprints = (episode, _) => Fingerprint(episode, 60, 35, 40),
        RangeBlackFrames = (_, _, _, _, _) => BlackFrameFixtures.RecapBlackFrames(),
        Subtitles = subtitles,
    };

    // Chromaprint points for the first `length` seconds of an episode. They are unique to the
    // episode except from `sharedStart` to `sharedEnd`, where every episode has the same points.
    private static uint[] Fingerprint(QueuedEpisode episode, double length, double sharedStart, double sharedEnd)
    {
        var points = Enumerable.Range(0, Position(length)).Select(i => (uint)((episode.EpisodeNumber << 16) + i)).ToArray();
        for (var i = Position(sharedStart); i < Position(sharedEnd); i++)
        {
            points[i] = 0x2000 + (uint)(i - Position(sharedStart));
        }

        return points;

        static int Position(double seconds) => (int)Math.Round(seconds / ChromaprintConstants.SampleDuration);
    }
}
