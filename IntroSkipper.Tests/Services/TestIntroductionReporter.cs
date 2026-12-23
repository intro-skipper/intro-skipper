// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Configuration;
using IntroSkipper.Controllers;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.ScheduledTasks;
using IntroSkipper.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// The report over a season of four-minute episodes on disk. Where a test says what a scan does,
/// it runs the real pass first, so the report is checked against the outcome it explains.
/// </summary>
public sealed class TestIntroductionReporter
{
    // One fingerprint sample is about 0.124 s: 80 are 9.8 s, 1200 are 148 s. The defaults are 15 and 120 s.
    [Theory]
    [InlineData(0, ReportReason.NoSharedAudio, null)]
    [InlineData(80, ReportReason.SharedAudioTooShort, 15.0)]
    [InlineData(1200, ReportReason.SharedAudioTooLong, 120.0)]
    public async Task AfterAScanFoundNothing_NamesTheRuleThatRefusedTheAudio(int sharedSamples, ReportReason expected, double? limit)
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples);
        await season.ScanAsync();
        Assert.Empty(await season.Database.GetSegmentsAsync(season.EpisodeIds[1]));

        var report = await season.ReportAsync(season.EpisodeIds[1]);

        Assert.Equal(ReportRecordState.Current, report.Record);
        Assert.Equal((1, 2, 2, 2), (report.SeasonNumber, report.EpisodeNumber, report.ComparedEpisodes, report.OtherEpisodes));
        ReportReason[] seasonCheck = expected == ReportReason.SharedAudioTooLong ? [] : [ReportReason.NoEpisodesMatch];
        Assert.Equal([ReportReason.NoChapters, expected, .. seasonCheck], report.Findings.Select(finding => finding.Reason));
        Assert.Equal(limit, report.Findings[1].Limit);
        if (sharedSamples > 0)
        {
            Assert.Equal(sharedSamples * ChromaprintConstants.SampleDuration, report.Findings[1].End!.Value - report.Findings[1].Start!.Value, 0.5);
        }
    }

    [Fact]
    public async Task DeletedIntroduction_IsReportedAsBlocked()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 250);
        await season.ScanAsync();
        var id = season.EpisodeIds[1];
        var intro = Assert.Single(await season.Database.GetSegmentsAsync(id));
        Assert.Equal([ReportReason.HasIntroduction], (await season.ReportAsync(id)).Findings.Select(finding => finding.Reason));

        await season.Database.DeleteSegmentAsync(id, intro.Id);
        await season.ScanAsync();
        Assert.Empty(await season.Database.GetSegmentsAsync(id));

        Assert.Equal(
            [ReportReason.NoChapters, ReportReason.SharedAudioMatched, ReportReason.BlockedByDeletedSegment],
            (await season.ReportAsync(id)).Findings.Select(finding => finding.Reason));
    }

    [Theory]
    [InlineData("Opening", 5, ReportReason.ChapterTooShort, 15.0)]
    [InlineData("Opening", 150, ReportReason.ChapterTooLong, 120.0)]
    [InlineData("Story", 60, ReportReason.NoChapterNameMatched, null)]
    public async Task ChapterThatAScanRefuses_IsReportedWithTheRule(string name, double length, ReportReason expected, double? limit)
    {
        using var season = new Season(new PluginConfiguration(), [Chapter("Start", 0), Chapter(name, 20), Chapter("Part", 20 + length)], sharedSamples: 0);
        await season.ScanAsync();
        Assert.Empty(await season.Database.GetSegmentsAsync(season.EpisodeIds[0]));

        var finding = (await season.ReportAsync(season.EpisodeIds[0])).Findings[0];

        Assert.Equal((expected, limit), (finding.Reason, finding.Limit));
        Assert.Equal(limit is null ? null : name, finding.ChapterName);
    }

    [Fact]
    public async Task SettingsChangedSinceTheScan_MarksTheRecordAndExplainsTheNewSettings()
    {
        var config = new PluginConfiguration();
        using var season = new Season(config, [], sharedSamples: 80);
        await season.ScanAsync();

        config.MinimumIntroDuration = 5;
        var report = await season.ReportAsync(season.EpisodeIds[0]);

        Assert.Equal(ReportRecordState.OtherSettings, report.Record);
        Assert.Equal(ReportReason.SharedAudioMatched, report.Findings[^1].Reason);
    }

    // The stub throws when a fingerprint is extracted, so this also proves the report never does.
    [Theory]
    [InlineData(true, ReportReason.FingerprintMissing)]
    [InlineData(false, ReportReason.OtherFingerprintsMissing)]
    public async Task WithoutSavedFingerprints_SaysWhoseIsMissing(bool ownMissing, ReportReason expected)
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 250);
        var id = season.EpisodeIds[0];

        var report = await season.ReportAsync(id, isCached: candidate => candidate == id != ownMissing);

        Assert.Equal(ReportRecordState.None, report.Record);
        Assert.Equal(0, report.ComparedEpisodes);
        Assert.Equal(expected, report.Findings[^1].Reason);
    }

    [Fact]
    public async Task EpisodeUnlikeItsSeason_IsToldApartFromASeasonWithoutMatches()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 250, firstSharing: 2);
        await season.ScanAsync();
        Assert.Empty(await season.Database.GetSegmentsAsync(season.EpisodeIds[0]));
        Assert.Single(await season.Database.GetSegmentsAsync(season.EpisodeIds[1]));

        Assert.Equal(
            [ReportReason.NoChapters, ReportReason.NoSharedAudio, ReportReason.OtherEpisodesMatch],
            (await season.ReportAsync(season.EpisodeIds[0])).Findings.Select(finding => finding.Reason));
    }

    // 13 other episodes make 78 pairs.
    [Fact]
    public async Task SeasonCheck_StopsAtThePairLimit()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 0, episodeCount: 14);

        var finding = (await season.ReportAsync(season.EpisodeIds[0])).Findings[^1];

        Assert.Equal(new ReportFinding(ReportReason.NoEpisodesMatch, ComparedPairs: IntroductionReporter.MaximumSeasonPairs), finding);
    }

    [Fact]
    public async Task OnlyEpisodeOfASeason_HasNothingToCompareWith()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 250, episodeCount: 1);
        await season.ScanAsync();
        Assert.Empty(await season.Database.GetSegmentsAsync(season.EpisodeIds[0]));

        var report = await season.ReportAsync(season.EpisodeIds[0]);

        Assert.Equal(0, report.OtherEpisodes);
        Assert.Equal([ReportReason.NoChapters, ReportReason.NoOtherEpisodes], report.Findings.Select(finding => finding.Reason));
    }

    // A pass drops the missing files, so their saved fingerprints must not count either.
    [Fact]
    public async Task EpisodesMissingOnDisk_AreNotComparedWith()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 250);
        File.Delete(season.PathOf(1));
        File.Delete(season.PathOf(2));
        await season.ScanAsync();
        Assert.Empty(await season.Database.GetSegmentsAsync(season.EpisodeIds[0]));

        Assert.Equal(ReportReason.NoOtherEpisodes, (await season.ReportAsync(season.EpisodeIds[0])).Findings[^1].Reason);
    }

    [Fact]
    public async Task FingerprintLookups_StopAtTheLimit()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 0, episodeCount: IntroductionReporter.MaximumLookups + 5);
        var id = season.EpisodeIds[0];
        var lookups = 0;

        await season.ReportAsync(id, isCached: candidate =>
        {
            lookups += candidate == id ? 0 : 1;
            return candidate == id;
        });

        Assert.Equal(IntroductionReporter.MaximumLookups, lookups);
    }

    // SponsorBlock labels are on by default and must not hide the broken pattern.
    [Fact]
    public async Task UnusablePattern_IsReportedInsteadOfTheChapterNames()
    {
        using var season = new Season(new PluginConfiguration { ChapterAnalyzerIntroductionPattern = "(" }, [Chapter("Opening", 20), Chapter("Story", 60)], sharedSamples: 0);

        Assert.Equal(ReportReason.ChapterMatchingOff, (await season.ReportAsync(season.EpisodeIds[0])).Findings[0].Reason);
    }

    [Theory]
    [InlineData(true, ReportReason.MissingEpisode)]
    [InlineData(false, ReportReason.LibraryDisabled)]
    public async Task ItemsNoPassResolves_GetAReason(bool isVirtual, ReportReason expected)
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 0, pluginDisabled: !isVirtual);
        Plugin.Instance!.GetItem(season.EpisodeIds[0])!.IsVirtualItem = isVirtual;

        Assert.Equal([new ReportFinding(expected)], (await season.ReportAsync(season.EpisodeIds[0])).Findings);
    }

    [Fact]
    public async Task ObstaclesOutsideTheContent_EndTheReport()
    {
        var config = new PluginConfiguration { ScanIntroduction = false };
        using var season = new Season(config, [], sharedSamples: 250);
        var id = season.EpisodeIds[0];
        Assert.Equal([new ReportFinding(ReportReason.ScanDisabled)], (await season.ReportAsync(id)).Findings);

        config.ScanIntroduction = true;
        await season.Database.SetAnalyzerActionAsync(season.SeasonId, new Dictionary<AnalysisMode, AnalyzerAction> { [AnalysisMode.Introduction] = AnalyzerAction.None });
        Assert.Equal([new ReportFinding(ReportReason.SeasonActionNone)], (await season.ReportAsync(id)).Findings);

        File.Delete(season.PathOf(0));
        Assert.Equal([new ReportFinding(ReportReason.FileMissing)], (await season.ReportAsync(id)).Findings);
    }

    [Fact]
    public async Task Endpoint_AnswersNotFound_ForASeasonOrAnUnknownId()
    {
        using var season = new Season(new PluginConfiguration(), [], sharedSamples: 0);
        var controller = new AnalysisReportController(season.Reporter(_ => true));

        Assert.IsType<NotFoundResult>((await controller.GetAnalysisReport(season.SeasonId)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetAnalysisReport(Guid.NewGuid())).Result);
        Assert.Equal(season.EpisodeIds[0], (await controller.GetAnalysisReport(season.EpisodeIds[0])).Value?.ItemId);
    }

    private static ChapterInfo Chapter(string name, double start)
        => new() { Name = name, StartPositionTicks = DatabaseTestHelpers.Ticks(start) };

    /// <summary>
    /// Episodes, three by default, whose fingerprints are unrelated apart from the shared samples, which sit
    /// about 50 s in, on a different alignment per episode.
    /// </summary>
    private sealed class Season : IDisposable
    {
        private const int WindowSamples = 1900;

        private readonly TempSegmentDb _db = new();
        private readonly TempDirectory _media = new();
        private readonly EntrypointTestHelpers.PluginInstanceScope _scope;
        private readonly ILibraryManager _library;
        private readonly Dictionary<Guid, uint[]> _fingerprints = [];

        public Season(PluginConfiguration config, ChapterInfo[] chapters, int sharedSamples, int episodeCount = 3, int firstSharing = 1, bool pluginDisabled = false)
        {
            config.ScanCredits = config.ScanRecap = config.ScanPreview = config.ScanCommercial = false;
            _scope = EntrypointTestHelpers.CreatePluginScope(config, chapters);
            var seriesId = Guid.NewGuid();
            var shared = Points(seed: 99, sharedSamples);
            var episodes = Enumerable.Range(1, episodeCount).Select(number =>
            {
                File.WriteAllText(PathOf(number - 1), string.Empty);
                var points = Points(number, WindowSamples);
                if (number >= firstSharing)
                {
                    shared.CopyTo(points, 400 + number);
                }

                var episode = JellyfinItems.Episode(Guid.NewGuid(), seriesId, SeasonId, name: $"Episode {number}", path: PathOf(number - 1), episodeNumber: number);
                _fingerprints[episode.Id] = points;
                return episode;
            }).ToArray();
            EpisodeIds = [.. episodes.Select(episode => episode.Id)];
            _library = EntrypointTestHelpers.FakeLibraryManager.Create([JellyfinItems.Folder("Media")], JellyfinItems.WithParents(episodes), new LibraryOptions
            {
                DisabledMediaSegmentProviders = pluginDisabled ? [Plugin.Instance!.Name] : [],
            });
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", _library);
        }

        public Guid SeasonId { get; } = Guid.NewGuid();

        public Guid[] EpisodeIds { get; }

        public IntroSkipperDatabase Database => _db.Database;

        public string PathOf(int index) => _media.Join($"episode-{index}.mkv");

        public Task ScanAsync() => new BaseItemAnalyzerTask(
            NullLoggerFactory.Instance,
            EntrypointTestHelpers.CreateSeasonResolver(_library),
            new StubFFmpegService
            {
                VersionCheck = () => true,
                Fingerprints = (episode, _) => _fingerprints[episode.EpisodeId],
                Silence = (_, _, _) => [],
                KeyFrames = (_, _, _) => [],
            },
            DatabaseTestHelpers.CreateTempCacheService(),
            cacheDatabase: null!,
            Database).AnalyzeItemsAsync(new Progress<double>(), CancellationToken.None, [SeasonId]);

        public IntroductionReporter Reporter(Func<Guid, bool> isCached) => new(
            NullLoggerFactory.Instance,
            EntrypointTestHelpers.CreateSeasonResolver(_library),
            new StubFFmpegService
            {
                VersionCheck = () => true,
                CachedFingerprints = episode => isCached(episode.EpisodeId) ? _fingerprints[episode.EpisodeId] : null,
            },
            DatabaseTestHelpers.CreateTempCacheService(),
            Database);

        public async Task<IntroductionReport> ReportAsync(Guid itemId, Func<Guid, bool>? isCached = null)
        {
            var report = await Reporter(isCached ?? (_ => true)).BuildAsync(itemId, CancellationToken.None);
            Assert.NotNull(report);
            return report;
        }

        public void Dispose()
        {
            _scope.Dispose();
            _media.Dispose();
            _db.Dispose();
        }

        // Random points differ in about 16 of 32 bits, far over the similarity limit.
        private static uint[] Points(int seed, int count)
        {
#pragma warning disable CA5394 // Reproducible test data.
            var random = new Random(seed);
            return [.. Enumerable.Range(0, count).Select(_ => (uint)random.NextInt64(uint.MaxValue))];
#pragma warning restore CA5394
        }
    }
}
