// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Configuration;
using IntroSkipper.Controllers;
using IntroSkipper.Data;
using IntroSkipper.FFmpeg;
using IntroSkipper.ScheduledTasks;
using IntroSkipper.SegmentChanges;
using IntroSkipper.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

/// <summary>
/// The analysis queue over the real analyzer, a fake library holding one season with one
/// episode on disk, and a fake clock. Every pass that analyzes something goes through the
/// ffmpeg stub's version check, which the harness can park on a gate to hold a pass in
/// flight; a completed pass leaves an analysis record for the episode. A manual scan checks
/// FFmpeg before its erase, which goes through a stub over the real eraser so a test can fail or park it.
/// </summary>
public sealed class TestAnalysisScheduler
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ChangedItem_RunsAfterTheQuietPeriod_AndANewChangeRestartsIt()
    {
        await using var h = await QueueHarness.StartAsync();

        var first = h.Queue.ItemChangedAsync(h.EpisodeId);
        h.Time.Advance(TimeSpan.FromSeconds(30));
        var second = h.Queue.ItemChangedAsync(h.EpisodeId);
        h.Time.Advance(TimeSpan.FromSeconds(40));

        // 70 s after the first change, 40 s after the second: the window slid.
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, h.Ffmpeg.VersionCheckCalls);

        h.Time.Advance(TimeSpan.FromSeconds(21));

        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
        Assert.Equal(1, h.Ffmpeg.VersionCheckCalls);
    }

    [Fact]
    public async Task ChangedItem_ThatWaitedBehindAPass_RunsAsSoonAsThePassEnds()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var scan = h.Scan();
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);

        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);
        h.Time.Advance(AnalysisScheduler.QuietPeriod + TimeSpan.FromSeconds(1));
        Assert.False(changed.IsCompleted);

        h.Ffmpeg.Gate.SetResult();

        await Task.WhenAll(scan, changed).WaitAsync(Timeout);
        Assert.Equal(2, h.Ffmpeg.VersionCheckCalls);
    }

    [Fact]
    public async Task ChangedItem_ArrivingDuringAPass_StillWaitsOutItsQuietPeriod()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var scan = h.Scan();
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);

        h.Time.Advance(AnalysisScheduler.QuietPeriod - TimeSpan.FromSeconds(1));
        Assert.False(changed.IsCompleted);

        h.Ffmpeg.Gate.SetResult();
        await scan.WaitAsync(Timeout);

        Assert.False(changed.IsCompleted);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        await changed.WaitAsync(Timeout);
    }

    [Fact]
    public async Task ManualScan_RunsAsItsOwnPassAheadOfALibraryPass_CheckingBeforeErasing()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);
        h.Time.Advance(AnalysisScheduler.QuietPeriod);
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);

        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        var scan = h.Scan();
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: true, ChangedItems: 0, ManualScans: 1, LibraryPending: true), h.Queue.Status);

        h.Ffmpeg.Gate.SetResult();

        await Task.WhenAll(changed, scan, library).WaitAsync(Timeout);
        Assert.Equal(["analyze", "analyze", "erase", "analyze"], h.Events);
    }

    [Fact]
    public async Task ManualScan_RepeatedWhileItsPassRuns_RunsAgainAfterIt()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var first = h.Scan();
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);

        // The running pass may already have taken its inventory, so the repeat is a
        // follow-up pass of its own; a third request joins that pending one.
        var repeat = h.Scan();
        var third = h.Scan();
        Assert.Equal(1, h.Queue.Status.ManualScans);
        Assert.Equal(new ManualScanStatus(Queued: true, Failed: false), h.Queue.ScanStatus(h.SeasonId));

        h.Ffmpeg.Gate.SetResult();

        await Task.WhenAll(first, repeat, third).WaitAsync(Timeout);
        Assert.Equal(["analyze", "erase", "analyze", "erase"], h.Events);
        Assert.Equal(new ManualScanStatus(Queued: false, Failed: false), h.Queue.ScanStatus(h.SeasonId));
    }

    [Fact]
    public async Task ManualScan_ResolvesTheSeasonWhenItsPassStarts()
    {
        await using var h = QueueHarness.Create();
        Assert.IsType<AcceptedResult>(h.Controller.ScanSeason(h.SeriesId, h.SeasonId));

        // An episode added to the season after the scan was requested, with a segment of
        // its own; a second request for the same season joins the pending scan.
        var added = JellyfinItems.Episode(Guid.NewGuid(), h.SeriesId, h.SeasonId, episodeNumber: 2, path: h.MediaPath);
        h.Items.Add(added);
        await h.Segments.Database.ReplaceAutoSegmentsAsync(added.Id, AnalysisMode.Introduction, [new Segment(added.Id, new TimeRange(10, 20))], SegmentSource.Chapter);
        Assert.IsType<AcceptedResult>(h.Controller.ScanSeason(h.SeriesId, h.SeasonId));
        Assert.Equal(1, h.Queue.Status.ManualScans);

        var drained = h.Drain();
        await h.Queue.StartAsync(CancellationToken.None);
        await drained.WaitAsync(Timeout);

        Assert.Empty(await h.Segments.Database.GetSegmentsAsync(added.Id));
        Assert.True(await h.IsAnalyzedAsync(added.Id));
    }

    [Fact]
    public async Task ManualScan_KeepsUserSegments_AndLeavesTheirModeSettled()
    {
        await using var h = await QueueHarness.StartAsync();
        var database = h.Segments.Database;
        await database.ReplaceAutoSegmentsAsync(h.EpisodeId, AnalysisMode.Introduction, [new Segment(h.EpisodeId, new TimeRange(10, 20))], SegmentSource.Chapter);
        var user = await database.SeedUserSegmentAsync(h.EpisodeId, AnalysisMode.Introduction, DatabaseTestHelpers.Ticks(100), DatabaseTestHelpers.Ticks(130));

        await h.Scan().WaitAsync(Timeout);

        // The erase took the automatic intro and kept the user's. The user segment settles
        // Introduction, the only mode the harness scans, so the pass records no analysis.
        Assert.Equal(user.Id, Assert.Single(await database.GetSegmentsAsync(h.EpisodeId, includeSuppressed: true)).Id);
        Assert.False(await h.IsAnalyzedAsync(h.EpisodeId));
    }

    [Fact]
    public async Task ManualScan_AnalyzesOptedOutSpecials_ThatALibraryPassSkips()
    {
        await using var h = await QueueHarness.StartAsync(seasonNumber: 0);

        await h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None).WaitAsync(Timeout);
        Assert.False(await h.IsAnalyzedAsync(h.EpisodeId));

        await h.Scan().WaitAsync(Timeout);
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
    }

    [Fact]
    public async Task ManualScan_OfASeasonThatNoLongerResolves_CompletesWithoutRunning()
    {
        await using var h = await QueueHarness.StartAsync();

        await h.Queue.ScanAsync(Guid.NewGuid()).WaitAsync(Timeout);

        Assert.Equal(0, h.Eraser.Erases);
        Assert.Equal(0, h.Ffmpeg.VersionCheckCalls);
    }

    [Fact]
    public async Task ManualScan_WhoseEraseFails_Faults_AndTheWorkerKeepsServing()
    {
        await using var h = await QueueHarness.StartAsync();
        var erases = 0;
        h.Eraser.OnErase = _ => ++erases == 1 ? throw new InvalidOperationException("erase failed") : Task.CompletedTask;

        var failed = h.Scan();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => failed.WaitAsync(Timeout));
        Assert.Equal("erase failed", exception.Message);

        // The check happened first, but nothing was analyzed over the records still in place,
        // and the failure is remembered for the dashboard until a scan of the key completes.
        Assert.Equal(1, h.Ffmpeg.VersionCheckCalls);
        Assert.Equal(new ManualScanStatus(Queued: false, Failed: true), h.Queue.ScanStatus(h.SeasonId));

        await h.Scan().WaitAsync(Timeout);
        Assert.Equal(new ManualScanStatus(Queued: false, Failed: false), h.Queue.ScanStatus(h.SeasonId));
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
    }

    [Fact]
    public async Task ManualScan_FollowUpQueuedBehindAFailingScan_ReportsItsOwnResult()
    {
        await using var h = await QueueHarness.StartAsync(gated: true, gatedCheckNumber: 2);
        var eraseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eraseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var erases = 0;
        h.Eraser.OnErase = async _ =>
        {
            if (++erases > 1)
            {
                return;
            }

            eraseEntered.SetResult();
            await eraseGate.Task;
            throw new InvalidOperationException("erase failed");
        };
        var failing = h.Scan();
        await eraseEntered.Task.WaitAsync(Timeout);
        var followUp = h.Scan();

        eraseGate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.WaitAsync(Timeout));

        // The follow-up is parked at its analysis; the failure stands until it completes.
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        Assert.Equal(new ManualScanStatus(Queued: true, Failed: true), h.Queue.ScanStatus(h.SeasonId));

        h.Ffmpeg.Gate.SetResult();
        await followUp.WaitAsync(Timeout);
        Assert.Equal(new ManualScanStatus(Queued: false, Failed: false), h.Queue.ScanStatus(h.SeasonId));
    }

    [Fact]
    public async Task ManualScan_WhoseSeasonFails_Faults()
    {
        await using var h = await QueueHarness.StartAsync();
        EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_chapterRepository", ChapterManagerStub.Throwing(new InvalidOperationException("chapter table unreadable")));

        var exception = await Assert.ThrowsAsync<AggregateException>(() => h.Scan().WaitAsync(Timeout));

        Assert.Equal("chapter table unreadable", Assert.Single(exception.InnerExceptions).Message);
        Assert.Equal(new ManualScanStatus(Queued: false, Failed: true), h.Queue.ScanStatus(h.SeasonId));
    }

    [Fact]
    public async Task ManualScan_WhoseSeriesFailsToResolveForItsAnalysis_Faults()
    {
        await using var h = await QueueHarness.StartAsync();

        // The erase runs after the scan resolved its season and before the analysis
        // resolves the series.
        h.Eraser.OnErase = _ =>
        {
            h.SeriesQueryFails = true;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<AggregateException>(() => h.Scan().WaitAsync(Timeout));

        Assert.Equal(new ManualScanStatus(Queued: false, Failed: true), h.Queue.ScanStatus(h.SeasonId));
    }

    [Fact]
    public async Task LibraryPass_WaitsForThePassInFlight_ReportsProgress_AndLeavesChangedItemsToTheirOwnPass()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var scan = h.Scan();
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);
        var progress = new RecordingProgress();

        var library = h.Queue.RunLibraryAsync(progress, CancellationToken.None);
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: true, ChangedItems: 1, ManualScans: 0, LibraryPending: true), h.Queue.Status);

        h.Ffmpeg.Gate.SetResult();

        await Task.WhenAll(scan, library).WaitAsync(Timeout);
        Assert.Contains(100, progress.Values);

        // The library pass covered the item but did not take its request: it still owes
        // its quiet period and then runs a pass of its own, which finds it analyzed.
        Assert.False(changed.IsCompleted);
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: false, ChangedItems: 1, ManualScans: 0, LibraryPending: false), h.Queue.Status);

        h.Time.Advance(AnalysisScheduler.QuietPeriod);

        await changed.WaitAsync(Timeout);
        Assert.Equal(3, h.Ffmpeg.VersionCheckCalls);
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: false, ChangedItems: 0, ManualScans: 0, LibraryPending: false), h.Queue.Status);
    }

    [Fact]
    public async Task LibraryPass_Cancellation_StopsOnlyThatPass()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        using var cancellation = new CancellationTokenSource();
        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), cancellation.Token);
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        var scan = h.Scan();

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.WaitAsync(Timeout));
        h.Ffmpeg.Gate.SetResult();
        await scan.WaitAsync(Timeout);
        Assert.Equal(2, h.Ffmpeg.VersionCheckCalls);
    }

    [Fact]
    public async Task LibraryPass_Cancellation_ReturnsOnceThePassHasStopped_AndLeavesPendingChangesAlone()
    {
        await using var h = QueueHarness.Create(gated: true);
        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);
        using var cancellation = new CancellationTokenSource();
        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), cancellation.Token);
        await h.Queue.StartAsync(CancellationToken.None);
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.WaitAsync(Timeout));

        // The caller returned after the pass stopped, not when it asked; the change is
        // still pending and still owes its quiet period from the change.
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: false, ChangedItems: 1, ManualScans: 0, LibraryPending: false), h.Queue.Status);
        Assert.False(changed.IsCompleted);

        h.Ffmpeg.Gate.SetResult();
        h.Time.Advance(TimeSpan.FromMinutes(2));

        await changed.WaitAsync(Timeout);
        Assert.Equal(2, h.Ffmpeg.VersionCheckCalls);
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
    }

    [Fact]
    public async Task LibraryRequest_CancelledWhileWaiting_IsWithdrawnAtOnce_AndARestartRuns()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var scan = h.Scan();
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        using var cancellation = new CancellationTokenSource();
        var first = h.Queue.RunLibraryAsync(new RecordingProgress(), cancellation.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None));

        await cancellation.CancelAsync();

        // Withdrawn while the scan still holds the worker, so the restart inherits nothing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        Assert.False(h.Queue.Status.LibraryPending);
        var restarted = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);

        h.Ffmpeg.Gate.SetResult();
        await Task.WhenAll(scan, restarted).WaitAsync(Timeout);
        Assert.Equal(2, h.Ffmpeg.VersionCheckCalls);
    }

    [Fact]
    public async Task LibraryPass_YieldsBetweenSeasonsForAManualScan_AndResumesRemainingSeasons()
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        Plugin.Instance.Configuration.UseEmbeddedChaptersForAnalysis = true;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        var season3Id = Guid.NewGuid();
        var episode3Id = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1),
            JellyfinItems.Episode(episode3Id, h.SeriesId, season3Id, path: h.MediaPath, seasonNumber: 3, episodeNumber: 1)));

        Task? manualScan = null;
        var probeCount = new ConcurrentDictionary<Guid, int>();
        h.Ffmpeg.OnEpisodeProbe = (episode, _) =>
        {
            var label = episode.EpisodeId == h.EpisodeId ? "ep1" : episode.EpisodeId == episode2Id ? "ep2" : "ep3";
            h.Record($"probe:{label}");
            probeCount.AddOrUpdate(episode.EpisodeId, 1, (_, count) => count + 1);
            if (episode.EpisodeId == h.EpisodeId && manualScan is null)
            {
                manualScan = h.Queue.ScanAsync(season3Id);
            }

            return Task.CompletedTask;
        };

        var progress = new RecordingProgress();
        var library = h.Queue.RunLibraryAsync(progress, CancellationToken.None);
        await library.WaitAsync(Timeout);
        Assert.NotNull(manualScan);
        await manualScan.WaitAsync(Timeout);

        var events = h.Events.ToList();
        var ep1Index = events.IndexOf("probe:ep1");
        var eraseIndex = events.IndexOf("erase");
        var ep2Index = events.IndexOf("probe:ep2");
        Assert.True(ep1Index >= 0 && eraseIndex > ep1Index && ep2Index > eraseIndex, string.Join(", ", events));
        Assert.Equal(1, probeCount[h.EpisodeId]);
        Assert.Equal(1, probeCount[episode2Id]);
        Assert.Equal(0, progress.Values[0]);
        Assert.Single(progress.Values, value => value == 100);
        Assert.Equal(100, progress.Values[^1]);
        Assert.True(await h.IsAnalyzedAsync(h.SeasonId, h.EpisodeId));
        Assert.True(await h.IsAnalyzedAsync(season2Id, episode2Id));
        Assert.True(await h.IsAnalyzedAsync(season3Id, episode3Id));
    }

    [Fact]
    public async Task LibraryPass_YieldsBetweenSeasonsForDueChangedItems_AndResumesRemainingSeasons()
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        Plugin.Instance.Configuration.UseEmbeddedChaptersForAnalysis = true;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        var changedSeriesId = Guid.NewGuid();
        var changedSeasonId = Guid.NewGuid();
        var changedEpisodeId = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1),
            JellyfinItems.Episode(changedEpisodeId, changedSeriesId, changedSeasonId, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1)));

        Task? changed = null;
        h.Ffmpeg.OnEpisodeProbe = (episode, _) =>
        {
            var label = episode.EpisodeId == h.EpisodeId ? "ep1"
                : episode.EpisodeId == episode2Id ? "ep2"
                : "changed";
            h.Record($"probe:{label}");
            if (episode.EpisodeId == h.EpisodeId && changed is null)
            {
                changed = h.Queue.ItemChangedAsync(changedEpisodeId);
                h.Time.Advance(AnalysisScheduler.QuietPeriod);
            }

            return Task.CompletedTask;
        };

        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        await library.WaitAsync(Timeout);
        Assert.NotNull(changed);
        await changed.WaitAsync(Timeout);

        var events = h.Events.ToList();
        var ep1Index = events.IndexOf("probe:ep1");
        var changedIndex = events.IndexOf("probe:changed");
        var ep2Index = events.IndexOf("probe:ep2");
        Assert.True(ep1Index >= 0 && changedIndex > ep1Index && ep2Index > changedIndex, string.Join(", ", events));
        Assert.True(await h.IsAnalyzedAsync(h.SeasonId, h.EpisodeId));
        Assert.True(await h.IsAnalyzedAsync(season2Id, episode2Id));
        Assert.True(await h.IsAnalyzedAsync(changedSeasonId, changedEpisodeId));
    }

    [Fact]
    public async Task LibraryPass_PreservesParallelismWhenYielding_AndDoesNotSkipOrRepeatInFlightSeasons()
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.MaxParallelism = 2;
        Plugin.Instance.Configuration.UseEmbeddedChaptersForAnalysis = true;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        var season3Id = Guid.NewGuid();
        var episode3Id = Guid.NewGuid();
        var series2Id = Guid.NewGuid();
        var season4Id = Guid.NewGuid();
        var episode4Id = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1),
            JellyfinItems.Episode(episode3Id, h.SeriesId, season3Id, path: h.MediaPath, seasonNumber: 3, episodeNumber: 1),
            JellyfinItems.Episode(episode4Id, series2Id, season4Id, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1)));

        var enteredCount = 0;
        var bothInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCount = new ConcurrentDictionary<Guid, int>();
        var progress = new RecordingProgress();

        h.Ffmpeg.OnEpisodeProbe = async (episode, ct) =>
        {
            var label = episode.EpisodeId == h.EpisodeId ? "ep1"
                : episode.EpisodeId == episode2Id ? "ep2"
                : episode.EpisodeId == episode3Id ? "ep3"
                : "ep4";
            h.Record($"probe:{label}");
            var seen = probeCount.AddOrUpdate(episode.EpisodeId, 1, (_, count) => count + 1);
            if (seen == 1 && (episode.EpisodeId == h.EpisodeId || episode.EpisodeId == episode2Id))
            {
                if (Interlocked.Increment(ref enteredCount) == 2)
                {
                    bothInFlight.TrySetResult();
                }

                await releaseInFlight.Task.WaitAsync(ct);
            }
        };

        var library = h.Queue.RunLibraryAsync(progress, CancellationToken.None);
        await bothInFlight.Task.WaitAsync(Timeout);

        // Both seasons 1 and 2 are executing concurrently inside a 3-season owner; progress must still be 0.
        Assert.Equal([0], progress.Values);
        var manualScan = h.Queue.ScanAsync(h.SeasonId);
        releaseInFlight.SetResult();

        await Task.WhenAll(library, manualScan).WaitAsync(Timeout);

        var events = h.Events.ToList();
        var eraseIndex = events.IndexOf("erase");
        var ep3Index = events.IndexOf("probe:ep3");
        var ep4Index = events.IndexOf("probe:ep4");
        Assert.True(eraseIndex >= 0 && ep3Index > eraseIndex && ep4Index > eraseIndex, string.Join(", ", events));
        // ep1 runs once in slice 1 and once in the manual scan; ep2, ep3, and ep4 run exactly once each.
        Assert.Equal(2, probeCount[h.EpisodeId]);
        Assert.Equal(1, probeCount[episode2Id]);
        Assert.Equal(1, probeCount[episode3Id]);
        Assert.Equal(1, probeCount[episode4Id]);
        Assert.Equal(100, progress.Values[^1]);
        for (var i = 1; i < progress.Values.Count; i++)
        {
            Assert.True(progress.Values[i] > progress.Values[i - 1], $"Progress did not strictly increase: {string.Join(", ", progress.Values)}");
        }
    }

    [Fact]
    public async Task LibraryPass_StoppedWhileYielded_CancelsWithRequestedToken()
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        Plugin.Instance.Configuration.UseEmbeddedChaptersForAnalysis = true;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1)));

        var eraseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eraseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Eraser.OnErase = async _ =>
        {
            eraseEntered.TrySetResult();
            await eraseGate.Task;
        };
        Task? scan = null;
        h.Ffmpeg.OnEpisodeProbe = (episode, _) =>
        {
            if (episode.EpisodeId == h.EpisodeId && scan is null)
            {
                scan = h.Queue.ScanAsync(season2Id);
            }

            return Task.CompletedTask;
        };

        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        await eraseEntered.Task.WaitAsync(Timeout);

        var stopTask = h.Queue.StopAsync(CancellationToken.None);
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.WaitAsync(Timeout));
        Assert.True(canceled.CancellationToken.IsCancellationRequested);
        Assert.False(h.Queue.Status.LibraryPending);

        eraseGate.SetResult();
        await stopTask.WaitAsync(Timeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan!.WaitAsync(Timeout));
    }

    [Fact]
    public async Task LibraryPass_ResumedSlice_PrunesRemovedOwners_KeepsProgressMonotonic_AndPreservesFingerprintWarnings()
    {
        WarningManager.ResetFingerprintFailures();
        try
        {
            await using var h = QueueHarness.Create();
            Plugin.Instance!.Configuration.MaxParallelism = 1;
            var series2Id = Guid.NewGuid();
            var season2Id = Guid.NewGuid();
            var episode2Id = Guid.NewGuid();
            var series3Id = Guid.NewGuid();
            var season3Id = Guid.NewGuid();
            var episode3Id = Guid.NewGuid();
            var series4Id = Guid.NewGuid();
            var season4Id = Guid.NewGuid();
            var episode4Id = Guid.NewGuid();
            h.Items.AddRange(JellyfinItems.WithParents(
                JellyfinItems.Episode(episode2Id, series2Id, season2Id, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1)));

            var attempted = new ConcurrentDictionary<Guid, byte>();
            var completed = new ConcurrentDictionary<Guid, byte>();
            var rawProgress = new RecordingProgress();
            var progress = new BaseItemAnalyzerTask.MonotonicProgress(rawProgress);

            Assert.False(await h.Analyzer.AnalyzeItemsSliceAsync(
                progress,
                CancellationToken.None,
                shouldYield: () => true,
                attemptedSeasons: attempted,
                completedOwners: completed));
            Assert.Contains(h.SeriesId, completed.Keys);
            Assert.Equal([0, 50], rawProgress.Values);

            WarningManager.RecordFingerprintFailure("slice-1 failure");

            // Remove the completed owner and add two new owners so owners.Count grows from 2 to 3.
            h.Items.RemoveAll(item => item.Id == h.SeriesId || item.Id == h.SeasonId || item.Id == h.EpisodeId);
            h.Items.AddRange(JellyfinItems.WithParents(
                JellyfinItems.Episode(episode3Id, series3Id, season3Id, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1),
                JellyfinItems.Episode(episode4Id, series4Id, season4Id, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1)));

            Assert.True(await h.Analyzer.AnalyzeItemsSliceAsync(
                progress,
                CancellationToken.None,
                shouldYield: () => false,
                attemptedSeasons: attempted,
                completedOwners: completed,
                resetFingerprintFailures: false));

            Assert.DoesNotContain(h.SeriesId, completed.Keys);
            Assert.Equal(["slice-1 failure"], WarningManager.GetFingerprintFailures().Failures);
            Assert.Equal(100, rawProgress.Values[^1]);
            for (var i = 1; i < rawProgress.Values.Count; i++)
            {
                Assert.True(rawProgress.Values[i] > rawProgress.Values[i - 1], $"Progress did not strictly increase: {string.Join(", ", rawProgress.Values)}");
            }
        }
        finally
        {
            WarningManager.ResetFingerprintFailures();
        }
    }

    [Fact]
    public async Task LibraryPass_RejectsAnotherRequestWhileRunningOrYielded()
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        Plugin.Instance.Configuration.UseEmbeddedChaptersForAnalysis = true;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1)));

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eraseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eraseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Eraser.OnErase = async _ =>
        {
            eraseEntered.TrySetResult();
            await eraseGate.Task;
        };
        h.Ffmpeg.OnEpisodeProbe = async (episode, ct) =>
        {
            if (episode.EpisodeId == h.EpisodeId)
            {
                firstEntered.TrySetResult();
                await firstGate.Task.WaitAsync(ct);
            }
        };

        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        await firstEntered.Task.WaitAsync(Timeout);

        // Rejected while running.
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None));

        var scan = h.Queue.ScanAsync(season2Id);
        firstGate.SetResult();
        await eraseEntered.Task.WaitAsync(Timeout);

        // Rejected while yielded behind the manual scan.
        Assert.True(h.Queue.Status.LibraryPending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None));

        eraseGate.SetResult();
        await Task.WhenAll(library, scan).WaitAsync(Timeout);
    }

    [Fact]
    public async Task LibraryPass_CancelledWhileYielded_CancelsAtOnceWithoutStoppingTheRunningPass()
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        Plugin.Instance.Configuration.UseEmbeddedChaptersForAnalysis = true;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1)));

        var eraseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eraseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Eraser.OnErase = async _ =>
        {
            eraseEntered.TrySetResult();
            await eraseGate.Task;
        };
        Task? scan = null;
        h.Ffmpeg.OnEpisodeProbe = (episode, _) =>
        {
            if (episode.EpisodeId == h.EpisodeId && scan is null)
            {
                scan = h.Queue.ScanAsync(season2Id);
            }

            return Task.CompletedTask;
        };

        using var cancellation = new CancellationTokenSource();
        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), cancellation.Token);
        await eraseEntered.Task.WaitAsync(Timeout);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.WaitAsync(Timeout));
        Assert.False(h.Queue.Status.LibraryPending);
        Assert.False(scan!.IsCompleted);

        var restarted = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        eraseGate.SetResult();
        await Task.WhenAll(scan, restarted).WaitAsync(Timeout);
        Assert.True(await h.IsAnalyzedAsync(h.SeasonId, h.EpisodeId));
        Assert.True(await h.IsAnalyzedAsync(season2Id, episode2Id));
    }

    [Fact]
    public async Task LibraryPass_MakesForwardProgressWhenDemandIsAlreadyPending()
    {
        await using var h = QueueHarness.Create();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(episode2Id, h.SeriesId, season2Id, path: h.MediaPath, seasonNumber: 2, episodeNumber: 1)));

        var attempted = new ConcurrentDictionary<Guid, byte>();
        var completed = new ConcurrentDictionary<Guid, byte>();
        var progress = new RecordingProgress();

        // Even with constant demand, each slice runs at least one season.
        Assert.False(await h.Analyzer.AnalyzeItemsSliceAsync(
            progress,
            CancellationToken.None,
            shouldYield: () => true,
            attemptedSeasons: attempted,
            completedOwners: completed));
        Assert.Single(attempted);
        Assert.DoesNotContain(100, progress.Values);

        // Slice 2 runs the final remaining season and completes.
        Assert.True(await h.Analyzer.AnalyzeItemsSliceAsync(
            progress,
            CancellationToken.None,
            shouldYield: () => true,
            attemptedSeasons: attempted,
            completedOwners: completed,
            resetFingerprintFailures: false));
        Assert.Equal(2, attempted.Count);
        Assert.Equal(100, progress.Values[^1]);
    }

    [Fact]
    public async Task LibraryPass_ReportsZeroInitially_AndSkipsUnresolvableOwnerOnResume()
    {
        await using var h = QueueHarness.Create();
        Plugin.Instance!.Configuration.MaxParallelism = 1;
        var failingSeriesId = Guid.NewGuid();
        var failingSeasonId = Guid.NewGuid();
        var failingEpisodeId = Guid.NewGuid();
        var series2Id = Guid.NewGuid();
        var season2Id = Guid.NewGuid();
        var episode2Id = Guid.NewGuid();
        var extra = JellyfinItems.WithParents(
            JellyfinItems.Episode(failingEpisodeId, failingSeriesId, failingSeasonId, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1),
            JellyfinItems.Episode(episode2Id, series2Id, season2Id, path: h.MediaPath, seasonNumber: 1, episodeNumber: 1));
        extra.OfType<Series>().Single(s => s.Id == failingSeriesId).Name = "0-Failing";
        extra.OfType<Series>().Single(s => s.Id == series2Id).Name = "2-Second";
        h.Items.OfType<Series>().Single(s => s.Id == h.SeriesId).Name = "1-First";
        h.Items.InsertRange(0, extra);

        var failingQueries = 0;
        h.SeriesQueryOverride = query =>
        {
            if (query?.AncestorIds is { Length: 1 } ids && ids[0] == failingSeriesId)
            {
                Interlocked.Increment(ref failingQueries);
                throw new InvalidOperationException("broken series");
            }

            return null;
        };

        var attempted = new ConcurrentDictionary<Guid, byte>();
        var completed = new ConcurrentDictionary<Guid, byte>();
        var progress = new RecordingProgress();

        // Slice 1 starts at 0%, skips the broken series (marking it complete), runs one valid
        // season, then yields before the second valid season.
        Assert.False(await h.Analyzer.AnalyzeItemsSliceAsync(
            progress,
            CancellationToken.None,
            shouldYield: () => true,
            attemptedSeasons: attempted,
            completedOwners: completed));
        Assert.Equal(0, progress.Values[0]);
        Assert.DoesNotContain(100, progress.Values);
        Assert.Contains(failingSeriesId, completed.Keys);
        Assert.Equal(1, failingQueries);

        // Slice 2 skips the already-completed broken series without querying it again.
        Assert.True(await h.Analyzer.AnalyzeItemsSliceAsync(
            progress,
            CancellationToken.None,
            shouldYield: () => false,
            attemptedSeasons: attempted,
            completedOwners: completed,
            resetFingerprintFailures: false));
        Assert.Equal(1, failingQueries);
        Assert.Equal(100, progress.Values[^1]);
    }

    [Fact]
    public async Task RepeatedRequests_MergeAndCompleteTogether()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var holding = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);

        var firstScan = h.Scan();
        var secondScan = h.Scan();
        var firstChange = h.Queue.ItemChangedAsync(h.EpisodeId);
        var secondChange = h.Queue.ItemChangedAsync(h.EpisodeId);
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: true, ChangedItems: 1, ManualScans: 1, LibraryPending: false), h.Queue.Status);

        h.Time.Advance(AnalysisScheduler.QuietPeriod);
        h.Ffmpeg.Gate.SetResult();

        await Task.WhenAll(holding, firstScan, secondScan, firstChange, secondChange).WaitAsync(Timeout);
        Assert.Equal(3, h.Ffmpeg.VersionCheckCalls);
    }

    [Fact]
    public async Task ThrowingPass_FaultsItsHandles_AndTheWorkerKeepsServing()
    {
        var calls = 0;
        await using var h = await QueueHarness.StartAsync(versionCheck: () => ++calls == 1 ? throw new InvalidOperationException("ffmpeg exploded") : false);

        var failed = h.Scan();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => failed.WaitAsync(Timeout));
        Assert.Equal("ffmpeg exploded", exception.Message);

        await h.Scan().WaitAsync(Timeout);
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
    }

    [Fact]
    public async Task Status_ReportsRunningForAPendingScan_NotForAQuietPeriod()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        Assert.Equal(new AnalysisSchedulerStatus(PassRunning: false, ChangedItems: 0, ManualScans: 0, LibraryPending: false), h.Queue.Status);

        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);
        Assert.False(h.Queue.Status.IsRunning);
        Assert.Equal(1, h.Queue.Status.ChangedItems);

        var scan = h.Scan();
        Assert.True(h.Queue.Status.IsRunning);
        Assert.True(h.Queue.ScanStatus(h.SeasonId).Queued);
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        Assert.True(h.Queue.Status.PassRunning);
        Assert.True(h.Queue.ScanStatus(h.SeasonId).Queued);

        h.Ffmpeg.Gate.SetResult();
        await scan.WaitAsync(Timeout);
        Assert.False(h.Queue.ScanStatus(h.SeasonId).Queued);
        h.Time.Advance(AnalysisScheduler.QuietPeriod);
        await changed.WaitAsync(Timeout);
        Assert.False(h.Queue.Status.IsRunning);
    }

    [Fact]
    public async Task Stop_CancelsThePassInFlight_AndDropsPendingRequests()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var scan = h.Scan();
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);
        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);

        await h.Queue.StopAsync(CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => changed.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Queue.ItemChangedAsync(h.EpisodeId));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None));
        Assert.False(await h.IsAnalyzedAsync(h.EpisodeId));
    }

    [Fact]
    public async Task Stop_WithAnExpiredHostDeadline_StillCancelsTheDroppedRequests()
    {
        await using var h = await QueueHarness.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The erase ignores cancellation, so the pass outlives the host's shutdown budget.
        h.Eraser.OnErase = async _ =>
        {
            entered.SetResult();
            await gate.Task;
        };
        var holding = h.Scan();
        await entered.Task.WaitAsync(Timeout);
        var changed = h.Queue.ItemChangedAsync(h.EpisodeId);
        var pendingScan = h.Queue.ScanAsync(Guid.NewGuid());
        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Queue.StopAsync(new CancellationToken(canceled: true)));

        // Every dropped handle settles while the pass still holds the worker.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => changed.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingScan.WaitAsync(Timeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => library.WaitAsync(Timeout));

        gate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => holding.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dashboard_UnsetPreviewChoice_FollowsTheOldSwitchUntilTheMigrationCompletes(bool migrated)
    {
        await using var h = await QueueHarness.StartAsync();
        Plugin.Instance!.Configuration.AnimePreviewFromCreditsEnd = true;
        h.Items.OfType<Series>().Single().Genres = ["Anime"];
        if (migrated)
        {
            await h.Segments.Database.CompletePreviewSettingMigrationAsync([]);
        }

        var shown = Assert.IsType<OkObjectResult>((await h.Controller.GetAnalysisOverrides(h.SeasonId)).Result);
        Assert.Equal(!migrated, Assert.IsType<AnalysisOverrides>(shown.Value).PreviewFromCreditsEnd);
    }

    // Parks every pass at its ffmpeg version check until the gate opens; a released gate
    // lets every later pass through.
    private sealed class GatedFfmpeg(bool gated, int gatedCheckNumber) : StubFFmpegService
    {
        private int _checkCount;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<QueuedEpisode, CancellationToken, Task>? OnEpisodeProbe { get; set; }

        public override async Task<ChapterInfo[]?> GetEmbeddedChaptersAsync(QueuedEpisode episode, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OnEpisodeProbe is { } onEpisodeProbe)
            {
                await onEpisodeProbe(episode, cancellationToken);
                return [];
            }

            return await base.GetEmbeddedChaptersAsync(episode, cancellationToken);
        }

        public override async Task<(bool Valid, FFmpegCheckResult Result)> CheckFFmpegVersionWithResultAsync(CancellationToken cancellationToken = default)
        {
            var result = await base.CheckFFmpegVersionWithResultAsync(cancellationToken);
            if (gated && Interlocked.Increment(ref _checkCount) == gatedCheckNumber)
            {
                Entered.TrySetResult();
                await Gate.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class QueueHarness : IAsyncDisposable
    {
        private readonly EntrypointTestHelpers.PluginInstanceScope _scope;
        private readonly List<string> _events = [];

        private QueueHarness(bool gated, Func<bool>? versionCheck, int seasonNumber, int gatedCheckNumber)
        {
            var config = new PluginConfiguration
            {
                ScanIntroduction = true,
                ScanCredits = false,
                ScanRecap = false,
                ScanPreview = false,
                ScanCommercial = false,
            };
            _scope = EntrypointTestHelpers.CreatePluginScope(config, []);
            MediaPath = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".mkv");
            File.WriteAllText(MediaPath, string.Empty);
            Items = [.. JellyfinItems.WithParents(JellyfinItems.Episode(EpisodeId, SeriesId, SeasonId, path: MediaPath, seasonNumber: seasonNumber))];
            List<VirtualFolderInfo> folders = [JellyfinItems.Folder("Shows")];
            var items = EntrypointTestHelpers.FakeLibraryManager.Create(folders, Items);
            var library = EntrypointTestHelpers.FakeLibraryManager.Create(
                folders,
                query => SeriesQueryFails && query?.AncestorIds is { Length: > 0 }
                    ? throw new InvalidOperationException("series query failed")
                    : [.. SeriesQueryOverride?.Invoke(query) ?? items.GetItemList(query!, false)],
                id => items.GetItemById(id));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", library);

            Ffmpeg = new GatedFfmpeg(gated, gatedCheckNumber)
            {
                VersionCheck = () =>
                {
                    Record("analyze");
                    return versionCheck is null ? false : versionCheck();
                },
            };
            var resolver = EntrypointTestHelpers.CreateSeasonResolver(library);
            Eraser = new StubSegmentEraser(new SegmentEraser(Segments.Database, DatabaseTestHelpers.CreateCacheDatabase(_scope.CacheDbPath), Segments.Change))
            {
                OnErase = _ =>
                {
                    Record("erase");
                    return Task.CompletedTask;
                },
            };
            Analyzer = new BaseItemAnalyzerTask(
                NullLoggerFactory.Instance,
                resolver,
                Ffmpeg,
                DatabaseTestHelpers.CreateCacheService(_scope.CacheDbPath),
                DatabaseTestHelpers.CreateCacheDatabase(_scope.CacheDbPath),
                Segments.Database);
            Queue = new AnalysisScheduler(Analyzer, resolver, Eraser, Time, NullLogger<AnalysisScheduler>.Instance);
            Controller = new VisualizationController(NullLogger<VisualizationController>.Instance, Segments.Change, Queue, resolver, Segments.Database, Eraser);
        }

        public Guid SeriesId { get; } = Guid.NewGuid();

        public Guid SeasonId { get; } = Guid.NewGuid();

        public Guid EpisodeId { get; } = Guid.NewGuid();

        public string MediaPath { get; }

        /// <summary>Gets the library's items; the fake reads this list live, so tests can add to it.</summary>
        public List<BaseItem> Items { get; }

        public FakeTimeProvider Time { get; } = new();

        /// <summary>Gets or sets a value indicating whether the library fails every query for a series' episodes.</summary>
        public bool SeriesQueryFails { get; set; }

        /// <summary>Gets or sets an optional hook overriding library item list queries; returning <see langword="null"/> delegates to the default fake list.</summary>
        public Func<InternalItemsQuery?, BaseItem[]?>? SeriesQueryOverride { get; set; }

        public BaseItemAnalyzerTask Analyzer { get; }

        public GatedFfmpeg Ffmpeg { get; }

        /// <summary>Gets the manual scan's eraser: counts erases and runs its hook, which records "erase" unless a test replaces it, before erasing for real.</summary>
        public StubSegmentEraser Eraser { get; }

        public SegmentChangeHarness Segments { get; } = new();

        public AnalysisScheduler Queue { get; }

        public VisualizationController Controller { get; }

        /// <summary>Gets the erases and pass starts in the order they happened.</summary>
        public IReadOnlyList<string> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public static QueueHarness Create(bool gated = false, Func<bool>? versionCheck = null, int seasonNumber = 1, int gatedCheckNumber = 1) => new(gated, versionCheck, seasonNumber, gatedCheckNumber);

        public static async Task<QueueHarness> StartAsync(bool gated = false, Func<bool>? versionCheck = null, int seasonNumber = 1, int gatedCheckNumber = 1)
        {
            var harness = Create(gated, versionCheck, seasonNumber, gatedCheckNumber);
            await harness.Queue.StartAsync(CancellationToken.None);
            return harness;
        }

        /// <summary>Queues a manual scan of the harness season.</summary>
        public Task Scan() => Queue.ScanAsync(SeasonId);

        /// <summary>Queues a scan of a season that does not exist: it completes at its turn without running, marking that everything queued before it has run.</summary>
        public Task Drain() => Queue.ScanAsync(Guid.NewGuid());

        public void Record(string @event)
        {
            lock (_events)
            {
                _events.Add(@event);
            }
        }

        public Task<bool> IsAnalyzedAsync(Guid episodeId)
            => IsAnalyzedAsync(SeasonId, episodeId);

        public async Task<bool> IsAnalyzedAsync(Guid seasonId, Guid episodeId)
        {
            var snapshot = await Segments.Database.GetSeasonQueueSnapshotAsync(seasonId, [episodeId]);
            return snapshot.AnalysisRecords.ContainsKey((episodeId, AnalysisMode.Introduction));
        }

        public async ValueTask DisposeAsync()
        {
            await Queue.StopAsync(CancellationToken.None);
            Queue.Dispose();
            Segments.Dispose();
            _scope.Dispose();
            File.Delete(MediaPath);
        }
    }
}
