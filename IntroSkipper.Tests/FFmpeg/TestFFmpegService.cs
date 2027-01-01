// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

/* These tests require that the host system has a version of FFmpeg installed
 * which supports both chromaprint and the "-fp_format raw" flag.
 */

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.FFmpeg;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IntroSkipper.Tests;

public class TestFFmpegService
{
    [Fact]
    public void ParseKeyFrames_UsesIntegerPtsAndRoundsUpToTheNextTick()
    {
        var filter = new FilterInstance("showinfo@token");
        const string Log = "[showinfo@token @ 0x1] config in time_base: 1/96000, frame_rate: 25/1\n"
            + "[showinfo@token @ 0x1] n: 0 pts: 8900888 pts_time:92.717583 fmt:yuv420p\n";
        var frames = FFmpegOutputParser.ParseKeyFrames(Log, filter, 4, 0);
        Assert.Equal([96.7175834], frames);
    }

    [Fact]
    public void ParseKeyFrames_ReconstructsTimestampForCoarseTimeBase()
    {
        var filter = new FilterInstance("showinfo@token");
        const string Log = "[showinfo@token @ 0x1] config in time_base: 1001/24000, frame_rate: 24000/1001\n"
            + "[showinfo@token @ 0x1] n: 0 pts: 0 pts_time:0 fmt:yuv420p\n";
        Assert.Equal([600.0160834], FFmpegOutputParser.ParseKeyFrames(Log, filter, 600, 0));
    }

    [Fact]
    public void ParseKeyFrames_ReconstructsTimestampWithOffGridFormatStartTime()
    {
        var filter = new FilterInstance("showinfo@token");
        const string Log = "[showinfo@token @ 0x1] config in time_base: 1/1000, frame_rate: 25/1\n"
            + "[showinfo@token @ 0x1] n: 0 pts: 0 pts_time:0 fmt:yuv420p\n";
        Assert.Equal([2.0005], FFmpegOutputParser.ParseKeyFrames(Log, filter, 2, 500));
    }

    [Fact]
    public void ParseKeyFrames_WithoutTimeBaseThrowsInsteadOfReturningAnEmptyScan()
    {
        var filter = new FilterInstance("showinfo@token");
        const string Log = "[showinfo@token @ 0x1] n: 0 pts: 8900888 pts_time:92.717583 fmt:yuv420p\n";
        Assert.Throws<InvalidDataException>(() => FFmpegOutputParser.ParseKeyFrames(Log, filter, 0, 0));
    }

