// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Analyzers;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.Db;
using IntroSkipper.FFmpeg;
using IntroSkipper.Helper;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class TestCacheOperations
{
    private const string MostChannelsStreamCacheVariant = "policy=most-channels";

    private static readonly string ZeroStartFingerprintVariant = ConfigHasher.FingerprintCacheVariant(MostChannelsStreamCacheVariant, startsAtZero: true);

    [Fact]
    public void KeyframeCache_RejectsUnversionedAndPreviousRowsOnlyForKeyframes()
    {
        using var scope = new CachingPluginScope();
        var itemId = Guid.NewGuid();
        var oldHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"cache|v2|{CacheEntryType.Keyframe}")), 0, 8);
        var data = DetectionCacheService.CompressBrotli(new double[] { 10 });
        scope.CacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 30, data, string.Empty);
        Assert.False(scope.CacheService.TryRead(itemId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 30, scope.Config, out double[] _));

        scope.CacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 30, data, oldHash);
        Assert.False(scope.CacheService.TryRead(itemId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 30, scope.Config, out double[] _));

        scope.CacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Silence, 0, 30, DetectionCacheService.CompressBrotli(new TimeRange[] { new(1, 2) }), string.Empty);
        Assert.True(scope.CacheService.TryRead(itemId, AnalysisMode.Introduction, CacheEntryType.Silence, 0, 30, scope.Config, out TimeRange[] _));
    }

    [Theory]
    [InlineData(AnalysisMode.Introduction)]
    [InlineData(AnalysisMode.Credits)]
    public async Task DeleteByMode_DeletesOnlyThatModesEntries(AnalysisMode mode)
    {
        var itemId = Guid.NewGuid();
        using var scope = new CachingPluginScope();
        var entries = new (AnalysisMode Mode, CacheEntryType Type, double Start, double End)[]
        {
            (AnalysisMode.Credits, CacheEntryType.Chromaprint, 0, 0),
            (AnalysisMode.Credits, CacheEntryType.BlackFrame, 100.5, 0),
            (AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 0),
            (AnalysisMode.Introduction, CacheEntryType.Silence, 0, 30),
            (AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 30),
            (AnalysisMode.Introduction, CacheEntryType.BlackFrame, 0, 30),
        };
        foreach (var (entryMode, type, start, end) in entries)
        {
            scope.SeedRow(itemId, entryMode, type, EntrypointTestHelpers.EmptyJsonArray, start, end);
        }

        var deleted = await scope.CacheDatabase.DeleteByModeAsync(mode);

        Assert.Equal(entries.Count(e => e.Mode == mode), deleted);
        using var db = DatabaseTestHelpers.CreateCacheContext(scope.CacheDbPath);
        Assert.False(db.DetectionCache.Any(e => e.ItemId == itemId && e.Mode == mode));
        Assert.Equal(entries.Count(e => e.Mode != mode), db.DetectionCache.Count(e => e.ItemId == itemId));
    }

    /// <summary>
    /// Regression test: a cached empty array ("[]") must be treated as a valid cache hit.
    /// Before the fix, cache reads returned false for empty arrays, causing unnecessary re-analysis.
    /// </summary>
    [Fact]
    public async Task EmptyArrayCacheEntry_TreatedAsCacheHit()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
        };
        var range = new TimeRange(0, 30);
        using var scope = new CachingPluginScope();

        // The cache row must be Brotli-compressed because DetectionCacheService.TryRead decompresses DB payloads.
        scope.SeedRow(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Silence, DetectionCacheService.CompressBrotli(Array.Empty<TimeRange>()), range.Start, range.End);

        // If the empty-array bug were present this would throw FingerprintException (file not found).
        var result = await scope.CreateFFmpegService().DetectSilenceAsync(episode, range, AnalysisMode.Introduction, scope.Config);

        Assert.Empty(result);
    }

    [Fact]
    public async Task DetectKeyFramesAsync_ReconstructsCoarseTimeBaseWithoutRescanning()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(
            "[showinfo@TOKEN @ 0x1] config in time_base: 1001/24000, frame_rate: 24000/1001\n[showinfo@TOKEN @ 0x1] n: 0 pts: 0 pts_time:0 fmt:yuv420p\n",
            [],
            exactShowinfoToken: true);
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = "/missing.mkv" };
        var logger = new ScanLogger();

        var frames = await scope.CreateFFmpegService(logger).DetectKeyFramesAsync(
            episode, new(600, 607), AnalysisMode.Introduction, scope.Config);

        Assert.True(frames.SequenceEqual([600.0160834]), string.Join(Environment.NewLine, logger.Processes));
        var scans = logger.Processes.Where(process => process.Contains("-skip_frame", StringComparison.Ordinal)).ToArray();
        Assert.Single(scans);
        Assert.Contains("-ss 600", scans[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DetectKeyFramesAsync_MissingTimeBaseDoesNotCacheAnEmptyResult()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(
            "[showinfo@TOKEN @ 0x1] n: 0 pts: 1000 pts_time:1 fmt:yuv420p\n",
            [],
            exactShowinfoToken: true);
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = "/missing.mkv" };

        await Assert.ThrowsAsync<InvalidDataException>(() => scope.CreateFFmpegService().DetectKeyFramesAsync(
            episode, new(0, 6), AnalysisMode.Introduction, scope.Config));

        Assert.Null(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 6));
    }

    [Fact]
    public async Task DetectKeyFramesAsync_FormatsTinyToLimitWithoutExponent()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], exitCode: 0);
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = "/missing.mkv" };
        var logger = new ScanLogger();

        await scope.CreateFFmpegService(logger).DetectKeyFramesAsync(
            episode, new(5, 5.00005), AnalysisMode.Introduction, scope.Config);

        var scan = Assert.Single(logger.Processes, process => process.Contains("-skip_frame", StringComparison.Ordinal));
        Assert.Contains("-to 0.00005", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("E-", scan, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The cache reads and writes a row under the configuration the caller passes, not the live
    /// one, so a settings save during a pass never files a scan under settings it did not use.
    /// </summary>
    [Fact]
    public void WriteAndTryRead_HashUnderTheGivenConfigurationNotTheLiveOne()
    {
        var itemId = Guid.NewGuid();
        using var scope = new CachingPluginScope();
        var scanConfig = new PluginConfiguration { BlackFrameThreshold = 64 };

        scope.CacheService.Write<BlackFrame>(itemId, AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 0, scanConfig, [new(100, 1, 0)]);

        Assert.True(scope.CacheService.TryRead(itemId, AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 0, scanConfig, out BlackFrame[] hit));
        Assert.Equal([new BlackFrame(100, 1, 0)], hit);
        Assert.False(scope.CacheService.TryRead(itemId, AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 0, scope.Config, out BlackFrame[] _));
    }

    /// <summary>
    /// A cached interval scan is read under the caller's configuration, and its rows are returned
    /// as stored: absolute media times, not shifted by the credits window or the probed range. The
    /// path does not exist, so a miss would run ffmpeg and throw.
    /// </summary>
    [Fact]
    public async Task DetectBlackIntervalsAsync_ServesRowsHashedUnderTheCallersConfiguration()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
            CreditsFingerprintStart = 1560,
            CreditsFingerprintEnd = 1800,
            Duration = 2400,
        };
        var config = new PluginConfiguration { BlackFrameThreshold = 64 };
        var intervals = new BlackInterval[] { new(1610, 1620), new(1630.5, 1635) };
        using var scope = new CachingPluginScope();
        var hash = ConfigHasher.DetectionCache(config, CacheEntryType.BlackInterval, AnalysisMode.Credits);
        scope.SeedRow(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.BlackInterval, DetectionCacheService.CompressBrotli(intervals), 1600, 1700, hash);

        var result = await scope.CreateFFmpegService().DetectBlackIntervalsAsync(episode, new TimeRange(1600, 1700), 85, config);

        Assert.Equal(intervals, result);
    }

    /// <summary>
    /// A cached silence scan is read under the caller's noise floor, not the live one. The path
    /// does not exist, so a miss would run ffmpeg and throw.
    /// </summary>
    [Fact]
    public async Task DetectSilenceAsync_ServesRowsHashedUnderTheCallersConfiguration()
    {
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = "/does/not/exist.mkv" };
        var config = new PluginConfiguration { SilenceDetectionMaximumNoise = -40 };
        var silence = new TimeRange[] { new(12, 14.5) };
        using var scope = new CachingPluginScope();
        var hash = ConfigHasher.DetectionCache(config, CacheEntryType.Silence, AnalysisMode.Introduction);
        scope.SeedRow(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Silence, DetectionCacheService.CompressBrotli(silence), 0, 30, hash);

        var result = await scope.CreateFFmpegService().DetectSilenceAsync(episode, new TimeRange(0, 30), AnalysisMode.Introduction, config);

        Assert.Equal([(12.0, 14.5)], result.Select(range => (range.Start, range.End)));
    }

    /// <summary>
    /// blackdetect prints times relative to its seek; the scan returns and caches them as absolute
    /// media times. rainbow.mp4 is black at 2-3, 5-6 and 8-9.96 s, and the probe starts inside the
    /// credits window, so a time left relative to the seek (near 1 and 4) or to the window (near 2
    /// and 5) misses.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task DetectBlackIntervalsAsync_ReturnsAbsoluteMediaTimes()
    {
        using var scope = new CachingPluginScope();
        var episode = FfmpegTestHelpers.QueueFile("video/rainbow.mp4");
        episode.CreditsFingerprintStart = 3;
        episode.CreditsFingerprintEnd = 10;
        var config = new PluginConfiguration { BlackFrameThreshold = 32 };

        var intervals = await scope.CreateFFmpegService().DetectBlackIntervalsAsync(episode, new TimeRange(4, 10), 85, config);

        Assert.Collection(
            intervals,
            first => Assert.InRange(first.Start, 4.9, 5.1),
            second => Assert.InRange(second.Start, 7.9, 8.1));
        var row = scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.BlackInterval, 4, 10);
        Assert.NotNull(row);
        Assert.Equal(intervals, DetectionCacheService.DecompressBrotli<BlackInterval[]>(row.Data));
    }

    [Fact]
    public async Task CachedFingerprint_StoresRealStartEnd()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
            IntroFingerprintEnd = 600,
        };
        var fingerprint = new uint[] { 111u, 222u, 333u };
        using var scope = new CachingPluginScope();

        // A row at the episode's real range (start 0, end = IntroFingerprintEnd) is the hit.
        scope.SeedRow(
            episode.EpisodeId,
            AnalysisMode.Introduction,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(fingerprint),
            0,
            600,
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant));

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Introduction);

        Assert.Equal(fingerprint, result);
    }

    [Fact]
    public async Task CachedFingerprint_RecapReadsIntroductionRow()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
            IntroFingerprintEnd = 600,
        };
        var fingerprint = new uint[] { 111u, 222u, 333u };
        using var scope = new CachingPluginScope();
        scope.SeedRow(
            episode.EpisodeId,
            AnalysisMode.Introduction,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(fingerprint),
            0,
            600,
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant));

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Recap);

        Assert.Equal(fingerprint, result);
    }

    /// <summary>
    /// A release that cached Recap under its own key left only a Recap row. The read must serve
    /// it and copy it under the shared Introduction key so later reads take the fast path.
    /// </summary>
    [Fact]
    public async Task CachedFingerprint_RecapReadsAndUpgradesRecapOnlyRow()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
            IntroFingerprintEnd = 600,
        };
        var fingerprint = new uint[] { 111u, 222u, 333u };
        using var scope = new CachingPluginScope();
        scope.SeedRow(
            episode.EpisodeId,
            AnalysisMode.Recap,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(fingerprint),
            0,
            600,
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Recap, ZeroStartFingerprintVariant));

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Recap);

        Assert.Equal(fingerprint, result);
        var upgraded = scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 600);
        Assert.NotNull(upgraded);
        Assert.Equal(fingerprint, DetectionCacheService.DecompressBrotli<uint[]>(upgraded.Data));
        Assert.Equal(fingerprint, await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Introduction));
    }

    /// <summary>
    /// Pre-stream-selection rows were trimmed by a seek to 0 as well, so only a range that starts
    /// later in the file, here the Credits window, reuses one.
    /// </summary>
    [Fact]
    public async Task CachedFingerprint_ReadsPreStreamSelectionCreditsRow()
    {
        var episode = CreditsEpisode();
        var fingerprint = new uint[] { 111u, 222u, 333u };
        using var scope = new CachingPluginScope();

        // Row written by a release without audio stream selection. The default configuration
        // still fingerprints FFmpeg's default stream, so the row is reusable as-is.
        scope.SeedRow(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.Chromaprint, DetectionCacheService.CompressBrotli(fingerprint), 1560, 1800, scope.LegacyHash(AnalysisMode.Credits));

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Credits);

        Assert.Equal(fingerprint, result);
    }

    [Fact]
    public async Task CachedFingerprint_RemainsUsableWhenProcessingSettingsChange()
    {
        var episode = CreditsEpisode();
        uint[] fingerprint = [111u, 222u, 333u];
        using var scope = new CachingPluginScope();

        // This is the hash written by the older cache format. It describes processing
        // settings, not the fingerprint bytes, and must remain readable after a setting changes.
        scope.SeedRow(
            episode.EpisodeId,
            AnalysisMode.Credits,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(fingerprint),
            1560,
            1800,
            scope.LegacyHash(AnalysisMode.Credits));

        Plugin.Instance!.Configuration.MaximumFingerprintPointDifferences++;

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Credits);

        Assert.Equal(fingerprint, result);
    }

    /// <summary>
    /// A from-start row fingerprinted while the fingerprint passed <c>-ss 0</c> is trimmed to the
    /// first video keyframe, so the read must miss and fingerprint the range again.
    /// </summary>
    [Fact]
    public async Task CachedFingerprint_RejectsFromStartRowFingerprintedWithSeekZero()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "episode.mkv",
            IntroFingerprintEnd = 600,
        };
        uint[] stale = [111u, 222u, 333u, 444u];
        uint[] fresh = [0x11, 0x22, 0x33, 0x44];
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [0x11, 0, 0, 0, 0x22, 0, 0, 0, 0x33, 0, 0, 0, 0x44, 0, 0, 0]);
        scope.SeedRow(
            episode.EpisodeId,
            AnalysisMode.Introduction,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(stale),
            0,
            600,
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, MostChannelsStreamCacheVariant));

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Introduction);

        Assert.Equal(fresh, result);
        var row = scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 600);
        Assert.NotNull(row);
        Assert.Equal(
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant),
            row.ConfigHash);
    }

    /// <summary>
    /// Hashless Chromaprint rows written before config hashing existed also used <c>-ss 0</c>, so
    /// a from-start read must miss and recompute them while a later Credits range keeps its row.
    /// </summary>
    [Fact]
    public async Task CachedFingerprint_RejectsHashlessFromStartRowAndKeepsHashlessCreditsRow()
    {
        var introEpisode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "episode.mkv",
            IntroFingerprintEnd = 600,
        };
        var creditsEpisode = CreditsEpisode();
        uint[] stale = [111u, 222u, 333u, 444u];
        uint[] fresh = [0x11, 0x22, 0x33, 0x44];
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [0x11, 0, 0, 0, 0x22, 0, 0, 0, 0x33, 0, 0, 0, 0x44, 0, 0, 0]);
        scope.SeedRow(
            introEpisode.EpisodeId,
            AnalysisMode.Introduction,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(stale),
            0,
            600,
            string.Empty);
        scope.SeedRow(
            creditsEpisode.EpisodeId,
            AnalysisMode.Credits,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(stale),
            1560,
            1800,
            string.Empty);

        var service = scope.CreateFFmpegService();
        Assert.Equal(fresh, await service.FingerprintAsync(introEpisode, AnalysisMode.Introduction));
        Assert.Equal(stale, await service.FingerprintAsync(creditsEpisode, AnalysisMode.Credits));

        var introRow = scope.CacheDatabase.FindEntry(introEpisode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 600);
        Assert.NotNull(introRow);
        Assert.Equal(
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant),
            introRow.ConfigHash);
    }

    /// <summary>
    /// The from-start variant keys only ranges that begin at 0; a Credits range keeps its row.
    /// </summary>
    [Fact]
    public async Task CachedFingerprint_ServesCreditsRowStartingAfterZero()
    {
        var episode = CreditsEpisode();
        uint[] fingerprint = [111u, 222u, 333u];
        using var scope = new CachingPluginScope();
        scope.SeedRow(
            episode.EpisodeId,
            AnalysisMode.Credits,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli(fingerprint),
            1560,
            1800,
            ConfigHasher.DetectionCache(scope.Config, CacheEntryType.Chromaprint, AnalysisMode.Credits, MostChannelsStreamCacheVariant));

        var result = await scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Credits);

        Assert.Equal(fingerprint, result);
    }

    private static QueuedEpisode CreditsEpisode() => new()
    {
        EpisodeId = Guid.NewGuid(),
        Path = "/does/not/exist.mkv",
        Duration = 1800,
        CreditsFingerprintStart = 1560,
        CreditsFingerprintEnd = 1800,
    };

    [Fact]
    public void CachedFingerprint_RejectsUnknownUnscopedHash()
    {
        var itemId = Guid.NewGuid();
        using var scope = new CachingPluginScope();
        scope.SeedRow(
            itemId,
            AnalysisMode.Introduction,
            CacheEntryType.Chromaprint,
            DetectionCacheService.CompressBrotli<uint[]>([111u, 222u]),
            0,
            600,
            "0123456789ABCDEF");

        Assert.False(scope.CacheService.TryRead<uint[]>(
            itemId,
            AnalysisMode.Introduction,
            CacheEntryType.Chromaprint,
            0,
            600,
            scope.Config,
            out _,
            MostChannelsStreamCacheVariant));
    }

    [Fact]
    public async Task CachedFingerprint_ThrowsWhenCanceledBeforeCacheHit()
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
            IntroFingerprintEnd = 600,
        };
        using var scope = new CachingPluginScope();
        scope.SeedRow(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, DetectionCacheService.CompressBrotli(new uint[] { 111u, 222u, 333u }), 0, 600);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => scope.CreateFFmpegService().FingerprintAsync(episode, AnalysisMode.Introduction, cts.Token));
    }

    // The episode expects an intro fingerprint over 0-600 s and a credits fingerprint
    // over 1560-1800 s; a row counts only when its range matches. Recap reads the
    // Introduction row, so the seeded mode is Introduction for the Recap case.
    [Theory]
    [InlineData(AnalysisMode.Introduction, false, 0, 0, false)]
    [InlineData(AnalysisMode.Introduction, true, 0, 900, false)]
    [InlineData(AnalysisMode.Introduction, true, 0, 600, true)]
    [InlineData(AnalysisMode.Credits, true, 1560, 1800, true)]
    [InlineData(AnalysisMode.Recap, true, 0, 600, true)]
    public void HasCachedFingerprint_MatchesRowsByRange(AnalysisMode mode, bool seedRow, double rowStart, double rowEnd, bool expected)
    {
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            IntroFingerprintEnd = 600,
            CreditsFingerprintStart = 1560,
            Duration = 1800,
        };
        using var scope = new CachingPluginScope();
        if (seedRow)
        {
            scope.SeedRow(episode.EpisodeId, QueuedEpisode.FingerprintCacheMode(mode), CacheEntryType.Chromaprint, EntrypointTestHelpers.EmptyJsonArray, rowStart, rowEnd);
        }

        Assert.Equal(expected, scope.CacheService.HasCachedFingerprint(episode, mode));
    }

    // The Recap case covers an episode fingerprinted by a release that cached Recap under its
    // own key with no Introduction row; it must stay in the Recap comparison pool.
    [Theory]
    [InlineData(AnalysisMode.Introduction, AnalysisMode.Introduction)]
    [InlineData(AnalysisMode.Recap, AnalysisMode.Recap)]
    public void HasCachedFingerprint_AcceptsPreStreamSelectionRow(AnalysisMode mode, AnalysisMode rowMode)
    {
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), IntroFingerprintEnd = 600 };
        using var scope = new CachingPluginScope();
        scope.SeedRow(episode.EpisodeId, rowMode, CacheEntryType.Chromaprint, EntrypointTestHelpers.EmptyJsonArray, 0, 600, scope.LegacyHash(rowMode));

        Assert.True(scope.CacheService.HasCachedFingerprint(episode, mode));
    }

    /// <summary>
    /// Episodes 1 and 2 are already analyzed and hold this release's from-start fingerprint row.
    /// New episodes 3 and 4 each share an intro with one of them and not with each other, so both
    /// intros are found only if the analyzed episodes stay in the comparison pool and their rows
    /// are read. Rejecting the rows would leave the new episodes unanalyzed without refingerprinting anyone.
    /// </summary>
    [Fact]
    public async Task AnalyzeMediaFiles_ComparesNewEpisodesAgainstSettledFingerprints()
    {
        using var scope = new CachingPluginScope();
        var currentHash = ConfigHasher.DetectionCache(Plugin.Instance!.Configuration, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant);

        // Twenty shared intro points (about 2.5 s) followed by twenty points unique to the episode.
        static uint[] Points(uint intro, uint unique)
            => [.. Enumerable.Range(0, 20).Select(i => intro + (uint)i), .. Enumerable.Range(0, 20).Select(i => unique + (uint)i)];

        var episodes = new List<QueuedEpisode>();
        foreach (var (number, intro, unique, analyzed) in new[] { (1, 0x1000u, 0x2000u, true), (2, 0x5000u, 0x6000u, true), (3, 0x1000u, 0x3000u, false), (4, 0x5000u, 0x7000u, false) })
        {
            var episode = new QueuedEpisode
            {
                EpisodeId = Guid.NewGuid(),
                EpisodeNumber = number,
                Path = "/does/not/exist.mkv",
                IntroFingerprintEnd = 600,
                Duration = 1800,
            };
            if (analyzed)
            {
                episode.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.Analyzed);
            }

            // Every fingerprint is served from the cache so no ffmpeg runs.
            scope.SeedRow(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, DetectionCacheService.CompressBrotli(Points(intro, unique)), 0, 600, currentHash);
            episodes.Add(episode);
        }

        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();
        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            scope.CreateFFmpegService(),
            scope.CacheService,
            database,
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumFingerprintPointDifferences = 0,
                MaximumTimeSkip = 0.2,
                InvertedIndexShift = 0,
                AdjustIntroBasedOnChapters = false,
                AdjustIntroBasedOnSilence = false,
                SnapToKeyframe = false,
            });

        await analyzer.AnalyzeMediaFiles(episodes, AnalysisMode.Introduction, CancellationToken.None);

        foreach (var episode in episodes.Where(e => e.EpisodeNumber >= 3))
        {
            Assert.Equal(EpisodeState.Analyzed, episode.GetAnalyzed(AnalysisMode.Introduction));
            Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId));
        }
    }

    /// <summary>
    /// New episodes reopen the season's comparison, which pulls in the settled siblings
    /// through their cached fingerprints. Episode 3 shares its intro only with the
    /// chapter-settled episode 1, which keeps its chapter intro but still supplies the match.
    /// Episode 4 shares its intro only with the Chromaprint-settled episode 2, which is re-derived.
    /// </summary>
    [Fact]
    public async Task AnalyzeMediaFiles_KeepsChapterIntroOfSettledSibling()
    {
        using var scope = new CachingPluginScope();
        var hash = ConfigHasher.DetectionCache(Plugin.Instance!.Configuration, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant);
        var database = DatabaseTestHelpers.CreateTempSegmentDatabase();

        var episodes = new List<QueuedEpisode>();
        foreach (var (number, intro, unique, settledBy) in new (int, uint, uint, SegmentSource?)[] { (1, 0x1000u, 0x2000u, SegmentSource.Chapter), (2, 0x5000u, 0x3000u, SegmentSource.Chromaprint), (3, 0x1000u, 0x4000u, null), (4, 0x5000u, 0x6000u, null) })
        {
            var episode = new QueuedEpisode
            {
                EpisodeId = Guid.NewGuid(),
                EpisodeNumber = number,
                Path = "/does/not/exist.mkv",
                IntroFingerprintEnd = 600,
                Duration = 1800,
            };
            if (settledBy is { } source)
            {
                episode.SetAnalyzed(AnalysisMode.Introduction, EpisodeState.Analyzed);
                await database.ReplaceAutoSegmentsAsync(episode.EpisodeId, AnalysisMode.Introduction, [new Segment(episode.EpisodeId, new TimeRange(30, 60))], source);
            }

            // Twenty shared intro points (about 2.5 s) followed by twenty points unique to the episode.
            uint[] points = [.. Enumerable.Range(0, 20).Select(i => intro + (uint)i), .. Enumerable.Range(0, 20).Select(i => unique + (uint)i)];
            scope.SeedRow(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, DetectionCacheService.CompressBrotli(points), 0, 600, hash);
            episodes.Add(episode);
        }

        var analyzer = new ChromaprintAnalyzer(
            NullLogger<ChromaprintAnalyzer>.Instance,
            scope.CreateFFmpegService(),
            scope.CacheService,
            database,
            new PluginConfiguration
            {
                MinimumIntroDuration = 1,
                MaximumFingerprintPointDifferences = 0,
                MaximumTimeSkip = 0.2,
                InvertedIndexShift = 0,
                AdjustIntroBasedOnChapters = false,
                AdjustIntroBasedOnSilence = false,
                SnapToKeyframe = false,
            });

        await analyzer.AnalyzeMediaFiles(episodes, AnalysisMode.Introduction, CancellationToken.None);

        var chapterRow = Assert.Single(await database.GetSegmentsAsync(episodes[0].EpisodeId));
        Assert.Equal((SegmentSource.Chapter, TickConversions.FromSeconds(30)), (chapterRow.Source, chapterRow.StartTicks));
        foreach (var episode in episodes.Skip(1))
        {
            var row = Assert.Single(await database.GetSegmentsAsync(episode.EpisodeId));
            Assert.Equal((SegmentSource.Chromaprint, 0L), (row.Source, row.StartTicks));
        }
    }

    [Fact]
    public async Task DeleteUnreadableEntriesAsync_DeletesOnlyRowsNoReadPathAccepts()
    {
        var itemId = Guid.NewGuid();
        using var scope = new CachingPluginScope();
        var config = Plugin.Instance!.Configuration;
        var cacheDatabase = scope.CacheDatabase;

        // One row per hash the sweep keeps, distinguished by their range keys, plus one settings-
        // sensitive row whose hash no read path accepts. The legacy and the unsuffixed from-start
        // rows are no longer read, and stay until the item is deleted or its range is fingerprinted.
        cacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 100, EntrypointTestHelpers.EmptyJsonArray, ConfigHasher.DetectionCache(config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, ZeroStartFingerprintVariant));
        cacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 200, EntrypointTestHelpers.EmptyJsonArray, scope.LegacyHash(AnalysisMode.Introduction));
        cacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 300, EntrypointTestHelpers.EmptyJsonArray, ConfigHasher.DetectionCache(config, CacheEntryType.Chromaprint, AnalysisMode.Introduction, MostChannelsStreamCacheVariant));
        cacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 400, EntrypointTestHelpers.EmptyJsonArray, string.Empty);
        cacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Silence, 0, 500, EntrypointTestHelpers.EmptyJsonArray, ConfigHasher.DetectionCache(config, CacheEntryType.Silence, AnalysisMode.Introduction));
        // An unknown fingerprint hash is not a recognized cache format and is removed.
        cacheDatabase.Upsert(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 600, EntrypointTestHelpers.EmptyJsonArray, "0123456789ABCDEF");

        var deleted = await scope.CacheService.DeleteUnreadableEntriesAsync();

        Assert.Equal(1, deleted);
        Assert.NotNull(cacheDatabase.FindEntry(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 100));
        Assert.NotNull(cacheDatabase.FindEntry(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 200));
        Assert.NotNull(cacheDatabase.FindEntry(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 300));
        Assert.NotNull(cacheDatabase.FindEntry(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 400));
        Assert.NotNull(cacheDatabase.FindEntry(itemId, AnalysisMode.Introduction, CacheEntryType.Silence, 0, 500));
        Assert.Null(cacheDatabase.FindEntry(itemId, AnalysisMode.Introduction, CacheEntryType.Chromaprint, 0, 600));
    }

    /// <summary>
    /// One decode fills one row with every keyframe to the end of the file, and the window end is
    /// applied at the read. credits.mp4 has a keyframe every 10 s, so the window [5, 35] holds three
    /// visuals and a later read with a window to 40, which ends on a keyframe, finds four in the same
    /// row. The path is broken before that read, so a second decode would fail instead.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task ScanKeyframesAsync_KeepsOneRowAndClipsItAtTheRead()
    {
        using var scope = new CachingPluginScope();
        var episode = FfmpegTestHelpers.QueueFile("video/credits.mp4");
        episode.Duration = 330;
        episode.CreditsFingerprintStart = 5;
        episode.CreditsFingerprintEnd = 35;
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        var pages = await service.ScanKeyframesAsync(episode, scope.Config);

        Assert.Equal($"KeyframePage scan [5, 0] of \"{episode.Path}\" (id {episode.EpisodeId})", Assert.Single(logger.Messages));
        Assert.Equal([5.0, 15.0, 25.0], VisualTimes(pages));
        Assert.True(pages.Length > 3);
        Assert.Contains(pages, page => page.BlackPercentage == 100);
        Assert.NotNull(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0));

        episode.Path = "/does/not/exist.mkv";
        episode.CreditsFingerprintEnd = 40;
        var wider = await service.ScanKeyframesAsync(episode, scope.Config);

        Assert.Single(logger.Messages);
        Assert.Equal(pages.Select(page => (page.Time, page.BlackPercentage)), wider.Select(page => (page.Time, page.BlackPercentage)));
        Assert.Equal([5.0, 15.0, 25.0, 35.0], VisualTimes(wider));

        static double[] VisualTimes(KeyframePage[] scanned) => [.. scanned.Where(page => page.Visual is not null).Select(page => page.Time)];
    }

    /// <summary>
    /// The second scan reads the row, since its path is broken, and gets every fact of every page
    /// back. A fact the row lost would read correct on the first scan and wrong on every later one.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task ScanKeyframesAsync_ReadsEveryFactBackFromTheRow()
    {
        using var scope = new CachingPluginScope();
        var episode = FfmpegTestHelpers.QueueFile("video/seek-sample.mp4");
        episode.CreditsFingerprintEnd = 100000;
        var service = scope.CreateFFmpegService();

        var fresh = await service.ScanKeyframesAsync(episode, scope.Config);
        episode.Path = "/does/not/exist.mkv";
        var cached = await service.ScanKeyframesAsync(episode, scope.Config);

        Assert.Contains(fresh, page => page.Visual!.FrameDifference > 0 && page.Visual.Saturation > 0);
        Assert.Equal(fresh, cached);
    }

    /// <summary>
    /// A page's visual held a copy of the page's time until the cut decode's frames took that time
    /// over. Rows written then keep their token, so they must read back as the same pages. The path
    /// is broken, so a row that failed to read would run ffmpeg and throw.
    /// </summary>
    [Fact]
    public async Task ScanKeyframesAsync_ReadsARowWhoseVisualsHoldTheirTime()
    {
        using var scope = new CachingPluginScope();
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = "/does/not/exist.mkv", Duration = 330, CreditsFingerprintStart = 5, CreditsFingerprintEnd = 35 };
        // Two pages of a row the keyframe scan wrote for an episode before the change.
        const string Row = """[{"Time":3.78,"BlackPercentage":8,"Visual":{"Time":3.78,"LumaMin":0,"LumaLow":29,"LumaHigh":105,"LumaMax":133,"Saturation":6.30699,"FrameDifference":0}},{"Time":7.784,"BlackPercentage":6,"Visual":{"Time":7.784,"LumaMin":0,"LumaLow":29,"LumaHigh":106,"LumaMax":121,"Saturation":4.41675,"FrameDifference":23.023}}]""";
        using var row = JsonDocument.Parse(Row);
        scope.SeedRow(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, DetectionCacheService.CompressBrotli(row.RootElement), 5, 0, ConfigHasher.DetectionCache(scope.Config, CacheEntryType.KeyframePage, AnalysisMode.Credits));

        var pages = await scope.CreateFFmpegService().ScanKeyframesAsync(episode, scope.Config);

        KeyframePage[] expected = [new(3.78, 8, new KeyframeVisual(0, 29, 105, 133, 6.30699, 0)), new(7.784, 6, new KeyframeVisual(0, 29, 106, 121, 4.41675, 23.023))];
        Assert.Equal(expected, pages);
    }

    /// <summary>
    /// A row is hashed under the threshold it was measured at, so a new threshold decodes again
    /// rather than reading the old percentages.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task ScanKeyframesAsync_MeasuresAgainUnderANewThreshold()
    {
        using var scope = new CachingPluginScope();
        var episode = FfmpegTestHelpers.QueueFile("video/credits.mp4");
        episode.Duration = 330;
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        await service.ScanKeyframesAsync(episode, new PluginConfiguration { BlackFrameThreshold = 28 });
        await service.ScanKeyframesAsync(episode, new PluginConfiguration { BlackFrameThreshold = 64 });

        Assert.Equal(2, logger.Messages.Count);
    }

    /// <summary>
    /// A software run that fails partway keeps today's rule: ffmpeg wrote a frame and then exited
    /// nonzero, so the page stands and the row is cached.
    /// </summary>
    [Fact]
    public async Task ScanKeyframesAsync_CachesThePagesANonzeroExitLeft()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(
            "[showinfo@TOKEN @ 0x1] config in time_base: 1/1000, frame_rate: 25/1\n[showinfo@TOKEN @ 0x1] n:   0 pts:   1000 pts_time:1 fmt:yuv420p cl:left sar:1/1 s:4x2 i:P iskey:1 type:I \n",
            [.. Enumerable.Repeat((byte)16, 8), .. Enumerable.Repeat((byte)128, 4)]);
        var episode = FailedRunEpisode();

        var pages = await scope.CreateFFmpegService().ScanKeyframesAsync(episode, scope.Config);

        Assert.Equal(1.0, Assert.Single(pages).Time);
        Assert.NotNull(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0));
    }

    /// <summary>
    /// An empty row cached for a run that broke the pipe's protocol would read as an episode with no
    /// keyframes from then on, so the run throws and leaves no row.
    /// </summary>
    [Fact]
    public async Task ScanKeyframesAsync_AProtocolErrorCachesNothing()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [1]);
        var episode = FailedRunEpisode();

        await Assert.ThrowsAsync<InvalidDataException>(() => scope.CreateFFmpegService().ScanKeyframesAsync(episode, scope.Config));

        Assert.Null(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0));
    }

    /// <summary>
    /// A wedged ffmpeg must not hold the analysis worker past the scan timeout, and a timed-out run
    /// leaves no row. The script would end on its own only after 20 s, without an error.
    /// </summary>
    [Fact]
    public async Task ScanKeyframesAsync_ATimedOutRunThrowsAndCachesNothing()
    {
        using var scope = new CachingPluginScope();
        scope.Config.ScanTimeoutSeconds = 2;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], hangs: true);
        var episode = FailedRunEpisode();

        await Assert.ThrowsAsync<TimeoutException>(() => scope.CreateFFmpegService().ScanKeyframesAsync(episode, scope.Config));

        Assert.Null(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0));
    }

    /// <summary>
    /// Cancelling kills ffmpeg rather than waiting for it. The bound matters: a scan that ignored
    /// the token in its run would still cancel, but only after the script's 20 s.
    /// </summary>
    [Fact]
    public async Task ScanKeyframesAsync_CancellingKillsTheRunAndCachesNothing()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], hangs: true);
        var episode = FailedRunEpisode();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var scan = scope.CreateFFmpegService().ScanKeyframesAsync(episode, scope.Config, cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Null(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0));
    }

    /// <summary>
    /// The scan's old rows go once, by key, from a database that held them, including rows with no
    /// hash, which would otherwise stay readable. The legacy analyzer's range rows share the
    /// black-frame type and token and stay. Once done, a later open leaves a row of the old shape alone.
    /// </summary>
    [Fact]
    public void OpeningTheCache_RetiresTheTwoRowScanOnce()
    {
        using var scope = new CachingPluginScope();
        var itemId = Guid.NewGuid();
        (AnalysisMode Mode, CacheEntryType Type, double Start, double End, bool Stays)[] rows =
        [
            (AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 0, false),
            (AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 35, false),
            (AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0, true),
            (AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 35, true),
            (AnalysisMode.Recap, CacheEntryType.BlackFrame, 0, 0, true),
            (AnalysisMode.Credits, CacheEntryType.BlackInterval, 5, 35, true),
        ];
        foreach (var (mode, type, start, end, _) in rows)
        {
            scope.SeedRow(itemId, mode, type, EntrypointTestHelpers.EmptyJsonArray, start, end);
        }

        using (var db = DatabaseTestHelpers.CreateCacheContext(scope.CacheDbPath))
        {
            db.Database.ExecuteSqlRaw("PRAGMA user_version = 0");
        }

        var upgraded = DatabaseTestHelpers.CreateCacheDatabase(scope.CacheDbPath);

        Assert.All(rows, row => Assert.Equal(row.Stays, upgraded.FindEntry(itemId, row.Mode, row.Type, row.Start, row.End) is not null));

        upgraded.Upsert(itemId, AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 0, EntrypointTestHelpers.EmptyJsonArray, string.Empty);
        var reopened = DatabaseTestHelpers.CreateCacheDatabase(scope.CacheDbPath);

        Assert.NotNull(reopened.FindEntry(itemId, AnalysisMode.Credits, CacheEntryType.BlackFrame, 5, 0));
    }

    /// <summary>
    /// A keyframe scan picks its filters and threads by the file's codec, and finding out starts
    /// ffmpeg. Served from the cache, the scans need neither, so no process starts.
    /// </summary>
    [Fact]
    public async Task CachedKeyframeScans_StartNoProcess()
    {
        using var scope = new CachingPluginScope();
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "/does/not/exist.mkv",
            Duration = 330,
            CreditsFingerprintStart = 5,
            CreditsFingerprintEnd = 35,
        };
        scope.CacheService.Write<KeyframePage>(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0, scope.Config, [new(0, 100, new KeyframeVisual(16, 16, 16, 16, 0, 0))]);
        scope.CacheService.Write<double>(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 30, scope.Config, [10]);
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        await service.ScanKeyframesAsync(episode, scope.Config);
        await service.DetectKeyFramesAsync(episode, new TimeRange(0, 30), AnalysisMode.Introduction, scope.Config);

        Assert.Empty(logger.Processes);
    }

    /// <summary>
    /// Frame threads decode one keyframe at a time when the frames between keyframes are skipped,
    /// so the keyframe scan decodes HEVC with slice threads. H.264 keeps ffmpeg's default.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task KeyframeScan_UsesSliceThreadsOnlyForHevc()
    {
        Assert.Contains("-thread_type slice -ss 0 -i ", await ScanArgumentsAsync("libx265"), StringComparison.Ordinal);
        Assert.DoesNotContain("-thread_type", await ScanArgumentsAsync("libx264"), StringComparison.Ordinal);

        static async Task<string> ScanArgumentsAsync(string encoder)
        {
            var path = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
            await new FFmpegProcessRunner(NullLogger.Instance).RunAsync(
                "ffmpeg",
                ["-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=128x128:r=25:d=2", "-c:v", encoder, path]);
            try
            {
                using var scope = new CachingPluginScope();
                var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path, Duration = 2, CreditsFingerprintStart = 0, CreditsFingerprintEnd = 2 };
                var logger = new ScanLogger();

                await scope.CreateFFmpegService(logger).ScanKeyframesAsync(episode, scope.Config);

                return Assert.Single(logger.Processes, process => process.Contains("-skip_frame", StringComparison.Ordinal));
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }
    }

    /// <summary>
    /// VP9 ignores <c>-skip_frame nokey</c>, so a codec probe that could not read the stream
    /// mapping would cache every frame as a keyframe. Here the file's tags push the mapping past
    /// the probe's 1 MiB capture.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task KeyframeScan_CachesNothingWhenTheCodecProbeIsCut()
    {
        var path = await CreateTaggedVp9Async(12000);
        try
        {
            using var scope = new CachingPluginScope();
            var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path, Duration = 6 };

            await Assert.ThrowsAsync<InvalidDataException>(() => scope.CreateFFmpegService().DetectKeyFramesAsync(episode, new(0, 6), AnalysisMode.Introduction, scope.Config));

            Assert.Null(scope.CacheDatabase.FindEntry(episode.EpisodeId, AnalysisMode.Introduction, CacheEntryType.Keyframe, 0, 6));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// ffmpeg prints the tags twice, in the input dump before the stream mapping and in the
    /// output dump after it. Here the capture is cut in the output dump, so the probe still
    /// reads VP9.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task KeyframeScan_ReadsTheCodecWhenTheCodecProbeIsCutAfterTheMapping()
    {
        var path = await CreateTaggedVp9Async(6000);
        try
        {
            var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path, Duration = 6 };

            var actual = await FfmpegTestHelpers.CreateFFmpegService().DetectKeyFramesAsync(episode, new(0, 6), AnalysisMode.Introduction, new PluginConfiguration());

            Assert.Equal([0, 2, 4], actual);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Slice threads decode an HEVC stream whose slice segments don't match their wavefront entry
    /// points as black, with exit 0. ffmpeg logs the bad slices, so the scan decodes again with
    /// frame threads and reads the picture.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task KeyframeScan_DecodesBrokenHevcWavefrontsAgainWithFrameThreads()
    {
        using var scope = new CachingPluginScope();

        // Slice threads take the wavefront path only with more than one thread.
        Plugin.Instance!.Configuration.ProcessThreads = 2;
        var episode = FfmpegTestHelpers.QueueFile("video/hevc-broken-wavefronts.mkv");
        episode.Duration = 1;
        episode.CreditsFingerprintStart = 0;
        episode.CreditsFingerprintEnd = 1;
        var logger = new ScanLogger();

        var pages = await scope.CreateFFmpegService(logger).ScanKeyframesAsync(episode, scope.Config);

        Assert.NotEmpty(pages);
        Assert.All(pages, page => Assert.Equal(0, page.BlackPercentage));
        Assert.Collection(
            logger.Processes.Where(process => process.Contains("-skip_frame", StringComparison.Ordinal)),
            slice => Assert.Contains("-thread_type slice", slice, StringComparison.Ordinal),
            frame => Assert.DoesNotContain("-thread_type", frame, StringComparison.Ordinal));
    }

    /// <summary>
    /// Each acceleration type maps to the hwaccel Jellyfin decodes with, on the device Jellyfin's
    /// VAAPI or QSV setting names (the row's device is in the setting its type reads, and a 9 in
    /// the other) and only on the platforms where Jellyfin decodes with it, so each row names the
    /// method on Linux, Windows and macOS. NVENC is the exception: it maps to CUDA on macOS too,
    /// where Jellyfin never uses CUDA. QSV decodes on hardware only while
    /// PreferSystemNativeHwDecoder is on, and on Windows opens the adapter by the device's index
    /// when it is one. The types the scans keep in software add nothing. Only the column of the OS
    /// the tests run on is checked, and CI runs none on macOS.
    /// </summary>
    [Theory]
    [InlineData(HardwareAccelerationType.vaapi, "/dev/dri/renderD129", true, "-hwaccel vaapi -hwaccel_device /dev/dri/renderD129", "", "")]
    [InlineData(HardwareAccelerationType.vaapi, "", true, "-hwaccel vaapi", "", "")]
    [InlineData(HardwareAccelerationType.nvenc, "/dev/dri/renderD129", true, "-hwaccel cuda", "-hwaccel cuda", "-hwaccel cuda")]
    [InlineData(HardwareAccelerationType.amf, "/dev/dri/renderD129", true, "", "-init_hw_device d3d11va=dx11:,vendor=0x1002 -hwaccel d3d11va", "")]
    [InlineData(HardwareAccelerationType.none, "", true, "", "", "")]
    [InlineData(HardwareAccelerationType.qsv, "", true, "-init_hw_device vaapi=va:,vendor_id=0x8086,driver=iHD -hwaccel vaapi", "-init_hw_device d3d11va=dx11:,vendor=0x8086 -hwaccel d3d11va", "")]
    [InlineData(HardwareAccelerationType.qsv, "1", true, "-init_hw_device vaapi=va:,vendor_id=0x8086,driver=iHD -hwaccel vaapi", "-init_hw_device d3d11va=dx11:1 -hwaccel d3d11va", "")]
    [InlineData(HardwareAccelerationType.qsv, "-1", true, "-init_hw_device vaapi=va:,vendor_id=0x8086,driver=iHD -hwaccel vaapi", "-init_hw_device d3d11va=dx11:0 -hwaccel d3d11va", "")]
    [InlineData(HardwareAccelerationType.qsv, "", false, "", "", "")]
    [InlineData(HardwareAccelerationType.videotoolbox, "", true, "", "", "-hwaccel videotoolbox")]
    [InlineData(HardwareAccelerationType.rkmpp, "", true, "", "", "")]
    [InlineData(HardwareAccelerationType.v4l2m2m, "", true, "", "", "")]
    public void HardwareDecodeMethod_FollowsJellyfinsAccelerationType(HardwareAccelerationType type, string device, bool preferNative, string linux, string windows, string macOS)
    {
        var qsv = type == HardwareAccelerationType.qsv;
        var encoding = new EncodingOptions { HardwareAccelerationType = type, VaapiDevice = qsv ? "9" : device, QsvDevice = qsv ? device : "9", PreferSystemNativeHwDecoder = preferNative };
        var expected = OperatingSystem.IsWindows() ? windows : OperatingSystem.IsMacOS() ? macOS : linux;

        Assert.Equal(expected, string.Join(' ', FFmpegService.HardwareDecodeMethod(encoding)));
    }

    /// <summary>
    /// QSV on Linux decodes through VAAPI on the device Jellyfin's default native path opens: the
    /// render node when QsvDevice names an existing file, otherwise the vendor. With
    /// PreferSystemNativeHwDecoder off, Jellyfin takes its QSV decoder path, which stays in software.
    /// </summary>
    [Theory]
    [InlineData("existing", true, "-init_hw_device vaapi=va:{device},driver=iHD -hwaccel vaapi")]
    [InlineData("missing", true, "-init_hw_device vaapi=va:,vendor_id=0x8086,driver=iHD -hwaccel vaapi")]
    [InlineData("existing", false, "")]
    public void LinuxQsvMethod_MirrorsJellyfinsNativeDevice(string device, bool preferNative, string expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            if (device == "missing")
            {
                File.Delete(path);
            }

            var encoding = new EncodingOptions { QsvDevice = path, PreferSystemNativeHwDecoder = preferNative };

            Assert.Equal(expected.Replace("{device}", path, StringComparison.Ordinal), string.Join(' ', FFmpegService.LinuxQsvMethod(encoding)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Only H.264 and HEVC in the measured 4:2:0 formats decode on hardware, and only while Jellyfin
    /// decodes the codec on hardware for playback, and for 10-bit HEVC while it decodes 10-bit HEVC
    /// there. Hi10P H.264, HEVC RExt and AV1 stay in software.
    /// </summary>
    [Theory]
    [InlineData("h264", "yuv420p", "h264", true, true)]
    [InlineData("h264", "yuvj420p", "h264", true, true)]
    [InlineData("hevc", "yuv420p", "h264,hevc", true, true)]
    [InlineData("hevc", "yuv420p", "h264", true, false)]
    [InlineData("hevc", "yuv420p10le", "hevc", true, true)]
    [InlineData("hevc", "yuv420p10le", "hevc", false, false)]
    [InlineData("h264", "yuv420p10le", "h264", true, false)]
    [InlineData("hevc", "yuv420p12le", "hevc", true, false)]
    [InlineData("hevc", "yuv422p10le", "hevc", true, false)]
    [InlineData("hevc", "yuv444p", "hevc", true, false)]
    [InlineData("hevc", null, "hevc", true, false)]
    [InlineData("av1", "yuv420p", "h264,hevc,av1", true, false)]
    [InlineData(null, null, "h264,hevc", true, false)]
    public void DecodesOnHardware_TakesOnlyTheMeasuredFormatsJellyfinDecodesOnHardware(string? codec, string? pixelFormat, string ticked, bool tenBitHevc, bool hardware)
    {
        var encoding = new EncodingOptions { HardwareDecodingCodecs = ticked.Split(','), EnableDecodingColorDepth10Hevc = tenBitHevc };

        Assert.Equal(hardware, FFmpegService.DecodesOnHardware(encoding, codec is null ? null : new(codec, pixelFormat, null, 0)));
    }

    /// <summary>
    /// By default Jellyfin keeps these profiles in software whatever the pixel format, and the container tag
    /// ffmpeg prints after the profile must not hide it. Stream lines as jellyfin-ffmpeg prints them.
    /// </summary>
    [Theory]
    [InlineData("h264 (High 4:2:2), yuv420p(tv, bt709, progressive)", false)]
    [InlineData("h264 (High 4:2:2) (avc1 / 0x31637661), yuv420p(tv, bt709, progressive)", false)]
    [InlineData("h264 (High 4:4:4 Predictive), yuv420p(tv, bt709, progressive)", false)]
    [InlineData("h264 (High 4:4:4 Predictive) (avc1 / 0x31637661), yuv420p(tv, bt709, progressive)", false)]
    [InlineData("hevc (Rext), yuv420p10le(tv, bt709)", false)]
    [InlineData("hevc (Rext) (hvc1 / 0x31637668), yuv420p10le(tv, bt709)", false)]
    [InlineData("h264 (High) (avc1 / 0x31637661), yuv420p(tv, bt709, progressive)", true)]
    [InlineData("h264 (avc1 / 0x31637661), yuv420p(tv, bt709, progressive)", true)]
    [InlineData("hevc (Main 10) (hvc1 / 0x31637668), yuv420p10le(tv, bt709)", true)]
    public void DecodesOnHardware_RefusesTheProfilesJellyfinKeepsInSoftware(string streamDescription, bool hardware)
    {
        var encoding = new EncodingOptions { HardwareDecodingCodecs = ["h264", "hevc"], EnableDecodingColorDepth10Hevc = true };
        var codec = streamDescription[..4];
        var stderr = $"""
              Stream #0:0: Video: {streamDescription}, 1920x1080, 23.98 fps
            Stream mapping:
              Stream #0:0 -> #0:0 ({codec} (native) -> rawvideo (native))
            """;

        Assert.Equal(hardware, FFmpegService.DecodesOnHardware(encoding, FFmpegOutputParser.ParseMappedVideoStream(stderr)));
    }

    /// <summary>
    /// The black interval probe starts on the hardware while the setting is on, here with neither
    /// of Jellyfin's services, which passes both gates. The legacy
    /// analyzer's black-frame and keyframe time scans, the cut decode and the silence scan stay in
    /// software, and with the setting off every scan does. The fallback tests below cover the
    /// keyframe and recap scans' hardware runs.
    /// </summary>
    [Theory]
    [InlineData("intervals", true, true)]
    [InlineData("legacy", true, false)]
    [InlineData("keyframe times", true, false)]
    [InlineData("cut", true, false)]
    [InlineData("silence", true, false)]
    [InlineData("keyframes", false, false)]
    [InlineData("recap", false, false)]
    [InlineData("intervals", false, false)]
    public async Task Scans_DecodeOnHardwareOnlyWhereItApplies(string scan, bool enabled, bool hardware)
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = enabled;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: ProbeLog("h264", "yuv420p"));
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger, NvencEncoding());

        await RunScan(service, scan, episode, scope.Config);

        Assert.Equal(hardware, logger.Processes.Any(process => process.Contains("-hwaccel cuda -xerror ", StringComparison.Ordinal)));
    }

    public static TheoryData<string, string, bool> JellyfinGateCases()
    {
        var cases = new TheoryData<string, string, bool>();
        foreach (var scan in new[] { "keyframes", "recap", "intervals" })
        {
            cases.Add(scan, "supported and idle", true);
            cases.Add(scan, "unsupported", false);
            cases.Add(scan, "video transcode", false);
            cases.Add(scan, "video remux", true);
            cases.Add(scan, "audio only transcode", true);
            cases.Add(scan, "direct session", true);
        }

        return cases;
    }

    /// <summary>
    /// All three scans start on hardware only while Jellyfin's ffmpeg has the hwaccel and no session
    /// transcodes video. A closed gate decides before the codec probe, which the recap and interval
    /// scans would run only to choose hardware.
    /// </summary>
    [Theory]
    [MemberData(nameof(JellyfinGateCases))]
    public async Task Scans_FollowJellyfinsHardwareGates(string scan, string situation, bool hardware)
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: ProbeLog("h264", "yuv420p"));
        var logger = new ScanLogger();
        var encoder = FakeMediaEncoder.Create(situation == "unsupported" ? [] : ["cuda"]);
        var sessions = situation switch
        {
            "video transcode" => FakeSessionManager.Create(null, new TranscodingInfo { IsVideoDirect = false, VideoCodec = "h264" }),
            "video remux" => FakeSessionManager.Create(new TranscodingInfo { IsVideoDirect = true, VideoCodec = "h264", IsAudioDirect = false }),
            "audio only transcode" => FakeSessionManager.Create(new TranscodingInfo { IsVideoDirect = false, VideoCodec = null, IsAudioDirect = false }),
            "direct session" => FakeSessionManager.Create((TranscodingInfo?)null),
            _ => FakeSessionManager.Create(),
        };
        var service = scope.CreateFFmpegService(logger, NvencEncoding(), encoder, sessions);

        await RunScan(service, scan, FailedRunEpisode(), scope.Config);

        Assert.Equal(hardware, logger.Processes.Any(process => process.Contains("-hwaccel cuda -xerror ", StringComparison.Ordinal)));
        if (!hardware && scan != "keyframes")
        {
            Assert.DoesNotContain(logger.Processes, process => process.Contains("-frames:v 0", StringComparison.Ordinal));
        }
    }

    public static TheoryData<HardwareAccelerationType, string> HwaccelsByType()
    {
        var cases = new TheoryData<HardwareAccelerationType, string> { { HardwareAccelerationType.nvenc, "cuda" } };
        if (OperatingSystem.IsWindows())
        {
            cases.Add(HardwareAccelerationType.amf, "d3d11va");
            cases.Add(HardwareAccelerationType.qsv, "d3d11va");
        }

        if (OperatingSystem.IsLinux())
        {
            cases.Add(HardwareAccelerationType.vaapi, "vaapi");
            cases.Add(HardwareAccelerationType.qsv, "vaapi");
        }

        if (OperatingSystem.IsMacOS())
        {
            cases.Add(HardwareAccelerationType.videotoolbox, "videotoolbox");
        }

        return cases;
    }

    /// <summary>
    /// The support check names the hwaccel the method decodes with, which is vaapi for QSV on Linux
    /// and d3d11va for AMF and for QSV on Windows, not the acceleration type's own name.
    /// </summary>
    [Theory]
    [MemberData(nameof(HwaccelsByType))]
    public async Task HardwareGate_AsksForTheHwaccelTheMethodUses(HardwareAccelerationType type, string hwaccel)
    {
        string[] allHwaccels = ["cuda", "vaapi", "d3d11va", "qsv", "amf", "videotoolbox"];
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: ProbeLog("h264", "yuv420p"));
        var encoding = new EncodingOptions { HardwareAccelerationType = type, VaapiDevice = string.Empty, HardwareDecodingCodecs = ["h264"] };

        var withIt = new ScanLogger();
        await scope.CreateFFmpegService(withIt, encoding, FakeMediaEncoder.Create([hwaccel])).DetectBlackFramesAsync(FailedRunEpisode(), new TimeRange(0, 30), 0, AnalysisMode.Recap, scope.Config);
        var withoutIt = new ScanLogger();
        await scope.CreateFFmpegService(withoutIt, encoding, FakeMediaEncoder.Create([.. allHwaccels.Where(name => name != hwaccel)])).DetectBlackFramesAsync(FailedRunEpisode(), new TimeRange(0, 30), 0, AnalysisMode.Recap, scope.Config);

        Assert.Contains(withIt.Processes, process => process.Contains($"-hwaccel {hwaccel} -xerror ", StringComparison.Ordinal));
        Assert.DoesNotContain(withoutIt.Processes, process => process.Contains("-hwaccel", StringComparison.Ordinal));
    }

    /// <summary>
    /// A recap or interval scan asks for the codec only to choose hardware, so a codec probe that
    /// is cut at its cap or hangs past the scan timeout leaves it to run in software. It must not
    /// fail the scan.
    /// </summary>
    [Theory]
    [InlineData("recap", "cut")]
    [InlineData("recap", "hangs")]
    [InlineData("intervals", "cut")]
    [InlineData("intervals", "hangs")]
    public async Task Scans_RunInSoftwareWhenTheHardwareGatesCodecProbeFails(string scan, string failure)
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        scope.Config.ScanTimeoutSeconds = 2;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: failure == "cut" ? ProbePastTheCap : string.Empty, probeHangs: failure == "hangs");
        var logger = new ScanLogger();

        await RunScan(scope.CreateFFmpegService(logger, NvencEncoding()), scan, FailedRunEpisode(), scope.Config);

        Assert.Single(logger.Processes, process => process.Contains("-frames:v 0", StringComparison.Ordinal));
        var run = Assert.Single(logger.Processes, process => !process.Contains("-frames:v 0", StringComparison.Ordinal));
        Assert.DoesNotContain("-hwaccel", run, StringComparison.Ordinal);
    }

    /// <summary>
    /// The keyframe scan needs the codec to read its pages at all, so with hardware decode on, a
    /// codec probe cut at its cap still fails the scan, after one probe, and caches nothing.
    /// </summary>
    [Fact]
    public async Task KeyframeScan_StillFailsWhenTheCodecProbeFailsUnderHardwareDecode()
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(PageLog(1000), Frame, probe: ProbePastTheCap);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();

        await Assert.ThrowsAsync<InvalidDataException>(() => scope.CreateFFmpegService(logger, NvencEncoding()).ScanKeyframesAsync(episode, scope.Config));

        Assert.Single(logger.Processes, process => process.Contains("-frames:v 0", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Processes, process => process.Contains("rawvideo", StringComparison.Ordinal));
        Assert.False(scope.CacheService.TryRead<KeyframePage>(episode.EpisodeId, AnalysisMode.Credits, CacheEntryType.KeyframePage, 5, 0, scope.Config, out _));
    }

    /// <summary>
    /// A hardware decode whose device cannot be opened exits before the first frame. The scan runs
    /// again in software and caches the frames a software scan finds, not the failed run's empty
    /// output. Linux only: no other platform takes the VAAPI method, and there the missing device
    /// fails before any decode starts.
    /// </summary>
    [FactLinuxFFmpegTests]
    public async Task RecapBlackFrameScan_FallsBackToSoftwareWhenTheDeviceIsMissing()
    {
        var range = new TimeRange(0, 4);
        BlackFrame[] software;
        using (var scope = new CachingPluginScope())
        {
            software = await scope.CreateFFmpegService().DetectBlackFramesAsync(FfmpegTestHelpers.QueueFile("video/credits.mp4"), range, 0, AnalysisMode.Recap, scope.Config);
        }

        using (var scope = new CachingPluginScope())
        {
            scope.Config.UseHardwareDecoding = true;
            var episode = FfmpegTestHelpers.QueueFile("video/credits.mp4");
            var logger = new ScanLogger();
            var encoding = new EncodingOptions { HardwareAccelerationType = HardwareAccelerationType.vaapi, VaapiDevice = "/dev/dri/renderD199", HardwareDecodingCodecs = ["h264"] };
            var service = scope.CreateFFmpegService(logger, encoding);

            var hardware = await service.DetectBlackFramesAsync(episode, range, 0, AnalysisMode.Recap, scope.Config);
            var before = logger.Processes.Count;
            var cached = await service.DetectBlackFramesAsync(episode, range, 0, AnalysisMode.Recap, scope.Config);

            Assert.Equal(software, hardware);
            Assert.Equal(software, cached);
            Assert.Equal(before, logger.Processes.Count);
            Assert.Collection(
                logger.Processes.Where(process => process.Contains("blackframe", StringComparison.Ordinal)),
                first => Assert.Contains("-hwaccel vaapi -hwaccel_device /dev/dri/renderD199", first, StringComparison.Ordinal),
                retry => Assert.DoesNotContain("-hwaccel", retry, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// With the setting on but no hardware method under Jellyfin's acceleration type, a recap scan
    /// starts no codec probe: only the scan itself runs.
    /// </summary>
    [Fact]
    public async Task RecapBlackFrameScan_ProbesNothingWithoutAHardwareMethod()
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: ProbeLog("h264", "yuv420p"));
        var logger = new ScanLogger();
        var rkmpp = new EncodingOptions { HardwareAccelerationType = HardwareAccelerationType.rkmpp, HardwareDecodingCodecs = ["h264"] };

        await scope.CreateFFmpegService(logger, rkmpp).DetectBlackFramesAsync(FailedRunEpisode(), new TimeRange(0, 30), 0, AnalysisMode.Recap, scope.Config);

        Assert.Contains("blackframe", Assert.Single(logger.Processes), StringComparison.Ordinal);
    }

    /// <summary>
    /// A hardware run that exits 0 is the scan: its page is used and cached, and no software run
    /// starts.
    /// </summary>
    [Fact]
    public async Task KeyframeScan_UsesAndCachesASuccessfulHardwareRun()
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(PageLog(1000), Frame, probe: ProbeLog("h264", "yuv420p"), hardwareLog: PageLog(2000), hardwareFrames: Frame, hardwareExitCode: 0);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger, NvencEncoding());

        var pages = await service.ScanKeyframesAsync(episode, scope.Config);
        var cached = await service.ScanKeyframesAsync(episode, scope.Config);

        Assert.Equal(2.0, Assert.Single(pages).Time);
        Assert.Equal(pages, cached);
        Assert.Contains("-hwaccel cuda -xerror ", Assert.Single(logger.Processes, process => process.Contains("rawvideo", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    /// <summary>
    /// A hardware run that exits nonzero, hangs past the scan timeout, or exits 0 after ending a
    /// frame early, is thrown away with the page it wrote, and the scan decodes once more in
    /// software. Only the software page is cached, so the second scan reads it without starting
    /// ffmpeg.
    /// </summary>
    [Theory]
    [InlineData("exits 1")]
    [InlineData("hangs")]
    [InlineData("ends a frame early")]
    public async Task KeyframeScan_DecodesInSoftwareAfterAFailedHardwareRun(string failure)
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        scope.Config.ScanTimeoutSeconds = 2;
        using var ffmpeg = new FakeFfmpegScript(
            PageLog(1000),
            Frame,
            probe: ProbeLog("h264", "yuv420p"),
            hardwareLog: PageLog(2000),
            hardwareFrames: failure == "ends a frame early" ? Frame[..6] : Frame,
            hardwareHangs: failure == "hangs",
            hardwareExitCode: failure == "ends a frame early" ? 0 : 1);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger, NvencEncoding());

        var pages = await service.ScanKeyframesAsync(episode, scope.Config);
        var cached = await service.ScanKeyframesAsync(episode, scope.Config);

        Assert.Equal(1.0, Assert.Single(pages).Time);
        Assert.Equal(pages, cached);
        Assert.Collection(
            logger.Processes.Where(process => process.Contains("rawvideo", StringComparison.Ordinal)),
            hardware => Assert.Contains("-hwaccel cuda -xerror ", hardware, StringComparison.Ordinal),
            software => Assert.DoesNotContain("-hwaccel", software, StringComparison.Ordinal));
    }

    /// <summary>
    /// The recap black-frame scan follows the same rule: the frame of the failed hardware run is
    /// dropped, and the software run's frame is used and cached even though it exits nonzero.
    /// </summary>
    [Fact]
    public async Task RecapBlackFrameScan_DecodesInSoftwareAfterAFailedHardwareRun()
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(BlackFrameLog("1.000000"), [], probe: ProbeLog("hevc", "yuv420p"), hardwareLog: BlackFrameLog("2.000000"));
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger, NvencEncoding());

        var frames = await service.DetectBlackFramesAsync(episode, new TimeRange(0, 30), 0, AnalysisMode.Recap, scope.Config);
        var cached = await service.DetectBlackFramesAsync(episode, new TimeRange(0, 30), 0, AnalysisMode.Recap, scope.Config);

        Assert.Equal(1.0, Assert.Single(frames).Time);
        Assert.Equal(frames, cached);
        Assert.Collection(
            logger.Processes.Where(process => process.Contains("blackframe", StringComparison.Ordinal)),
            hardware => Assert.Contains("-hwaccel cuda -xerror ", hardware, StringComparison.Ordinal),
            software => Assert.DoesNotContain("-hwaccel", software, StringComparison.Ordinal));
    }

    /// <summary>
    /// Hardware returns a 10-bit 4:2:0 frame as p010, which a plain conversion to yuv420p dithers
    /// unlike software's yuv420p10le, so a hardware run on such a source converts through
    /// yuv420p10le first. Other sources, and every software run, convert directly.
    /// </summary>
    [Theory]
    [InlineData("yuv420p10le", "-vf format=yuv420p10le,format=yuv420p,sidedata=mode=delete,showinfo")]
    [InlineData("yuv420p", "-vf format=yuv420p,sidedata=mode=delete,showinfo")]
    public async Task KeyframeScan_ConvertsA10BitHardwareFrameThrough10BitFirst(string pixelFormat, string hardwareFilters)
    {
        using var scope = new CachingPluginScope();
        scope.Config.UseHardwareDecoding = true;
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: ProbeLog("hevc", pixelFormat));
        var logger = new ScanLogger();

        await scope.CreateFFmpegService(logger, NvencEncoding()).ScanKeyframesAsync(FailedRunEpisode(), scope.Config);

        Assert.Collection(
            logger.Processes.Where(process => process.Contains("rawvideo", StringComparison.Ordinal)),
            hardware => Assert.Contains(hardwareFilters, hardware, StringComparison.Ordinal),
            software => Assert.Contains("-vf format=yuv420p,sidedata=mode=delete,showinfo", software, StringComparison.Ordinal));
    }

    /// <summary>
    /// ffmpeg leaves showinfo's context off a header that follows the HEVC decoder's unfinished line
    /// about Dolby Vision metadata, so its frame arrives unannounced. The scan runs again with that
    /// metadata taken out. Other codecs never carry it, so their scan fails at once.
    /// </summary>
    [Theory]
    [InlineData("hevc", 2)]
    [InlineData("h264", 1)]
    public async Task KeyframeScan_RunsHevcAgainWithoutDolbyVisionMetadataWhenAHeaderIsLost(string codec, int expectedRuns)
    {
        using var scope = new CachingPluginScope();
        var log = PageLog(0).Replace("[showinfo@TOKEN @ 0x1] n:", "[hevc @ 0x1] Unexpected RPU formatn:", StringComparison.Ordinal);
        using var ffmpeg = new FakeFfmpegScript(log, Frame, probe: ProbeLog(codec, "yuv420p10le"));
        var logger = new ScanLogger();

        await Assert.ThrowsAsync<InvalidDataException>(() => scope.CreateFFmpegService(logger).ScanKeyframesAsync(FailedRunEpisode(), scope.Config));

        string[] runs = [.. logger.Processes.Where(process => process.Contains("rawvideo", StringComparison.Ordinal))];
        Assert.Equal(expectedRuns, runs.Length);
        Assert.DoesNotContain("-bsf:v", runs[0], StringComparison.Ordinal);
        Assert.All(runs.Skip(1), run => Assert.Contains("-bsf:v filter_units=remove_types=62", run, StringComparison.Ordinal));
    }

    /// <summary>
    /// The pages of the run without Dolby Vision metadata are the scan's result, and they are cached,
    /// so the next scan of the episode decodes nothing.
    /// </summary>
    [Fact]
    public async Task KeyframeScan_CachesThePagesOfTheRunWithoutDolbyVisionMetadata()
    {
        using var scope = new CachingPluginScope();
        var log = PageLog(1000).Replace("[showinfo@TOKEN @ 0x1] n:", "[hevc @ 0x1] Unexpected RPU formatn:", StringComparison.Ordinal);
        using var ffmpeg = new FakeFfmpegScript(log, Frame, probe: ProbeLog("hevc", "yuv420p10le"), filteredLog: PageLog(2000), filteredFrames: Frame);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        var pages = await service.ScanKeyframesAsync(episode, scope.Config);
        var cached = await service.ScanKeyframesAsync(episode, scope.Config);

        Assert.Equal(2.0, Assert.Single(pages).Time);
        Assert.Equal(pages, cached);
        Assert.Equal(2, logger.Processes.Count(process => process.Contains("rawvideo", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A run without Dolby Vision metadata that fails before its first frame leaves the scan failed,
    /// so nothing is cached and the next scan decodes again.
    /// </summary>
    [Fact]
    public async Task KeyframeScan_CachesNothingWhenTheRunWithoutDolbyVisionMetadataDecodesNothing()
    {
        using var scope = new CachingPluginScope();
        var log = PageLog(0).Replace("[showinfo@TOKEN @ 0x1] n:", "[hevc @ 0x1] Unexpected RPU formatn:", StringComparison.Ordinal);
        using var ffmpeg = new FakeFfmpegScript(log, Frame, probe: ProbeLog("hevc", "yuv420p10le"), filteredLog: string.Empty);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ScanKeyframesAsync(episode, scope.Config));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ScanKeyframesAsync(episode, scope.Config));

        Assert.Equal(4, logger.Processes.Count(process => process.Contains("rawvideo", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Fingerprinting from 0 omits <c>-ss</c> so ffmpeg reads from the first audio packet instead of
    /// seeking to the first video keyframe; non-zero starts keep <c>-ss</c>.
    /// </summary>
    [Theory]
    [InlineData(AnalysisMode.Introduction, 0.0, 30.0, false)]
    [InlineData(AnalysisMode.Credits, 100.0, 200.0, true)]
    public async Task FingerprintAsync_OmitsSeekOnlyWhenStartingAtZero(AnalysisMode mode, double start, double end, bool expectsSeek)
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [1, 2, 3, 4]);
        var logger = new ScanLogger();
        var episode = new QueuedEpisode
        {
            EpisodeId = Guid.NewGuid(),
            Path = "episode.mkv",
            Duration = 300,
            IntroFingerprintEnd = mode == AnalysisMode.Introduction ? end : 60,
            CreditsFingerprintStart = mode == AnalysisMode.Credits ? start : 100,
            CreditsFingerprintEnd = mode == AnalysisMode.Credits ? end : 200,
        };

        await scope.CreateFFmpegService(logger).FingerprintAsync(episode, mode);

        var run = Assert.Single(logger.Processes, process => process.Contains("chromaprint", StringComparison.Ordinal));
        if (expectsSeek)
        {
            Assert.Contains($"-ss {start.ToString(System.Globalization.CultureInfo.InvariantCulture)} -i ", run, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotMatch(@"(?:^|\s)-ss(?:\s|=|$)", run);
        }
    }

    /// <summary>
    /// Video scans pass <c>-nostats</c> and <c>-export_side_data film_grain</c>; the keyframe scans
    /// also drop frame side data before <c>showinfo</c> logs. Info queries omit <c>-nostats</c>.
    /// </summary>
    [Theory]
    [InlineData("keyframes", true)]
    [InlineData("recap", false)]
    [InlineData("intervals", false)]
    [InlineData("legacy", false)]
    [InlineData("keyframe times", true)]
    [InlineData("cut", false)]
    public async Task VideoScans_PassNostatsAndSkipFilmGrain(string scan, bool expectsSideDataDelete)
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript(string.Empty, [], probe: ProbeLog("h264", "yuv420p"));
        var logger = new ScanLogger();

        await RunScan(scope.CreateFFmpegService(logger), scan, FailedRunEpisode(), scope.Config);

        var run = Assert.Single(logger.Processes, process => !process.Contains("-frames:v 0", StringComparison.Ordinal));
        Assert.Contains("-nostats", run, StringComparison.Ordinal);
        Assert.Contains("-export_side_data film_grain", run, StringComparison.Ordinal);
        if (expectsSideDataDelete)
        {
            Assert.Contains("sidedata=mode=delete,showinfo", run, StringComparison.Ordinal);
        }
    }

    [FactSkipFFmpegTests]
    public async Task VersionProbe_OmitsNostats()
    {
        using var scope = new CachingPluginScope();
        var logger = new ScanLogger();

        Assert.True(await scope.CreateFFmpegService(logger).CheckFFmpegVersionAsync());
        Assert.NotEmpty(logger.Processes);
        Assert.All(logger.Processes, process => Assert.DoesNotContain("-nostats", process, StringComparison.Ordinal));
    }

    /// <summary>
    /// A demux error on standard error fails the scan and caches nothing even when ffmpeg exits 0,
    /// without triggering the HEVC Dolby Vision retry.
    /// </summary>
    [Fact]
    public async Task KeyframeScan_DemuxErrorFailsAndCachesNothing()
    {
        using var scope = new CachingPluginScope();
        var log = PageLog(1000) + "[in#0 @ 0x1] Error during demuxing: I/O error\n";
        using var ffmpeg = new FakeFfmpegScript(log, Frame, probe: ProbeLog("hevc", "yuv420p10le"), exitCode: 0);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        await Assert.ThrowsAsync<IOException>(() => service.ScanKeyframesAsync(episode, scope.Config));
        await Assert.ThrowsAsync<IOException>(() => service.ScanKeyframesAsync(episode, scope.Config));

        Assert.Equal(2, logger.Processes.Count(process => process.Contains("rawvideo", StringComparison.Ordinal)));
        Assert.DoesNotContain(logger.Processes, process => process.Contains("-bsf:v", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CachedScan_DemuxErrorFailsAndCachesNothing()
    {
        using var scope = new CachingPluginScope();
        const string Log = "[silencedetect @ 0x1] silence_start: 1.0\n[silencedetect @ 0x1] silence_end: 2.0\n[in#0 @ 0x1] Error during demuxing: I/O error\n";
        using var ffmpeg = new FakeFfmpegScript(Log, [], exitCode: 0);
        var episode = FailedRunEpisode();
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        await Assert.ThrowsAsync<IOException>(() => service.DetectSilenceAsync(episode, new TimeRange(0, 30), AnalysisMode.Introduction, scope.Config));
        await Assert.ThrowsAsync<IOException>(() => service.DetectSilenceAsync(episode, new TimeRange(0, 30), AnalysisMode.Introduction, scope.Config));

        Assert.Equal(2, logger.Processes.Count(process => process.Contains("silencedetect", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FingerprintAsync_DemuxErrorThrowsFingerprintExceptionAndCachesNothing()
    {
        using var scope = new CachingPluginScope();
        using var ffmpeg = new FakeFfmpegScript("[in#0 @ 0x1] Error during demuxing: I/O error\n", [1, 2, 3, 4], exitCode: 0);
        var episode = new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = "episode.mkv", Duration = 300, IntroFingerprintEnd = 60 };
        var logger = new ScanLogger();
        var service = scope.CreateFFmpegService(logger);

        await Assert.ThrowsAsync<FingerprintException>(() => service.FingerprintAsync(episode, AnalysisMode.Introduction));
        await Assert.ThrowsAsync<FingerprintException>(() => service.FingerprintAsync(episode, AnalysisMode.Introduction));

        Assert.Equal(2, logger.Processes.Count(process => process.Contains("chromaprint", StringComparison.Ordinal)));
    }

    private static QueuedEpisode FailedRunEpisode() => new() { EpisodeId = Guid.NewGuid(), Path = "episode.mkv", Duration = 330, CreditsFingerprintStart = 5, CreditsFingerprintEnd = 35 };

    private static Task RunScan(FFmpegService service, string scan, QueuedEpisode episode, PluginConfiguration config) => scan switch
    {
        "keyframes" => service.ScanKeyframesAsync(episode, config),
        "recap" => service.DetectBlackFramesAsync(episode, new TimeRange(0, 30), 0, AnalysisMode.Recap, config),
        "intervals" => service.DetectBlackIntervalsAsync(episode, new TimeRange(5, 35), 85, config),
        "legacy" => service.DetectBlackFramesAsync(episode, new TimeRange(5, 35), 85, AnalysisMode.Credits, config),
        "keyframe times" => service.DetectKeyFramesAsync(episode, new TimeRange(5, 35), AnalysisMode.Credits, config),
        "cut" => service.DecodeCutWindowAsync(episode, new TimeRange(5, 10)),
        _ => service.DetectSilenceAsync(episode, new TimeRange(0, 30), AnalysisMode.Introduction, config),
    };

    // Past the probe's 1 MiB capture, with no stream mapping before the cut.
    private static string ProbePastTheCap => string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 12000));

    // A server whose playback decodes H.264 and HEVC through NVENC, which scans take as CUDA on
    // every platform the tests run on. The fake ffmpeg below only reads the arguments, so no test
    // decodes on a GPU.
    private static EncodingOptions NvencEncoding() => new() { HardwareAccelerationType = HardwareAccelerationType.nvenc, HardwareDecodingCodecs = ["h264", "hevc"] };

    // The input dump and stream mapping of the codec probe on a file with one video stream.
    private static string ProbeLog(string codec, string pixelFormat) => $"""
        Input #0, matroska,webm, from 'episode.mkv':
          Stream #0:0: Video: {codec} (Main), {pixelFormat}(tv, progressive), 4x2, 25 fps, 25 tbr, 1k tbn
        Stream mapping:
          Stream #0:0 -> #0:0 ({codec} (native) -> wrapped_avframe (native))

        """;

    // The showinfo header of one 4x2 keyframe at pts milliseconds, and the frame it announces.
    private static string PageLog(int pts) => $"[showinfo@TOKEN @ 0x1] config in time_base: 1/1000, frame_rate: 25/1\n[showinfo@TOKEN @ 0x1] n:   0 pts:   {pts} pts_time:{pts / 1000} fmt:yuv420p cl:left sar:1/1 s:4x2 i:P iskey:1 type:I \n";

    private static byte[] Frame => [.. Enumerable.Repeat((byte)16, 8), .. Enumerable.Repeat((byte)128, 4)];

    // blackframe's line for one black frame at time t.
    private static string BlackFrameLog(string time) => $"[blackframe@TOKEN @ 0x1] frame:0 pblack:100 pts:1 t:{time} type:I last_keyframe:0\n";

    // A 6 s VP9 mkv with a keyframe every 2 s and tagCount global tags of 100 bytes each.
    private static async Task<string> CreateTaggedVp9Async(int tagCount)
    {
        var path = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + "-vp9.mkv");
        var metadataPath = Path.ChangeExtension(path, ".txt");
        File.WriteAllLines(metadataPath, [";FFMETADATA1", .. Enumerable.Range(0, tagCount).Select(i => $"k{i}={new string('x', 100)}")]);
        try
        {
            await new FFmpegProcessRunner(NullLogger.Instance).RunAsync(
                "ffmpeg",
                [
                    "-y", "-v", "error",
                    "-f", "lavfi", "-i", "testsrc2=s=32x32:r=25:d=6",
                    "-f", "ffmetadata", "-i", metadataPath,
                    "-map", "0", "-map_metadata", "1",
                    "-c:v", "libvpx-vp9", "-g", "50", "-keyint_min", "50", "-deadline", "realtime",
                    path,
                ]);
        }
        finally
        {
            File.Delete(metadataPath);
        }

        return path;
    }

    // Stands in for ffmpeg in the scoped plugin, for the ways a real one fails that no file provokes.
    // The codec probe logs probe, which by default names no video stream, and exits 0, or first
    // sleeps for 20 s when probeHangs. A hardware run writes hardwareLog and hardwareFrames, then
    // exits hardwareExitCode, or first sleeps for 20 s when hardwareHangs. When filteredLog is
    // set, a run with -bsf:v writes filteredLog and filteredFrames, then exits 0, or 8 when
    // filteredFrames is not set. Any other run writes the
    // log, then the frames, then exits with exitCode (3 by default), or first sleeps for 20 s when it hangs. TOKEN in a log
    // stands for the token of the filter instance in the run's arguments, showinfo@token or
    // blackframe@token.
    private sealed class FakeFfmpegScript : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("IntroSkipper.Tests.");

        public FakeFfmpegScript(string log, byte[] frames, bool hangs = false, string probe = "", string hardwareLog = "", byte[]? hardwareFrames = null, bool hardwareHangs = false, int hardwareExitCode = 1, bool probeHangs = false, string? filteredLog = null, byte[]? filteredFrames = null, int exitCode = 3, bool exactShowinfoToken = false)
        {
            var logPath = Write("log", log);
            var framesPath = Write("frames", frames);
            var probePath = Write("probe", probe);
            var hardwareLogPath = Write("hardware-log", hardwareLog);
            var hardwareFramesPath = Write("hardware-frames", hardwareFrames ?? []);
            var filteredLogPath = Write("filtered-log", filteredLog ?? string.Empty);
            var filteredFramesPath = Write("filtered-frames", filteredFrames ?? []);
            var filteredExitCode = filteredFrames is null ? 8 : 0;

            var script = Path.Join(_directory.FullName, OperatingSystem.IsWindows() ? "ffmpeg.cmd" : "ffmpeg");
            if (OperatingSystem.IsWindows())
            {
                const string Sleep = "ping -n 21 127.0.0.1 >nul";
                static string Log(string path) => $"(for /f \"usebackq delims=\" %%l in (\"{path}\") do (set \"line=%%l\" & echo !line:TOKEN=%token%!)) 1>&2";
                File.WriteAllLines(script, [
                    "@echo off",
                    "setlocal enabledelayedexpansion",
                    $"echo %* | findstr /c:\"-frames:v 0\" >nul && (type \"{probePath}\" 1>&2 {(probeHangs ? "& " + Sleep + " " : string.Empty)}& exit /b 0)",
                    "set \"token=%*\"",
                    "set \"token=!token:*showinfo@=!\"",
                    "set \"token=!token:*blackframe@=!\"",
                    exactShowinfoToken
                        ? "for /f \"tokens=1 delims= \" %%t in (\"!token!\") do set \"token=%%t\""
                        : "for /f \"delims==\" %%t in (\"!token!\") do set \"token=%%t\"",
                    $"echo %* | findstr /c:\"-hwaccel\" >nul && ({Log(hardwareLogPath)} & type \"{hardwareFramesPath}\" {(hardwareHangs ? "& " + Sleep + " " : string.Empty)}& exit /b {hardwareExitCode})",
                    .. filteredLog is null ? Array.Empty<string>() : [$"echo %* | findstr /c:\"-bsf:v\" >nul && ({Log(filteredLogPath)} & type \"{filteredFramesPath}\" & exit /b {filteredExitCode})"],
                    Log(logPath),
                    $"type \"{framesPath}\"",
                    .. hangs ? [Sleep] : Array.Empty<string>(),
                    $"exit /b {exitCode}"]);
            }
            else
            {
                File.WriteAllLines(script, [
                    "#!/bin/sh",
                    $"case \"$*\" in *-frames:v*) cat '{probePath}' >&2; {(probeHangs ? "sleep 20; " : string.Empty)}exit 0 ;; esac",
                    @"token=$(printf '%s' ""$*"" | sed -n 's/.*showinfo@\([A-Za-z0-9]*\).*/\1/p;s/.*blackframe@\([A-Za-z0-9]*\).*/\1/p')",
                    $"case \"$*\" in *-hwaccel*) sed \"s/TOKEN/$token/g\" '{hardwareLogPath}' >&2; cat '{hardwareFramesPath}'; {(hardwareHangs ? "sleep 20; " : string.Empty)}exit {hardwareExitCode} ;; esac",
                    .. filteredLog is null ? Array.Empty<string>() : [$"case \"$*\" in *-bsf:v*) sed \"s/TOKEN/$token/g\" '{filteredLogPath}' >&2; cat '{filteredFramesPath}'; exit {filteredExitCode} ;; esac"],
                    $"sed \"s/TOKEN/$token/g\" '{logPath}' >&2",
                    $"cat '{framesPath}'",
                    .. hangs ? ["sleep 20"] : Array.Empty<string>(),
                    $"exit {exitCode}"]);
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            EntrypointTestHelpers.UseFFmpegAt(script);
        }

        public void Dispose() => _directory.Delete(recursive: true);

        private string Write(string name, string text)
        {
            var path = Path.Join(_directory.FullName, name);
            File.WriteAllText(path, text);
            return path;
        }

        private string Write(string name, byte[] bytes)
        {
            var path = Path.Join(_directory.FullName, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }
    }

    // Records the detection scans FFmpegService logs, and the processes its runner starts.
    private sealed class ScanLogger : ILogger<FFmpegService>
    {
        public List<string> Messages { get; } = [];

        public List<string> Processes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Debug)
            {
                return;
            }

            var message = formatter(state, exception);
            if (eventId.Name == "LogDetectionScan")
            {
                Messages.Add(message);
            }
            else if (message.StartsWith("Starting ffmpeg", StringComparison.Ordinal))
            {
                Processes.Add(message);
            }
        }
    }

    // Jellyfin's ffmpeg support list, for the hardware gate. Only SupportsHwaccel is called.
    private class FakeMediaEncoder : DispatchProxy
    {
        private string[] _supported = [];

        public static IMediaEncoder Create(string[] supported)
        {
            var proxy = Create<IMediaEncoder, FakeMediaEncoder>();
            ((FakeMediaEncoder)(object)proxy)._supported = supported;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IMediaEncoder.SupportsHwaccel)
                ? _supported.Contains((string)args![0]!)
                : throw new NotImplementedException(targetMethod?.Name);
    }

    // One session per transcoding info given, null being a session that plays directly. Only
    // Sessions is read.
    private class FakeSessionManager : DispatchProxy
    {
        private SessionInfo[] _sessions = [];

        public static ISessionManager Create(params TranscodingInfo?[] transcodes)
        {
            var proxy = Create<ISessionManager, FakeSessionManager>();
            ((FakeSessionManager)(object)proxy)._sessions = [.. transcodes.Select(transcode => new SessionInfo(proxy, NullLogger.Instance) { TranscodingInfo = transcode! })];
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == $"get_{nameof(ISessionManager.Sessions)}"
                ? _sessions
                : throw new NotImplementedException(targetMethod?.Name);
    }

    /// <summary>
    /// A plugin instance with fingerprint caching enabled over a fresh cache database,
    /// plus the cache facade and service the ffmpeg service reads through.
    /// </summary>
    private sealed class CachingPluginScope : IDisposable
    {
        private readonly EntrypointTestHelpers.PluginInstanceScope _inner;

        public CachingPluginScope()
        {
            _inner = EntrypointTestHelpers.CreatePluginScope(Config);
            CacheDatabase = DatabaseTestHelpers.CreateCacheDatabase(_inner.CacheDbPath);
            CacheService = new DetectionCacheService(NullLogger<DetectionCacheService>.Instance, CacheDatabase);
        }

        /// <summary>Gets the configuration the scope installs as the live one, for tests that seed and scan under one hash.</summary>
        public PluginConfiguration Config { get; } = new();

        public DetectionCacheDatabase CacheDatabase { get; }

        public DetectionCacheService CacheService { get; }

        public string CacheDbPath => _inner.CacheDbPath;

        public FFmpegService CreateFFmpegService(ILogger<FFmpegService>? logger = null, EncodingOptions? encoding = null, IMediaEncoder? mediaEncoder = null, ISessionManager? sessionManager = null)
            => new(logger ?? NullLogger<FFmpegService>.Instance, CacheService, null, null, encoding is null ? null : () => encoding, mediaEncoder, sessionManager);

        /// <summary>
        /// The hash a release without audio stream selection wrote on this configuration's
        /// Chromaprint rows.
        /// </summary>
        public string LegacyHash(AnalysisMode mode)
            => ConfigHasher.LegacyChromaprintCacheWithoutLanguage(Plugin.Instance!.Configuration, mode);

        /// <summary>
        /// Stores one raw cache row. Pass the bytes a read path expects (Brotli for
        /// payloads the service decompresses).
        /// </summary>
        public void SeedRow(Guid itemId, AnalysisMode mode, CacheEntryType type, byte[] data, double start = 0, double end = 0, string configHash = "")
            => CacheDatabase.Upsert(itemId, mode, type, start, end, data, configHash);

        public void Dispose() => _inner.Dispose();
    }
}
