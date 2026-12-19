// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-FileCopyrightText: 2026 rlauuzo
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
using IntroSkipper.FFmpeg;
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
    public async Task BudgetedLibraryPass_YieldsBetweenSeasons_AndGivesDueChangedItemsTheNextTurn()
    {
        await using var h = QueueHarness.Create();
        Plugin.Instance!.Configuration.AnalysisBudgetMinutes = 1;
        var secondEpisodeId = Guid.NewGuid();
        var secondSeasonId = Guid.NewGuid();
        var thirdEpisodeId = Guid.NewGuid();
        var thirdSeasonId = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(secondEpisodeId, h.SeriesId, secondSeasonId, path: h.MediaPath, episodeNumber: 1, seasonNumber: 2),
            JellyfinItems.Episode(thirdEpisodeId, h.SeriesId, thirdSeasonId, path: h.MediaPath, episodeNumber: 1, seasonNumber: 3)));

        var changedRequest = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = 0;
        h.VersionCheckOverride = () =>
        {
            switch (Interlocked.Increment(ref check))
            {
                case 1:
                    h.Record("library-slice-1");
                    h.Time.Advance(TimeSpan.FromMinutes(2));
                    changedRequest.TrySetResult(h.Queue.ItemChangedAsync(secondEpisodeId));
                    h.Time.Advance(AnalysisScheduler.QuietPeriod);
                    break;
                case 2:
                    h.Record("changed-items");
                    break;
                default:
                    h.Record($"library-slice-{check - 1}");
                    h.Time.Advance(TimeSpan.FromMinutes(2));
                    break;
            }

            return false;
        };

        await h.Queue.StartAsync(CancellationToken.None);
        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        var changed = await changedRequest.Task.WaitAsync(Timeout);
        await Task.WhenAll(library, changed).WaitAsync(Timeout);

        Assert.Equal(
            ["library-slice-1", "changed-items", "library-slice-2", "library-slice-3"],
            h.Events.Where(@event => @event != "analyze"));
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
        Assert.True(await h.IsAnalyzedAsync(secondSeasonId, secondEpisodeId));
        Assert.True(await h.IsAnalyzedAsync(thirdSeasonId, thirdEpisodeId));
    }

    [Fact]
    public async Task BudgetedLibraryPass_KeepsSeasonCheckpointForEachOwner()
    {
        await using var h = QueueHarness.Create();
        Plugin.Instance!.Configuration.AnalysisBudgetMinutes = 1;
        var secondSeriesId = Guid.NewGuid();
        var secondSeasonOneId = Guid.NewGuid();
        var secondEpisodeOneId = Guid.NewGuid();
        var secondSeasonTwoId = Guid.NewGuid();
        var secondEpisodeTwoId = Guid.NewGuid();
        var firstSeasonTwoId = Guid.NewGuid();
        var firstEpisodeTwoId = Guid.NewGuid();
        var firstSeasonThreeId = Guid.NewGuid();
        var firstEpisodeThreeId = Guid.NewGuid();
        h.Items.AddRange(JellyfinItems.WithParents(
            JellyfinItems.Episode(firstEpisodeTwoId, h.SeriesId, firstSeasonTwoId, path: h.MediaPath, episodeNumber: 1, seasonNumber: 2),
            JellyfinItems.Episode(firstEpisodeThreeId, h.SeriesId, firstSeasonThreeId, path: h.MediaPath, episodeNumber: 1, seasonNumber: 3),
            JellyfinItems.Episode(secondEpisodeOneId, secondSeriesId, secondSeasonOneId, path: h.MediaPath, episodeNumber: 1, seasonNumber: 1),
            JellyfinItems.Episode(secondEpisodeTwoId, secondSeriesId, secondSeasonTwoId, path: h.MediaPath, episodeNumber: 1, seasonNumber: 2)));

        var slices = 0;
        h.VersionCheckOverride = () =>
        {
            h.Record($"slice-{Interlocked.Increment(ref slices)}");
            h.Time.Advance(TimeSpan.FromMinutes(2));
            return false;
        };

        await h.Queue.StartAsync(CancellationToken.None);
        await h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(5, slices);
        Assert.True(await h.IsAnalyzedAsync(h.EpisodeId));
        Assert.True(await h.IsAnalyzedAsync(firstSeasonTwoId, firstEpisodeTwoId));
        Assert.True(await h.IsAnalyzedAsync(firstSeasonThreeId, firstEpisodeThreeId));
        Assert.True(await h.IsAnalyzedAsync(secondSeasonOneId, secondEpisodeOneId));
        Assert.True(await h.IsAnalyzedAsync(secondSeasonTwoId, secondEpisodeTwoId));
    }

    [Fact]
    public async Task LibraryPass_RejectsAnotherRequestWhileOneIsRunning()
    {
        await using var h = await QueueHarness.StartAsync(gated: true);
        var library = h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None);
        await h.Ffmpeg.Entered.Task.WaitAsync(Timeout);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => h.Queue.RunLibraryAsync(new RecordingProgress(), CancellationToken.None));

        h.Ffmpeg.Gate.SetResult();
        await library.WaitAsync(Timeout);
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
                    : [.. items.GetItemList(query!, false)],
                id => items.GetItemById(id));
            EntrypointTestHelpers.SetPrivateField(Plugin.Instance!, "_libraryManager", library);

            Ffmpeg = new GatedFfmpeg(gated, gatedCheckNumber)
            {
                VersionCheck = () =>
                {
                    if (VersionCheckOverride is { } versionCheckOverride)
                    {
                        return versionCheckOverride();
                    }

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
            Queue = EntrypointTestHelpers.CreateQueue(resolver, Ffmpeg, Segments.Database, _scope.CacheDbPath, Eraser, Time);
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

        public GatedFfmpeg Ffmpeg { get; }

        /// <summary>Gets or sets a per-test override for the FFmpeg version check.</summary>
        public Func<bool>? VersionCheckOverride { get; set; }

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

        public async Task<bool> IsAnalyzedAsync(Guid episodeId)
            => await IsAnalyzedAsync(SeasonId, episodeId);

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