    [Theory]
    [InlineData(0, Timeout.Infinite)]
    [InlineData(-5, Timeout.Infinite)]
    [InlineData(300, 300_000)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void ScanTimeoutMilliseconds_ZeroDisablesTheLimit(int seconds, int expectedMilliseconds)
    {
        Assert.Equal(expectedMilliseconds, FFmpegService.ScanTimeoutMilliseconds(seconds));
    }

    [Fact]
    public async Task RunCapturedAsync_DetectsDemuxErrorAcrossReadSeamAndThrowsFromRunAsync()
    {
        // Place "Error during demuxing: " right across a 64 KiB boundary so a single-buffer scan
        // would miss it.
        var stderrFile = Path.Join(Path.GetTempPath(), "IntroSkipper.Tests." + Guid.NewGuid().ToString("N") + ".err");
        var padding = new string('a', (64 * 1024) - 10);
        await File.WriteAllTextAsync(stderrFile, padding + "Error during demuxing: I/O error\n");
        var script = Path.Join(Path.GetTempPath(), "IntroSkipper.Tests." + Guid.NewGuid().ToString("N") + (OperatingSystem.IsWindows() ? ".cmd" : ".sh"));
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllLinesAsync(script, ["@echo off", $"type \"{stderrFile}\" 1>&2", "exit /b 0"]);
        }
        else
        {
            await File.WriteAllLinesAsync(script, ["#!/bin/sh", $"cat '{stderrFile}' >&2", "exit 0"]);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            var runner = new FFmpegProcessRunner(NullLogger.Instance);
            var capture = await runner.RunCapturedAsync(script, [], long.MaxValue, 0, 15_000);
            Assert.Equal(0, capture.ExitCode);
            Assert.True(capture.ReadBroke);

            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(script, [], 15_000));
        }
        finally
        {
            File.Delete(stderrFile);
            File.Delete(script);
        }
    }

    // Long enough for the helper to record its pid before the runner kills it; PowerShell starts slowly.
    private static readonly int HelperKillDelay = OperatingSystem.IsWindows() ? 2000 : 500;

    [Fact]
    public Task ProcessTimeout_KillsProcessWhileDrainingOutput()
        => AssertKillsSleepingProcessAsync((runner, path, args) => Assert.ThrowsAsync<TimeoutException>(
            () => runner.RunAsync(path, args, timeout: HelperKillDelay).WaitAsync(TimeSpan.FromSeconds(15))));

    [Fact]
    public Task RunCapturedAsync_Timeout_KillsProcess()
        => AssertKillsSleepingProcessAsync((runner, path, args) => Assert.ThrowsAsync<TimeoutException>(
            () => runner.RunCapturedAsync(path, args, long.MaxValue, 0, HelperKillDelay).WaitAsync(TimeSpan.FromSeconds(15))));

    [Fact]
    public Task RunCapturedAsync_Cancellation_KillsProcessWithoutTimeout()
        => AssertKillsSleepingProcessAsync(async (runner, path, args) =>
        {
            using var cancellation = new CancellationTokenSource(HelperKillDelay);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => runner.RunCapturedAsync(path, args, long.MaxValue, 0, Timeout.Infinite, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(15)));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunStreamingAsync_ReturnsPromptlyWhenKillDoesNotEndProcess(bool cancel)
    {
        int? startedId = null;
        var runner = new FFmpegProcessRunner(NullLogger.Instance)
        {
            KillWait = TimeSpan.FromMilliseconds(200),
            KillProcess = process => startedId = process.Id,
        };
        var pidFile = Path.Join(Path.GetTempPath(), "IntroSkipper.Tests." + Guid.NewGuid().ToString("N") + ".pid");
        var (processPath, args) = OperatingSystem.IsWindows()
            ? ("powershell.exe", (string[])["-NoProfile", "-NonInteractive", "-Command", $"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep -Seconds 30"])
            : ("/bin/sh", (string[])["-c", $"echo $$ > '{pidFile}'; sleep 30"]);

        var fault = new InvalidOperationException("reader fault after abandoned kill");
        var readerFaulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unobserved = false;
        void Record(object? sender, UnobservedTaskExceptionEventArgs e) => unobserved |= e.Exception.InnerExceptions.Contains(fault);
        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            using var cancellation = new CancellationTokenSource(cancel ? 200 : Timeout.Infinite);
            var timeout = cancel ? Timeout.Infinite : 200;
            var run = runner.RunStreamingAsync<int>(
                processPath,
                args,
                async (stdout, stderr, _) =>
                {
                    await Task.WhenAll(stdout.CopyToAsync(Stream.Null), stderr.CopyToAsync(Stream.Null));
                    readerFaulted.TrySetResult();
                    throw fault;
                },
                timeout,
                cancellation.Token);

            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                await Assert.ThrowsAsync<TimeoutException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));
            }

            if (startedId is { } id)
            {
                try
                {
                    using var helper = Process.GetProcessById(id);
                    helper.Kill(entireProcessTree: true);
                    await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                }
            }

            if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), CultureInfo.InvariantCulture, out var processId))
            {
                try
                {
                    using var helper = Process.GetProcessById(processId);
                    helper.Kill(entireProcessTree: true);
                    await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                }
            }

            await readerFaulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The reader signals just before it throws, so collect until the fault has landed on
            // its task and the finalizer had a chance to see it unobserved.
            for (var i = 0; i < 20 && !unobserved; i++)
            {
                await Task.Delay(10);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
            File.Delete(pidFile);
        }

        Assert.False(unobserved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunStreamingAsync_BoundsReaderWhenProcessExitsBeforeReaderFinishes(bool cancel)
    {
        var runner = new FFmpegProcessRunner(NullLogger.Instance)
        {
            KillWait = TimeSpan.FromMilliseconds(200),
        };
        var (processPath, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (string[])["/c", "exit 0"])
            : ("/bin/sh", (string[])["-c", "exit 0"]);
        using var cancellation = new CancellationTokenSource(cancel ? 200 : Timeout.Infinite);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = cancel ? Timeout.Infinite : 200;

        var run = runner.RunStreamingAsync<int>(
            processPath,
            args,
            async (_, _, _) =>
            {
                await releaseReader.Task;
                return 0;
            },
            timeout,
            cancellation.Token);

        try
        {
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                await Assert.ThrowsAsync<TimeoutException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            releaseReader.SetResult();
        }
    }

    // Runs a helper that records its pid and then sleeps for 30 s, and checks that the runner
    // killed it rather than waiting for it to finish.
    private static async Task AssertKillsSleepingProcessAsync(Func<FFmpegProcessRunner, string, string[], Task> run)
    {
        var pidFile = Path.Join(Path.GetTempPath(), "IntroSkipper.Tests." + Guid.NewGuid().ToString("N") + ".pid");
        var (processPath, args) = OperatingSystem.IsWindows()
            ? ("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command", $"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep -Seconds 30" })
            : ("/bin/sh", new[] { "-c", $"echo $$ > '{pidFile}'; sleep 30" });

        try
        {
            await run(new FFmpegProcessRunner(NullLogger.Instance), processPath, args);

            var processId = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim(), CultureInfo.InvariantCulture);
            try
            {
                using var process = Process.GetProcessById(processId);
                Assert.True(process.HasExited, $"Timed-out helper process {processId} is still running.");
            }
            catch (ArgumentException)
            {
                // The process may have exited before GetProcessById observed it.
            }
        }
        finally
        {
            File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_MemoizesSuccess()
    {
        var probeCount = 0;
        var ffmpegService = CreateFFmpegService(_ =>
        {
            Interlocked.Increment(ref probeCount);
            return Task.FromResult(true);
        });

        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(1, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_RetriesFailure()
    {
        var probeCount = 0;
        var ffmpegService = CreateFFmpegService(_ =>
        {
            Interlocked.Increment(ref probeCount);
            return Task.FromResult(false);
        });

        Assert.False(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.False(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_CancelsCallerWithoutCancelingSharedProbe()
    {
        var probeCount = 0;
        var probeToken = default(CancellationToken);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpegService = CreateFFmpegService(cancellationToken =>
        {
            probeToken = cancellationToken;
            Interlocked.Increment(ref probeCount);
            probeStarted.SetResult();
            return releaseProbe.Task;
        });
        using var cancellation = new CancellationTokenSource();

        var canceledCaller = ffmpegService.CheckFFmpegVersionAsync(cancellation.Token);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var remainingCaller = ffmpegService.CheckFFmpegVersionAsync();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledCaller);
        Assert.False(remainingCaller.IsCompleted);
        Assert.Equal(1, probeCount);

        // The probe runs on the service-owned lifetime, not the caller's token: one
        // waiter walking away must never cancel the shared probe.
        Assert.False(probeToken.IsCancellationRequested);

        releaseProbe.SetResult(true);
        Assert.True(await remainingCaller);
        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(1, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_HungProbe_TimesOutReturnsFalseAndRetries()
    {
        var probeCount = 0;
        var ffmpegService = CreateFFmpegService(
            _ => Interlocked.Increment(ref probeCount) == 1
                ? new TaskCompletionSource<bool>().Task // hangs forever and even ignores its token
                : Task.FromResult(true),
            versionProbeTimeout: TimeSpan.FromMilliseconds(100));

        // The service-owned lifetime must fail the attempt — an unresponsive ffmpeg may
        // not wedge the gate for the rest of the process lifetime. The timeout is a
        // failed probe, not a cancellation: every waiter observes the documented false
        // verdict rather than an OperationCanceledException their own open token never
        // caused (Entrypoint.StartAsync awaits the check unguarded during startup).
        var first = ffmpegService.CheckFFmpegVersionAsync();
        var second = ffmpegService.CheckFFmpegVersionAsync();
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(10)));

        // The timed-out attempt is the one the waiters observed, so it must also
        // publish its verdict to the support bundle instead of leaving a stale
        // (possibly "okay") snapshot contradicting the false every caller received.
        Assert.Equal("timed_out", ffmpegService.GetCheckResult().Status);

        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_ProbeException_PropagatesToAllWaitersAndResetsGate()
    {
        var probeCount = 0;
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpegService = CreateFFmpegService(async _ =>
        {
            if (Interlocked.Increment(ref probeCount) == 1)
            {
                probeStarted.SetResult();
                await releaseProbe.Task;
                throw new InvalidOperationException("probe exploded");
            }

            return true;
        });

        var first = ffmpegService.CheckFFmpegVersionAsync();
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = ffmpegService.CheckFFmpegVersionAsync();

        releaseProbe.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);

        // The faulted attempt must not be cached: the next call probes again, and its
        // success is then memoized.
        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_SynchronousProbeThrow_DoesNotWedgeGate()
    {
        var probeCount = 0;
        var ffmpegService = CreateFFmpegService(_ =>
            Interlocked.Increment(ref probeCount) == 1
                ? throw new InvalidOperationException("thrown before any task exists")
                : Task.FromResult(true));

        await Assert.ThrowsAsync<InvalidOperationException>(() => ffmpegService.CheckFFmpegVersionAsync());
        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_ProbeCancellationFault_ResetsGateForRetry()
    {
        var probeCount = 0;
        var ffmpegService = CreateFFmpegService(_ =>
            Interlocked.Increment(ref probeCount) == 1
                ? Task.FromCanceled<bool>(new CancellationToken(canceled: true))
                : Task.FromResult(true));

        // The caller's own token was never canceled, yet a cancellation fault inside the
        // shared probe surfaces as OperationCanceledException. The gate must treat it
        // like any other failure and retry on the next call.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ffmpegService.CheckFFmpegVersionAsync());
        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_AbandonedFailedProbe_StillResetsGate()
    {
        var probeCount = 0;
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ffmpegService = CreateFFmpegService(_ =>
        {
            if (Interlocked.Increment(ref probeCount) == 1)
            {
                probeStarted.SetResult();
                return releaseProbe.Task;
            }

            return Task.FromResult(true);
        });
        using var cancellation = new CancellationTokenSource();

        // The only waiter walks away; the in-flight probe then fails with nobody watching.
        var abandoned = ffmpegService.CheckFFmpegVersionAsync(cancellation.Token);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        releaseProbe.SetResult(false);

        // The unobserved failure must still reset the gate. The first call may attach
        // to the completing first attempt and observe its false result, but the false
        // result and the gate reset are published atomically under the gate lock, so
        // the very next call is guaranteed to run a fresh probe.
        var result = await ffmpegService.CheckFFmpegVersionAsync();
        if (!result)
        {
            result = await ffmpegService.CheckFFmpegVersionAsync();
        }

        Assert.True(result);
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task CheckFFmpegVersionAsync_ConcurrentCallersAcrossRetries_NeverOverlapProbes_AndSuccessSticks()
    {
        var probeCount = 0;
        var inFlight = 0;
        var maxInFlight = 0;
        var ffmpegService = CreateFFmpegService(async _ =>
        {
            var current = Interlocked.Increment(ref inFlight);
            int observedMax;
            do
            {
                observedMax = Volatile.Read(ref maxInFlight);
            }
            while (current > observedMax && Interlocked.CompareExchange(ref maxInFlight, current, observedMax) != observedMax);

            var attempt = Interlocked.Increment(ref probeCount);
            await Task.Yield();
            Interlocked.Decrement(ref inFlight);
            return attempt >= 4;
        });

        // The first three attempts fail and every failure must be shared, reset and
        // retried without two probes ever running at once. A failed attempt resets the
        // gate atomically with its false result, so each burst of concurrent callers is
        // guaranteed to run at least one fresh probe: four bursts deterministically
        // reach the fourth, succeeding attempt.
        for (var round = 0; round < 4; round++)
        {
            await Task.WhenAll(
                Enumerable.Range(0, 16).Select(_ => ffmpegService.CheckFFmpegVersionAsync()))
                .WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.True(await ffmpegService.CheckFFmpegVersionAsync());
        Assert.Equal(4, probeCount);
        Assert.Equal(1, maxInFlight);

        // Success is sticky: another concurrent burst runs no further probes.
        var afterSuccess = await Task.WhenAll(
            Enumerable.Range(0, 32).Select(_ => ffmpegService.CheckFFmpegVersionAsync()))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(afterSuccess, Assert.True);
        Assert.Equal(4, probeCount);
    }

    [Fact]
    public async Task EpisodeProbeMemo_ProbesOncePerEpisodeAndInputs()
    {
        var probeCount = 0;
        var memo = new EpisodeProbeMemo<string, string>();
        Task<string?> Probe(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref probeCount);
            return Task.FromResult<string?>("eng");
        }

        var episode = new QueuedEpisode();

        Assert.Equal("eng", await memo.GetAsync(episode, "a", Probe, CancellationToken.None));
        Assert.Equal("eng", await memo.GetAsync(episode, "a", Probe, CancellationToken.None));
        Assert.Equal(1, probeCount);

        // Other inputs, such as another audio language, and the next pass's episode object probe again.
        await memo.GetAsync(episode, "b", Probe, CancellationToken.None);
        await memo.GetAsync(new QueuedEpisode(), "a", Probe, CancellationToken.None);
        Assert.Equal(3, probeCount);
    }

    [Fact]
    public async Task EpisodeProbeMemo_KeepsNothingFromAFailedProbe()
    {
        var memo = new EpisodeProbeMemo<string, string>();
        var episode = new QueuedEpisode();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.Null(await memo.GetAsync(episode, "a", _ => Task.FromResult<string?>(null), CancellationToken.None));
        await Assert.ThrowsAsync<TimeoutException>(() => memo.GetAsync(episode, "a", _ => throw new TimeoutException(), CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memo.GetAsync(episode, "a", Task.FromCanceled<string?>, cancellation.Token));

        // Each failure left the next call to probe, and the first result is then kept.
        Assert.Equal("eng", await memo.GetAsync(episode, "a", _ => Task.FromResult<string?>("eng"), CancellationToken.None));
        Assert.Equal("eng", await memo.GetAsync(episode, "a", _ => throw new InvalidOperationException("A kept result must not probe."), CancellationToken.None));

        // A kept result is no shortcut past the caller's cancellation.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memo.GetAsync(episode, "a", _ => throw new InvalidOperationException("A kept result must not probe."), cancellation.Token));
    }

    [FactSkipFFmpegTests]
    public async Task TestNoTrailingOptionsWarning()
    {
        // Run FFmpeg version check to populate ChromaprintLogs
        var ffmpegService = CreateFFmpegService();
        var result = await ffmpegService.CheckFFmpegVersionAsync();

        // Get the logs and verify no "Trailing option" warning appears
        var logs = string.Join('\n', ffmpegService.GetCheckResult().Outputs.Select(o => o.Output));

        // The test passes if FFmpeg version check succeeds (no error)
        // and no "Trailing option" warning is in the logs
        Assert.True(result, "FFmpeg version check should pass");
        Assert.DoesNotContain("Trailing option", logs, StringComparison.Ordinal);
    }

    [FactSkipFFmpegTests]
    public async Task RunCapturedAsync_StopsAtTheByteCap()
    {
        // A minute of frames is far more than the cap; the runner must kill ffmpeg at the cap and
        // report the cut rather than keep reading.
        var capture = await new FFmpegProcessRunner(NullLogger.Instance).RunCapturedAsync(
            "ffmpeg",
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=64x36:r=24:d=60", "-f", "rawvideo", "-"],
            maximumBytesPerStream: 10_000,
            expectedStdoutBytes: 10_000,
            timeout: 30_000);

        Assert.True(capture.Truncated);
        Assert.True(capture.Stdout.Length <= 10_000);
    }

    [FactSkipFFmpegTests]
    public async Task RunCapturedAsync_StopsAtTheByteCapOnStderr()
    {
        // A file that logs without producing frames: showinfo prints a line per frame to stderr and
        // the null muxer writes nothing. The cap must kill ffmpeg on stderr alone, with no timeout.
        var capture = await new FFmpegProcessRunner(NullLogger.Instance).RunCapturedAsync(
            "ffmpeg",
            ["-nostdin", "-hide_banner", "-loglevel", "info", "-f", "lavfi", "-i", "color=c=black:s=64x36:r=1000:d=60", "-vf", "showinfo", "-f", "null", "-"],
            maximumBytesPerStream: 10_000,
            expectedStdoutBytes: 0,
            timeout: Timeout.Infinite);

        Assert.True(capture.Truncated);
        Assert.True(capture.Stderr.Length <= 10_000);
    }

    [FactSkipFFmpegTests]
    public async Task ProbeAudioDurationAsync_ReadsANineDigitMatroskaDurationTag()
    {
        // ffmpeg's Matroska muxer, like mkvmerge, writes no stream duration and a DURATION tag
        // such as 00:00:03.500000000.
        var path = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + "-audio.mkv");
        try
        {
            await new FFmpegProcessRunner(NullLogger.Instance).RunAsync(
                "ffmpeg",
                ["-y", "-v", "error", "-f", "lavfi", "-i", "sine=d=3.5", "-c:a", "flac", path]);

            var duration = await CreateFFmpegService().ProbeAudioDurationAsync(path);

            Assert.NotNull(duration);
            Assert.Equal(3.5, duration.Value, 0.01);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// ffmpeg prints a file's title in its input and output dumps, so a title can print a line
    /// that reads as blackframe's. Only the scan's own blackframe reports frames: a forged line
    /// adds no frame, and one whose time does not parse cannot fail the scan.
    /// </summary>
    [TheorySkipFFmpegTests]
    [InlineData("42.000000")]
    [InlineData("1.2.3")]
    public async Task DetectBlackFramesAsync_ATitlePrintingABlackframeLine_ReportsOnlyTheClipsFrames(string forgedTime)
    {
        var path = await BlackThenWhiteClipAsync($"[Parsed_blackframe_0 @ 0] frame:9 pblack:100 pts:1 t:{forgedTime} type:I last_keyframe:0", "-c:v", "ffv1");
        try
        {
            var frames = await CreateFFmpegService().DetectBlackFramesAsync(new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path }, new TimeRange(0, 2), 0, AnalysisMode.Recap, new PluginConfiguration());

            // A recap scan reports every frame: four black ones, then four white ones.
            BlackFrame[] expected = [new(100, 0, 0), new(100, 0.25, 1), new(100, 0.5, 2), new(100, 0.75, 3), new(0, 1, 4), new(0, 1.25, 5), new(0, 1.5, 6), new(0, 1.75, 7)];
            Assert.Equal(expected, frames);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A title can print a line that reads as showinfo's. Only the listing's own showinfo lists a
    /// keyframe, so a forged line inside the range adds none.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task DetectKeyFramesAsync_ATitlePrintingAShowinfoLine_ListsOnlyTheClipsKeyframes()
    {
        var path = await BlackThenWhiteClipAsync("[Parsed_showinfo_0 @ 0] n:   9 pts:    500 pts_time:0.5     fmt:yuv420p s:64x36 iskey:1 type:I", "-c:v", "libx264", "-g", "4", "-bf", "0");
        try
        {
            var keyframes = await CreateFFmpegService().DetectKeyFramesAsync(new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path }, new TimeRange(0, 2), AnalysisMode.Introduction, new PluginConfiguration());

            // A keyframe every four frames.
            Assert.Equal([0, 1], keyframes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A seek position between stream timestamps must not be added back to FFmpeg's already
    /// rebased and quantized keyframe times.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task DetectKeyFramesAsync_KeepsSourceTimestampsForNonzeroSeek()
    {
        var keyframes = await FfmpegTestHelpers.CreateFFmpegService().DetectKeyFramesAsync(
            FfmpegTestHelpers.QueueFile("video/seek-sample.mp4"),
            new(4.234567, 6.5),
            AnalysisMode.Introduction,
            new PluginConfiguration());

        // The fixture's keyframes are at whole seconds; reconstructing from a rebased PTS used to
        // report the first one as 5.000009. The start also exceeds this window's duration, so the
        // output cutoff must use the absolute media timestamp (6.5), not the elapsed duration.
        Assert.Equal([5, 6], keyframes);
    }

    /// <summary>
    /// The container begins half a video tick before its first video frame. Restoring only the
    /// whole-second seek would place that frame half a millisecond early.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task DetectKeyFramesAsync_ReconstructsAnOffGridContainerStartTime()
    {
        var path = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + "-off-grid.mov");
        try
        {
            await new FFmpegProcessRunner(NullLogger.Instance).RunAsync("ffmpeg",
            [
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=25:duration=3",
                "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=3",
                "-filter_complex", "[0:v]settb=1/1000,setpts=PTS+1[v];[1:a]asetpts=PTS+24[a]",
                "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-g", "25", "-bf", "0",
                "-enc_time_base:v", "1/1000", "-fps_mode:v", "passthrough", "-video_track_timescale", "1000",
                "-movie_timescale", "2000", "-c:a", "pcm_s16le", "-copyts", "-avoid_negative_ts", "disabled",
                "-use_editlist", "1", "-y", path,
            ]);

            var keyframes = await CreateFFmpegService().DetectKeyFramesAsync(
                new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path },
                new(2, 3.1), AnalysisMode.Introduction, new PluginConfiguration());

            Assert.Equal([2.0005], keyframes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [FactSkipFFmpegTests]
    public async Task DetectKeyFramesAsync_CorrectsTransportStreamDiscontinuities()
    {
        var first = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + ".ts");
        var second = first + ".second.ts";
        var joined = first + ".joined.ts";
        try
        {
            var runner = new FFmpegProcessRunner(NullLogger.Instance);
            foreach (var (path, offset) in new[] { (first, "0"), (second, "30") })
            {
                await runner.RunAsync("ffmpeg",
                [
                    "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=2:duration=3",
                    "-c:v", "mpeg2video", "-g", "2", "-bf", "0", "-muxdelay", "0",
                    "-mpegts_copyts", "1", "-output_ts_offset", offset, path,
                ]);
            }

            using (var output = File.Create(joined))
            {
                foreach (var path in new[] { first, second })
                {
                    using var input = File.OpenRead(path);
                    await input.CopyToAsync(output);
                }
            }

            var frames = await CreateFFmpegService().DetectKeyFramesAsync(
                new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = joined },
                new(1.234567, 5.5), AnalysisMode.Introduction, new PluginConfiguration());
            Assert.Equal([2, 3, 4, 5], frames);
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
            File.Delete(joined);
        }
    }

    /// <summary>
    /// A title holding line feeds prints whole lines, here a block as metadata=print writes it for
    /// a frame that differs from the one before by more than any frame of the clip. Only the
    /// decode's own metadata instance reports a frame, so the block adds none.
    /// </summary>
    [FactSkipFFmpegTests]
    public async Task DecodeCutWindowAsync_ATitlePrintingAMetadataBlock_ReportsOnlyTheClipsFrames()
    {
        string[] block = ["frame:9 pts:500 pts_time:0.5", "lavfi.signalstats.YMIN=16", "lavfi.signalstats.YLOW=16", "lavfi.signalstats.YHIGH=16", "lavfi.signalstats.YMAX=16", "lavfi.signalstats.SATAVG=0", "lavfi.signalstats.YDIF=500"];
        var path = await BlackThenWhiteClipAsync(string.Join('\n', block.Select(line => "[Parsed_metadata_2 @ 0] " + line)), "-c:v", "ffv1");
        try
        {
            var frames = await CreateFFmpegService().DecodeCutWindowAsync(new QueuedEpisode { EpisodeId = Guid.NewGuid(), Name = "titled", Path = path }, new TimeRange(0, 2));

            // Four black frames, then four white ones, the first of which differs from black by 219.
            KeyframeVisual black = new(16, 16, 16, 16, 0, 0);
            KeyframeVisual white = new(235, 235, 235, 235, 0, 0);
            CutFrame[] expected =
            [
                new(0, black), new(0.25, black), new(0.5, black), new(0.75, black),
                new(1, white with { FrameDifference = 219 }), new(1.25, white), new(1.5, white), new(1.75, white),
            ];
            Assert.Equal(expected, frames);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// blackdetect logs under its class name on jellyfin-ffmpeg 7.1.3, which no scan can name, so a
    /// title can print an interval the parser reads. The probe keeps only what lies in the probed
    /// range: an interval outside it is dropped, and one that reaches past its end stops there.
    /// </summary>
    [TheorySkipFFmpegTests]
    [InlineData("before the range")]
    [InlineData("after the range")]
    [InlineData("across its end")]
    public async Task DetectBlackIntervalsAsync_ATitlePrintingAnInterval_KeepsOnlyWhatLiesInTheProbedRange(string forged)
    {
        var (start, end) = forged switch
        {
            "before the range" => (-9.0, -3.0),
            "after the range" => (3.0, 9.0),
            _ => (1.5, 9.0),
        };
        var path = await BlackThenWhiteClipAsync(FormattableString.Invariant($"[blackdetect @ 0] black_start:{start} black_end:{end} black_duration:{end - start}"), "-c:v", "ffv1");
        try
        {
            var intervals = await CreateFFmpegService().DetectBlackIntervalsAsync(new QueuedEpisode { EpisodeId = Guid.NewGuid(), Path = path }, new TimeRange(0, 2), 85, new PluginConfiguration());

            // The clip is black for its first second. ffmpeg prints the title in its input dump and
            // again in its output dump, before blackdetect ends the clip's interval.
            BlackInterval[] clip = [new(0, 1)];
            Assert.Equal(forged == "across its end" ? [new(1.5, 2), new(1.5, 2), .. clip] : clip, intervals);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A 2 s clip at 4 fps, black for its first second and white for its second, with the given
    // title, in the given codec. The caller deletes it.
    private static async Task<string> BlackThenWhiteClipAsync(string title, params string[] codec)
    {
        var path = DatabaseTestHelpers.CreateTempDbPath(Guid.NewGuid().ToString("N") + "-titled.mkv");
        await new FFmpegProcessRunner(NullLogger.Instance).RunAsync(
            "ffmpeg",
            [
                "-y", "-v", "error",
                "-f", "lavfi", "-i", "color=c=black:s=64x36:r=4:d=1",
                "-f", "lavfi", "-i", "color=c=white:s=64x36:r=4:d=1",
                "-filter_complex", "[0][1]concat",
                "-metadata", "title=" + title,
                .. codec,
                path,
            ]);
        return path;
    }

    private static FFmpegService CreateFFmpegService(Func<CancellationToken, Task<bool>>? versionProbe = null, TimeSpan? versionProbeTimeout = null)
        => FfmpegTestHelpers.CreateFFmpegService(versionProbe, versionProbeTimeout);
}
