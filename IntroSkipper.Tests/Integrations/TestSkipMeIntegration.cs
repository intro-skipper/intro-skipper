// SPDX-FileCopyrightText: 2026 Intro Skipper contributors
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.Helper;
using IntroSkipper.Integrations;
using IntroSkipper.Manager;
using IntroSkipper.ScheduledTasks;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class TestSkipMeIntegration
{
    [Theory]
    [InlineData(AnalysisMode.Introduction, MediaSegmentType.Intro)]
    [InlineData(AnalysisMode.Credits, MediaSegmentType.Outro)]
    [InlineData(AnalysisMode.Recap, MediaSegmentType.Recap)]
    [InlineData(AnalysisMode.Preview, MediaSegmentType.Preview)]
    [InlineData(AnalysisMode.Commercial, MediaSegmentType.Commercial)]
    public async Task AuthoritativeMatches_BypassLocalAnalyzersAndBoundaryAdjustments(AnalysisMode mode, MediaSegmentType type)
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration
        {
            IntroStartOffset = 4,
            IntroEndOffset = -4,
            AdjustIntroBasedOnSilence = true,
            SnapToKeyframe = true,
        });
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, type, 12.345, 30.678)]);
        var ffmpeg = new StubFFmpegService();
        await db.Database.SetAnalyzerActionAsync(episode.SeasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [mode] = AnalyzerAction.Chromaprint });

        await Task(db.Database, ffmpeg).AnalyzeItemsAsync([episode], mode, AnalyzerAction.Chromaprint, true, CancellationToken.None);

        var row = Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        Assert.Equal(SegmentSource.SkipMe, row.Source);
        Assert.Equal(TimeSpan.FromSeconds(12.345).Ticks, row.StartTicks);
        Assert.Equal(TimeSpan.FromSeconds(30.678).Ticks, row.EndTicks);
        Assert.Empty(ffmpeg.Calls);
        Assert.Equal(0, ffmpeg.FingerprintCalls + ffmpeg.KeyframeScanCalls + ffmpeg.ProbeCalls);
        episode.SetAnalyzed(mode, EpisodeState.NotAnalyzed);
        var snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        new QueueVerifier(Plugin.Instance!.Configuration, [mode], snapshot, true, new SeasonHashInputs(string.Empty)).Classify(episode);
        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(mode));
    }

    [Fact]
    public async Task MissingMode_FallsBackToChapters_WhileOtherModesStayAuthoritative()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(ChapterConfig(), Chapters());
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Outro, 900, 950)]);

        await Task(db.Database).AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);

        var row = Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        Assert.Equal(SegmentSource.Chapter, row.Source);
        Assert.Equal(TimeSpan.FromSeconds(20).Ticks, row.StartTicks);
        Assert.Equal(TimeSpan.FromSeconds(80).Ticks, row.EndTicks);
    }

    [Fact]
    public async Task ManualSegments_AreNotReplacedBySkipMe()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var manual = Episode();
        var pending = Episode();
        foreach (var episode in new[] { manual, pending })
        {
            episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 20, 80)]);
        }

        await db.Database.SeedUserSegmentAsync(manual.EpisodeId, AnalysisMode.Introduction, TimeSpan.FromSeconds(5).Ticks, TimeSpan.FromSeconds(15).Ticks);
        manual.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.UserProvided);

        await Task(db.Database).AnalyzeItemsAsync([manual, pending], AnalysisMode.Introduction, AnalyzerAction.Default, true, CancellationToken.None);

        var row = Assert.Single(await db.Database.GetSegmentsAsync(manual.EpisodeId));
        Assert.Equal(SegmentSource.User, row.Source);
        Assert.Equal(TimeSpan.FromSeconds(5).Ticks, row.StartTicks);
        Assert.Equal(SegmentSource.SkipMe, Assert.Single(await db.Database.GetSegmentsAsync(pending.EpisodeId)).Source);
    }

    [Fact]
    public async Task DisabledMode_DoesNotImportSkipMe()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 20, 80)]);

        await Task(db.Database).AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.None, true, CancellationToken.None);

        Assert.Empty(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        var snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        Assert.Equal(ConfigHasher.Analysis(Plugin.Instance!.Configuration, AnalysisMode.Introduction, AnalyzerAction.None, true), snapshot.AnalysisRecords[(episode.EpisodeId, AnalysisMode.Introduction)].ConfigHash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedOrRemovedMatches_ReopenOnlyAffectedModes_AndReplaceStaleResults(bool keepExisting)
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(ChapterConfig(), Chapters());
        using var db = new TempSegmentDb();
        var episode = Episode();
        var config = Plugin.Instance!.Configuration;
        config.KeepExistingAnalysis = keepExisting;
        var task = Task(db.Database);
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 10, 60)]);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);
        await db.Database.MarkItemsAnalyzedAsync(AnalysisMode.Recap, [episode.EpisodeId], ConfigHasher.Analysis(config, AnalysisMode.Recap, AnalyzerAction.Default, false));

        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 15, 65)]);
        episode.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.NotAnalyzed);
        var snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        new QueueVerifier(config, [AnalysisMode.Introduction, AnalysisMode.Recap], snapshot, false, new SeasonHashInputs(string.Empty)).Classify(episode);
        Assert.Equal(EpisodeState.NotAnalyzed, episode.GetAnalyzed(AnalysisMode.Introduction));
        Assert.Equal(EpisodeState.NoSegments, episode.GetAnalyzed(AnalysisMode.Recap));

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(15).Ticks, Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId)).StartTicks);

        episode.SkipMe = null;
        episode.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.NotAnalyzed);
        snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        new QueueVerifier(config, [AnalysisMode.Introduction], snapshot, false, new SeasonHashInputs(string.Empty)).Classify(episode);
        Assert.Equal(EpisodeState.NotAnalyzed, episode.GetAnalyzed(AnalysisMode.Introduction));
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);
        Assert.Equal(SegmentSource.Chapter, Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId)).Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewMatch_ReopensNegativeCache(bool keepExisting)
    {
        using var db = new TempSegmentDb();
        var config = new PluginConfiguration { KeepExistingAnalysis = keepExisting };
        var episode = Episode();
        await db.Database.MarkItemsAnalyzedAsync(AnalysisMode.Introduction, [episode.EpisodeId], ConfigHasher.Analysis(config, AnalysisMode.Introduction, AnalyzerAction.Default, false));
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 20, 80)]);

        var snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        new QueueVerifier(config, [AnalysisMode.Introduction], snapshot, false, new SeasonHashInputs(string.Empty)).Classify(episode);

        Assert.Equal(EpisodeState.NotAnalyzed, episode.GetAnalyzed(AnalysisMode.Introduction));
    }

    [Fact]
    public async Task SuppressedMatch_DoesNotFallBackToLocalDetection()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(ChapterConfig(), Chapters());
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 10, 15)]);
        await db.Database.ReplaceSkipMeSegmentsAsync(episode.EpisodeId, AnalysisMode.Introduction, episode.SkipMe.GetSegments(AnalysisMode.Introduction));
        var row = Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        await db.Database.DeleteSegmentAsync(episode.EpisodeId, row.Id);

        await Task(db.Database).AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, true, CancellationToken.None);

        Assert.Empty(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        Assert.Equal(SegmentState.Suppressed, Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId, includeSuppressed: true)).State);
        Assert.Equal(EpisodeState.NoSegments, episode.GetAnalyzed(AnalysisMode.Introduction));
    }

    [Fact]
    public async Task MixedSeason_DoesNotFingerprintAuthoritativeNeighbors()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(ChapterConfig(), Chapters());
        using var db = new TempSegmentDb();
        var authoritative = Episode();
        var local = Episode();
        local.SeasonId = authoritative.SeasonId;
        authoritative.SkipMe = new SkipMeSnapshot(authoritative.EpisodeId, authoritative.Duration, [Dto(authoritative, MediaSegmentType.Intro, 10, 60)]);
        var ffmpeg = new StubFFmpegService();

        await Task(db.Database, ffmpeg).AnalyzeItemsAsync([authoritative, local], AnalysisMode.Introduction, AnalyzerAction.Chromaprint, true, CancellationToken.None);

        Assert.Equal(0, ffmpeg.FingerprintCalls);
        Assert.Equal(SegmentSource.SkipMe, Assert.Single(await db.Database.GetSegmentsAsync(authoritative.EpisodeId)).Source);
        Assert.Equal(SegmentSource.Chapter, Assert.Single(await db.Database.GetSegmentsAsync(local.EpisodeId)).Source);
    }

    [Fact]
    public async Task QueueVerification_SnapshotsSource_AndDoesNotTurnLookupFailuresIntoNoMatches()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var path = Path.GetTempFileName();
        try
        {
            var queued = Episode();
            var item = JellyfinItems.Episode(queued.EpisodeId, Guid.NewGuid(), queued.SeasonId, path: path);
            var library = EntrypointTestHelpers.CreateLibraryManager(item);
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", library);
            var source = new Source { Segments = [Dto(queued, MediaSegmentType.Intro, 10, 60)] };
            var services = new ServiceCollection();
            SkipMeIntegration.RegisterV1(services, _ => source);
            using var provider = services.BuildServiceProvider();
            var queueManager = new BaseItemAnalyzerTask(NullLoggerFactory.Instance, EntrypointTestHelpers.CreateSeasonResolver(library), new StubFFmpegService(), null!, null!, db.Database, provider.GetRequiredService<SkipMeIntegration>());

            Assert.Single(await queueManager.VerifyQueueAsync([queued], [AnalysisMode.Introduction], false));
            Assert.Equal(1, source.ReadCalls);
            source.Segments = [];
            await Task(db.Database).AnalyzeItemsAsync([queued], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);
            var row = Assert.Single(await db.Database.GetSegmentsAsync(queued.EpisodeId));
            Assert.Equal(SegmentSource.SkipMe, row.Source);
            Assert.Equal(1, source.ReadCalls);
            var record = (await db.Database.GetSeasonQueueSnapshotAsync(queued.SeasonId, [queued.EpisodeId])).AnalysisRecords[(queued.EpisodeId, AnalysisMode.Introduction)];

            source.Failure = new IOException("Source temporarily unavailable");
            Assert.Empty(await queueManager.VerifyQueueAsync([queued], [AnalysisMode.Introduction], false));
            Assert.Equal(row.Id, Assert.Single(await db.Database.GetSegmentsAsync(queued.EpisodeId)).Id);
            Assert.Equal(record, (await db.Database.GetSeasonQueueSnapshotAsync(queued.SeasonId, [queued.EpisodeId])).AnalysisRecords[(queued.EpisodeId, AnalysisMode.Introduction)]);

            source.Failure = null;
            source.Segments = [Dto(queued, MediaSegmentType.Intro, 15, 65)];
            queued.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.NotAnalyzed);
            Assert.Single(await queueManager.VerifyQueueAsync([queued], [AnalysisMode.Introduction], false));
            await Task(db.Database).AnalyzeItemsAsync([queued], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);
            Assert.Equal(TimeSpan.FromSeconds(15).Ticks, Assert.Single(await db.Database.GetSegmentsAsync(queued.EpisodeId)).StartTicks);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AuthoritativePreview_ReplacesDerivedPreview_AndIsNotExpandedByCredits()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration { AnimePreviewFromCreditsEnd = true });
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.Category = QueuedMediaCategory.AnimeEpisode;
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration,
            [Dto(episode, MediaSegmentType.Outro, 850, 900), Dto(episode, MediaSegmentType.Preview, 920, 960)]);
        await db.Database.ReplaceAutoSegmentsAsync(episode.EpisodeId, AnalysisMode.Preview, [new Segment(episode.EpisodeId, new TimeRange(900, 1000))], SegmentSource.CreditsDerived);
        var task = Task(db.Database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, true, CancellationToken.None);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Credits, AnalyzerAction.Default, true, CancellationToken.None);

        var preview = Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId), row => row.Type == AnalysisMode.Preview);
        Assert.Equal(SegmentSource.SkipMe, preview.Source);
        Assert.Equal(TimeSpan.FromSeconds(920).Ticks, preview.StartTicks);
        Assert.Equal(TimeSpan.FromSeconds(960).Ticks, preview.EndTicks);
    }

    [Fact]
    public void Snapshot_RejectsInvalidRanges_AndHashesCanonicalTicks()
    {
        var episode = Episode();
        var first = Dto(episode, MediaSegmentType.Commercial, 10, 20);
        var second = Dto(episode, MediaSegmentType.Commercial, 30, 40);
        var snapshot = new SkipMeSnapshot(episode.EpisodeId, episode.Duration,
        [
            second, first, first,
            Dto(episode, MediaSegmentType.Intro, -1, 20),
            Dto(episode, MediaSegmentType.Outro, 20, 20),
            Dto(episode, MediaSegmentType.Preview, 30, 20),
            Dto(episode, MediaSegmentType.Recap, 10, 1001),
            Dto(Episode(), MediaSegmentType.Intro, 10, 20),
            Dto(episode, (MediaSegmentType)999, 10, 20),
        ]);
        var reordered = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [first, second]);

        Assert.Equal(2, snapshot.GetSegments(AnalysisMode.Commercial).Count);
        foreach (var mode in Enum.GetValues<AnalysisMode>())
        {
            Assert.Equal(mode == AnalysisMode.Commercial, snapshot.HasSegments(mode));
            Assert.Equal(ConfigHasher.WithSkipMe("base", mode, AnalyzerAction.Default, reordered), ConfigHasher.WithSkipMe("base", mode, AnalyzerAction.Default, snapshot));
        }
    }

    [Fact]
    public async Task Registration_ResolvesSourceLazily_WithoutRegisteringAJellyfinProvider()
    {
        var services = new ServiceCollection();
        var calls = 0;
        var source = new Source();
        SkipMeIntegration.RegisterV1(services, _ => { calls++; return source; });
        Assert.Equal(0, calls);
        using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetServices<IMediaSegmentProvider>());
        var integration = provider.GetRequiredService<SkipMeIntegration>();
        Assert.Equal(1, calls);
        var item = JellyfinItems.Episode(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        source.Segments = [new MediaSegmentDto { ItemId = item.Id, Type = MediaSegmentType.Intro, StartTicks = 10, EndTicks = 20 }];

        var snapshot = await integration.ReadAsync(item, 1000, CancellationToken.None);
        Assert.True(snapshot.HasSegments(AnalysisMode.Introduction));
        Assert.Equal(item.Id, source.LastRequest?.ItemId);
        Assert.Empty(source.LastRequest!.ExistingSegments);
        source.Supported = false;
        Assert.False((await integration.ReadAsync(item, 1000, CancellationToken.None)).HasSegments(AnalysisMode.Introduction));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => integration.ReadAsync(item, 1000, cancellation.Token));
    }

    [Fact]
    public async Task AuthoritativeRecord_SurvivesUnavailableChromaprintWithoutLosingItsInputHash()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration { KeepExistingAnalysis = true });
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, MediaSegmentType.Intro, 10, 60)]);
        await Task(db.Database).AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, true, CancellationToken.None);
        episode.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.NotAnalyzed);
        var snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);

        var verifier = new QueueVerifier(Plugin.Instance!.Configuration, [AnalysisMode.Introduction], snapshot, false, new SeasonHashInputs(string.Empty, PreviewFromCreditsEnd: false));
        verifier.Classify(episode);

        Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Introduction));
        Assert.Empty(verifier.KeepConfirmations);
    }

    [Fact]
    public async Task AuthoritativeRanges_PreserveEveryTickAndStableIds()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.Duration = 1_000_000_000;
        var ranges = new[]
        {
            new MediaSegmentDto { ItemId = episode.EpisodeId, Type = MediaSegmentType.Commercial, StartTicks = 9_007_199_254_740_993, EndTicks = 9_007_199_254_740_997 },
            new MediaSegmentDto { ItemId = episode.EpisodeId, Type = MediaSegmentType.Commercial, StartTicks = 123_456_789, EndTicks = 234_567_891 },
        };
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, ranges);
        var task = Task(db.Database);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Commercial, AnalyzerAction.Default, false, CancellationToken.None);
        var rows = await db.Database.GetSegmentsAsync(episode.EpisodeId);
        Assert.Equal(ranges.OrderBy(range => range.StartTicks).Select(range => (range.StartTicks, range.EndTicks)),
            rows.OrderBy(row => row.StartTicks).Select(row => (row.StartTicks, row.EndTicks)));

        episode.SetAnalyzed(AnalysisMode.Commercial, EpisodeState.NotAnalyzed);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Commercial, AnalyzerAction.Default, false, CancellationToken.None);
        Assert.Equal(rows.Select(row => row.Id).Order(), (await db.Database.GetSegmentsAsync(episode.EpisodeId)).Select(row => row.Id).Order());
    }

    [Theory]
    [InlineData(AnalysisMode.Introduction, MediaSegmentType.Intro)]
    [InlineData(AnalysisMode.Credits, MediaSegmentType.Outro)]
    [InlineData(AnalysisMode.Recap, MediaSegmentType.Recap)]
    [InlineData(AnalysisMode.Preview, MediaSegmentType.Preview)]
    [InlineData(AnalysisMode.Commercial, MediaSegmentType.Commercial)]
    public async Task ChangedSnapshot_PreservesIdsForUnchangedRanges(AnalysisMode mode, MediaSegmentType type)
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var episode = Episode();
        var unchanged = Dto(episode, type, 10, 30);
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [unchanged, Dto(episode, type, 60, 90)]);
        var task = Task(db.Database);
        await task.AnalyzeItemsAsync([episode], mode, AnalyzerAction.Default, false, CancellationToken.None);
        var original = await db.Database.GetSegmentsAsync(episode.EpisodeId);
        var retained = Assert.Single(original, row => row.StartTicks == unchanged.StartTicks);
        var replaced = Assert.Single(original, row => row.Id != retained.Id);

        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration,
            [unchanged, Dto(episode, type, 60, 100), Dto(episode, type, 120, 150)]);
        episode.SetAnalyzed(mode, EpisodeState.NotAnalyzed);
        var snapshot = await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId]);
        new QueueVerifier(Plugin.Instance!.Configuration, [mode], snapshot, false, new SeasonHashInputs(string.Empty)).Classify(episode);
        Assert.Equal(EpisodeState.NotAnalyzed, episode.GetAnalyzed(mode));
        await task.AnalyzeItemsAsync([episode], mode, AnalyzerAction.Default, false, CancellationToken.None);

        var current = await db.Database.GetSegmentsAsync(episode.EpisodeId);
        Assert.Equal(3, current.Count);
        Assert.Equal(retained.Id, Assert.Single(current, row => row.StartTicks == unchanged.StartTicks).Id);
        Assert.DoesNotContain(current, row => row.Id == replaced.Id);
        Assert.Equal(episode.SkipMe.GetSegments(mode), current.OrderBy(row => row.StartTicks).Select(row => (row.StartTicks, row.EndTicks)));
        Assert.All(current, row =>
        {
            Assert.Equal(SegmentSource.SkipMe, row.Source);
            Assert.Equal(episode.AnalysisConfigHash, row.ConfigHash);
            Assert.NotEqual(retained.ConfigHash, row.ConfigHash);
        });
    }

    [Fact]
    public async Task SuppressedChangedSnapshot_StillCleansStaleRangesAndSettlesEmpty()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var episode = Episode();
        var suppressed = Dto(episode, MediaSegmentType.Intro, 100, 160);
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration,
            [Dto(episode, MediaSegmentType.Intro, 10, 60), suppressed]);
        var task = Task(db.Database);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);
        var row = Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId), segment => segment.StartTicks == suppressed.StartTicks);
        await db.Database.DeleteSegmentAsync(episode.EpisodeId, row.Id);

        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [suppressed]);
        episode.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.NotAnalyzed);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Introduction, AnalyzerAction.Default, false, CancellationToken.None);

        Assert.Empty(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        Assert.Equal(EpisodeState.NoSegments, episode.GetAnalyzed(AnalysisMode.Introduction));
        Assert.Equal(SegmentState.Suppressed, Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId, includeSuppressed: true)).State);
    }

    [Theory]
    [InlineData(AnalysisMode.Recap, MediaSegmentType.Recap, SegmentSource.Chapter)]
    [InlineData(AnalysisMode.Recap, MediaSegmentType.Recap, SegmentSource.Subtitle)]
    [InlineData(AnalysisMode.Preview, MediaSegmentType.Preview, SegmentSource.Chapter)]
    [InlineData(AnalysisMode.Preview, MediaSegmentType.Preview, SegmentSource.Subtitle)]
    public async Task AuthoritativeMatches_OutrankChapterAndSubtitleRows(AnalysisMode mode, MediaSegmentType type, SegmentSource previous)
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration());
        using var db = new TempSegmentDb();
        var episode = Episode();
        await db.Database.ReplaceAutoSegmentsAsync(episode.EpisodeId, mode, [new Segment(episode.EpisodeId, new TimeRange(5, 15))], previous);
        episode.MarkSubtitleOnlyReanalysis(mode);
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration, [Dto(episode, type, 30, 60)]);

        await Task(db.Database).AnalyzeItemsAsync([episode], mode, AnalyzerAction.Default, true, CancellationToken.None);

        var row = Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId));
        Assert.Equal(SegmentSource.SkipMe, row.Source);
        Assert.Equal(TimeSpan.FromSeconds(30).Ticks, row.StartTicks);
    }

    [Fact]
    public async Task SuppressedAuthoritativePreview_DoesNotDeriveFromCredits()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration { AnimePreviewFromCreditsEnd = true });
        using var db = new TempSegmentDb();
        var episode = Episode();
        episode.Category = QueuedMediaCategory.AnimeEpisode;
        episode.SkipMe = new SkipMeSnapshot(episode.EpisodeId, episode.Duration,
            [Dto(episode, MediaSegmentType.Outro, 850, 900), Dto(episode, MediaSegmentType.Preview, 920, 960)]);
        await db.Database.ReplaceSkipMeSegmentsAsync(episode.EpisodeId, AnalysisMode.Preview, episode.SkipMe.GetSegments(AnalysisMode.Preview));
        await db.Database.DeleteSegmentAsync(episode.EpisodeId, Assert.Single(await db.Database.GetSegmentsAsync(episode.EpisodeId)).Id);
        var task = Task(db.Database);

        await task.AnalyzeItemsAsync([episode], AnalysisMode.Credits, AnalyzerAction.Default, true, CancellationToken.None);
        await task.AnalyzeItemsAsync([episode], AnalysisMode.Preview, AnalyzerAction.Default, true, CancellationToken.None);

        Assert.DoesNotContain(await db.Database.GetSegmentsAsync(episode.EpisodeId), row => row.Type == AnalysisMode.Preview);
        Assert.Equal(EpisodeState.NoSegments, episode.GetAnalyzed(AnalysisMode.Preview));
    }

    [Fact]
    public async Task SeasonPass_ReadsOneSnapshot_AndSkipsEveryLocalProbeForMatchedModes()
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration
        {
            ScanCommercial = true,
            UseEmbeddedChaptersForAnalysis = true,
        });
        using var db = new TempSegmentDb();
        using var directory = new TempDirectory();
        var path = directory.Join("episode.mkv");
        await File.WriteAllTextAsync(path, string.Empty);
        var episode = Episode();
        var item = JellyfinItems.Episode(episode.EpisodeId, Guid.NewGuid(), episode.SeasonId, path: path);
        var library = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(item));
        EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", library);
        var source = new Source
        {
            Segments =
            [
                Dto(episode, MediaSegmentType.Intro, 12, 30),
                Dto(episode, MediaSegmentType.Outro, 180, 200),
                Dto(episode, MediaSegmentType.Recap, 3, 8),
                Dto(episode, MediaSegmentType.Preview, 210, 230),
                Dto(episode, MediaSegmentType.Commercial, 100, 120),
            ],
        };
        var services = new ServiceCollection();
        SkipMeIntegration.RegisterV1(services, _ => source);
        using var provider = services.BuildServiceProvider();
        var ffmpeg = new StubFFmpegService { VersionCheck = () => false };
        var task = new BaseItemAnalyzerTask(NullLoggerFactory.Instance, EntrypointTestHelpers.CreateSeasonResolver(library), ffmpeg, null!, null!, db.Database, provider.GetRequiredService<SkipMeIntegration>());

        await task.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [episode.SeasonId]);

        Assert.Equal(1, source.ReadCalls);
        Assert.Equal(5, (await db.Database.GetSegmentsAsync(episode.EpisodeId)).Count);
        Assert.Equal(0, ffmpeg.FingerprintCalls + ffmpeg.KeyframeScanCalls + ffmpeg.ProbeCalls);
        Assert.Empty(ffmpeg.Calls);
        var records = (await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId])).AnalysisRecords;
        Assert.Equal(5, records.Count);
        await task.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [episode.SeasonId]);
        Assert.Equal(2, source.ReadCalls);
        Assert.Equal(records.OrderBy(entry => entry.Key), (await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId])).AnalysisRecords.OrderBy(entry => entry.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeasonPass_UnreadableLocalChapters_DoNotBlockAuthoritativeCredits(bool introMatch)
    {
        using var scope = EntrypointTestHelpers.CreatePluginScope(new PluginConfiguration
        {
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
            UseEmbeddedChaptersForAnalysis = true,
        });
        using var db = new TempSegmentDb();
        using var directory = new TempDirectory();
        var path = directory.Join("episode.mkv");
        await File.WriteAllTextAsync(path, string.Empty);
        var episode = Episode();
        var item = JellyfinItems.Episode(episode.EpisodeId, Guid.NewGuid(), episode.SeasonId, path: path);
        var library = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(item));
        EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", library);
        var source = new Source
        {
            Segments = introMatch
                ? [Dto(episode, MediaSegmentType.Outro, 180, 200), Dto(episode, MediaSegmentType.Intro, 10, 40)]
                : [Dto(episode, MediaSegmentType.Outro, 180, 200)],
        };
        var services = new ServiceCollection();
        SkipMeIntegration.RegisterV1(services, _ => source);
        using var provider = services.BuildServiceProvider();
        var chapterReads = 0;
        var ffmpeg = new StubFFmpegService { VersionCheck = () => false, EmbeddedChapters = _ => { chapterReads++; return null; } };
        var task = new BaseItemAnalyzerTask(NullLoggerFactory.Instance, EntrypointTestHelpers.CreateSeasonResolver(library), ffmpeg, null!, null!, db.Database, provider.GetRequiredService<SkipMeIntegration>());

        await task.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [episode.SeasonId]);

        var rows = await db.Database.GetSegmentsAsync(episode.EpisodeId);
        Assert.Equal(SegmentSource.SkipMe, Assert.Single(rows, row => row.Type == AnalysisMode.Credits).Source);
        var records = (await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId])).AnalysisRecords;
        Assert.True(records.ContainsKey((episode.EpisodeId, AnalysisMode.Credits)));
        Assert.Equal(introMatch, records.ContainsKey((episode.EpisodeId, AnalysisMode.Introduction)));
        Assert.Equal(introMatch ? 0 : 1, chapterReads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SeasonPass_DisabledAndNoneModes_DoNotImportMatches(bool scan, bool none)
    {
        var config = new PluginConfiguration
        {
            ScanIntroduction = scan,
            ScanCredits = !scan,
            ScanRecap = false,
            ScanPreview = false,
            ScanCommercial = false,
        };
        using var scope = EntrypointTestHelpers.CreatePluginScope(config);
        using var db = new TempSegmentDb();
        using var directory = new TempDirectory();
        var path = directory.Join("episode.mkv");
        await File.WriteAllTextAsync(path, string.Empty);
        var episode = Episode();
        var item = JellyfinItems.Episode(episode.EpisodeId, Guid.NewGuid(), episode.SeasonId, path: path);
        var library = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(item));
        EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", library);
        if (none)
        {
            await db.Database.SetAnalyzerActionAsync(episode.SeasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [AnalysisMode.Introduction] = AnalyzerAction.None });
        }

        var source = new Source { Segments = [Dto(episode, MediaSegmentType.Intro, 10, 60), Dto(episode, MediaSegmentType.Outro, 180, 200)] };
        var services = new ServiceCollection();
        SkipMeIntegration.RegisterV1(services, _ => source);
        using var provider = services.BuildServiceProvider();
        var task = new BaseItemAnalyzerTask(NullLoggerFactory.Instance, EntrypointTestHelpers.CreateSeasonResolver(library), new StubFFmpegService { VersionCheck = () => false }, null!, null!, db.Database, provider.GetRequiredService<SkipMeIntegration>());

        await task.AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [episode.SeasonId]);

        Assert.DoesNotContain(await db.Database.GetSegmentsAsync(episode.EpisodeId), row => row.Type == AnalysisMode.Introduction);
        var records = (await db.Database.GetSeasonQueueSnapshotAsync(episode.SeasonId, [episode.EpisodeId])).AnalysisRecords;
        Assert.Equal(scan, records.ContainsKey((episode.EpisodeId, AnalysisMode.Introduction)));
        if (scan)
        {
            Assert.Equal(ConfigHasher.Analysis(config, AnalysisMode.Introduction, AnalyzerAction.None, false), records[(episode.EpisodeId, AnalysisMode.Introduction)].ConfigHash);
        }
    }

    private static QueuedEpisode Episode() => new()
    {
        EpisodeId = Guid.NewGuid(),
        SeasonId = Guid.NewGuid(),
        Duration = 1000,
        SeasonNumber = 1,
        Category = QueuedMediaCategory.Episode,
        CreditsFingerprintStart = 550,
        CreditsFingerprintEnd = 1000,
        Chapters = Chapters(),
    };

    private static MediaSegmentDto Dto(QueuedEpisode episode, MediaSegmentType type, double start, double end)
        => new() { ItemId = episode.EpisodeId, Type = type, StartTicks = TimeSpan.FromSeconds(start).Ticks, EndTicks = TimeSpan.FromSeconds(end).Ticks };

    private static BaseItemAnalyzerTask Task(IntroSkipperDatabase database, StubFFmpegService? ffmpeg = null)
        => new(NullLoggerFactory.Instance, null!, ffmpeg ?? new StubFFmpegService(), DatabaseTestHelpers.CreateTempCacheService(), null!, database);

    private static PluginConfiguration ChapterConfig() => new()
    {
        ChapterAnalyzerIntroductionPattern = "Intro",
        AdjustIntroBasedOnChapters = false,
        AdjustIntroBasedOnSilence = false,
        SnapToKeyframe = false,
        IntroStartOffset = 0,
        IntroEndOffset = 0,
    };

    private static ChapterInfo[] Chapters() =>
    [
        new() { Name = "Opening", StartPositionTicks = 0 },
        new() { Name = "Intro", StartPositionTicks = TimeSpan.FromSeconds(20).Ticks },
        new() { Name = "Main", StartPositionTicks = TimeSpan.FromSeconds(80).Ticks },
    ];

    private sealed class Source : IMediaSegmentProvider
    {
        public string Name => "SkipMe.db";

        public bool Supported { get; set; } = true;

        public IReadOnlyList<MediaSegmentDto> Segments { get; set; } = [];

        public Exception? Failure { get; set; }

        public int ReadCalls { get; private set; }

        public MediaSegmentGenerationRequest? LastRequest { get; private set; }

        public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(Supported);

        public Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
        {
            ReadCalls++;
            LastRequest = request;
            return Failure is null ? System.Threading.Tasks.Task.FromResult(Segments) : System.Threading.Tasks.Task.FromException<IReadOnlyList<MediaSegmentDto>>(Failure);
        }

        public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;
    }
}
