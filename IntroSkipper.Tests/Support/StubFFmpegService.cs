// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using IntroSkipper.Configuration;
using IntroSkipper.Data;
using IntroSkipper.FFmpeg;
using MediaBrowser.Model.Entities;

/// <summary>
/// <see cref="IFFmpegService"/> stand-in for analyzer tests. Each member runs a delegate hook; a
/// member without a hook throws <see cref="NotSupportedException"/> so a test fails loudly when an
/// analyzer reaches an operation it was not expected to use. Members are virtual for the rare case
/// a hook is not enough. The probes (range scans, interval scans and cut decodes) are appended to
/// <see cref="Calls"/> in arrival order before the hook runs, so a probe whose hook throws is
/// recorded too. The version check, fingerprint, keyframe scan and audio probe count
/// their calls.
/// </summary>
internal class StubFFmpegService : IFFmpegService
{
    private readonly ConcurrentQueue<Call> _calls = new();
    private int _versionCheckCalls;
    private int _keyframeScanCalls;
    private int _fingerprintCalls;
    private int _probeCalls;
    private FFmpegCheckResult _checkResult = FFmpegCheckResult.NotRun;

    public Func<bool>? VersionCheck { get; init; }

    public Func<string, double?>? AudioDuration { get; init; }

    /// <summary>Gets the embedded chapter read; a hook that returns <see langword="null"/> stands for a probe that could not read the file.</summary>
    public Func<QueuedEpisode, ChapterInfo[]?>? EmbeddedChapters { get; init; }

    public Func<QueuedEpisode, SubtitleScan>? Subtitles { get; init; }

    public Func<QueuedEpisode, AnalysisMode, uint[]>? Fingerprints { get; init; }

    /// <summary>Gets the cache-only fingerprint read; a hook that returns <see langword="null"/> stands for a cache miss.</summary>
    public Func<QueuedEpisode, uint[]?>? CachedFingerprints { get; init; }

    public Func<QueuedEpisode, TimeRange, int, int, AnalysisMode, BlackFrame[]>? RangeBlackFrames { get; init; }

    public Func<QueuedEpisode, int, KeyframePage[]>? KeyframeScan { get; init; }

    public Func<QueuedEpisode, TimeRange, AnalysisMode, TimeRange[]>? Silence { get; init; }

    public Func<QueuedEpisode, TimeRange, AnalysisMode, double[]>? KeyFrames { get; init; }

    public Func<QueuedEpisode, TimeRange, int, int, BlackInterval[]>? BlackIntervals { get; init; }

    /// <summary>Gets the cut decode; a hook that returns <see langword="null"/> stands for a decode that failed.</summary>
    public Func<QueuedEpisode, TimeRange, CutFrame[]?>? CutWindows { get; init; }

    public int VersionCheckCalls => Volatile.Read(ref _versionCheckCalls);

    public int KeyframeScanCalls => Volatile.Read(ref _keyframeScanCalls);

    public int FingerprintCalls => Volatile.Read(ref _fingerprintCalls);

    public int ProbeCalls => Volatile.Read(ref _probeCalls);

    /// <summary>Gets the probes the stub received, in order: tests assert the whole log.</summary>
    public IReadOnlyList<Call> Calls => [.. _calls];

    /// <summary>Gets the credits window start of the most recent keyframe scan.</summary>
    public double? LastKeyframeScanStart { get; private set; }

    public virtual async Task<bool> CheckFFmpegVersionAsync(CancellationToken cancellationToken = default)
        => (await CheckFFmpegVersionWithResultAsync(cancellationToken).ConfigureAwait(false)).Valid;

    public virtual Task<(bool Valid, FFmpegCheckResult Result)> CheckFFmpegVersionWithResultAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _versionCheckCalls);
        cancellationToken.ThrowIfCancellationRequested();
        var valid = Hook(VersionCheck)();
        _checkResult = new FFmpegCheckResult(valid ? "okay" : "chromaprint_not_supported", []);
        return Task.FromResult((valid, _checkResult));
    }

    public virtual Task<uint[]> FingerprintAsync(QueuedEpisode episode, AnalysisMode mode, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _fingerprintCalls);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(Fingerprints)(episode, mode));
    }

    public virtual Task<uint[]?> ReadCachedFingerprintAsync(QueuedEpisode episode, AnalysisMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(CachedFingerprints)(episode));
    }

    public virtual Task<TimeRange[]> DetectSilenceAsync(QueuedEpisode episode, TimeRange range, AnalysisMode mode, PluginConfiguration config, CancellationToken cancellationToken = default)
        => Task.FromResult(Hook(Silence)(episode, range, mode));

    public virtual Task<BlackFrame[]> DetectBlackFramesAsync(
        QueuedEpisode episode,
        TimeRange range,
        int minimum,
        AnalysisMode mode,
        PluginConfiguration config,
        CancellationToken cancellationToken = default)
    {
        _calls.Enqueue(new RangeScan(range.Start, range.End, minimum, config.BlackFrameThreshold, mode));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(RangeBlackFrames)(episode, range, minimum, config.BlackFrameThreshold, mode));
    }

    public virtual Task<KeyframePage[]> ScanKeyframesAsync(QueuedEpisode episode, PluginConfiguration config, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _keyframeScanCalls);
        LastKeyframeScanStart = episode.CreditsFingerprintStart;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(KeyframeScan)(episode, config.BlackFrameThreshold));
    }

    public virtual Task<BlackInterval[]> DetectBlackIntervalsAsync(QueuedEpisode episode, TimeRange range, int minimum, PluginConfiguration config, CancellationToken cancellationToken = default)
    {
        _calls.Enqueue(new IntervalScan(range.Start, range.End, config.BlackFrameThreshold, minimum));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(BlackIntervals)(episode, range, config.BlackFrameThreshold, minimum));
    }

    public virtual Task<double[]> DetectKeyFramesAsync(QueuedEpisode episode, TimeRange range, AnalysisMode mode, PluginConfiguration config, CancellationToken cancellationToken = default)
        => Task.FromResult(Hook(KeyFrames)(episode, range, mode));

    public virtual Task<CutFrame[]?> DecodeCutWindowAsync(QueuedEpisode episode, TimeRange window, CancellationToken cancellationToken = default)
    {
        _calls.Enqueue(new CutDecode(window.Start, window.End));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(CutWindows)(episode, window));
    }

    public virtual Task<double?> ProbeAudioDurationAsync(string filePath, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _probeCalls);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(AudioDuration)(filePath));
    }

    public virtual Task<ChapterInfo[]?> GetEmbeddedChaptersAsync(QueuedEpisode episode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(EmbeddedChapters)(episode));
    }

    public virtual Task<SubtitleScan> ExtractSubtitleCuesAsync(QueuedEpisode episode, TimeRange window, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Hook(Subtitles)(episode));
    }

    public virtual FFmpegCheckResult GetCheckResult() => _checkResult;

    private static T Hook<T>(T? hook)
        where T : Delegate
        => hook ?? throw new NotSupportedException("The test did not configure this ffmpeg operation.");

    /// <summary>A probe the stub received. Times are copied out of the <see cref="TimeRange"/>, which compares by reference.</summary>
    internal abstract record Call;

    /// <summary>A black-frame scan over a range, as recap detection and the legacy analyzer run it.</summary>
    internal sealed record RangeScan(double Start, double End, int Minimum, int Threshold, AnalysisMode Mode) : Call;

    /// <summary>A blackdetect interval scan over a range.</summary>
    internal sealed record IntervalScan(double Start, double End, int Threshold, int Minimum) : Call;

    /// <summary>A cut decode of the keyframe gap before a credits part.</summary>
    internal sealed record CutDecode(double Start, double End) : Call;
}
