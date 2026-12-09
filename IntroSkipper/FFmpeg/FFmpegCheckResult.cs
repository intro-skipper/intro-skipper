// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.FFmpeg;

/// <summary>
/// Outcome of the most recent FFmpeg capability check, as shown in the support bundle.
/// </summary>
/// <param name="Status">Status token: <c>okay</c>, <c>unknown</c> before the first check, <c>unknown_error</c> or <c>timed_out</c> for an inconclusive check, or the name of a requirement the completed check found missing.</param>
/// <param name="Outputs">Raw output of every probe that ran, in check order.</param>
public sealed record FFmpegCheckResult(string Status, IReadOnlyList<FFmpegCheckOutput> Outputs)
{
    /// <summary>
    /// Gets a value indicating whether the check failed without establishing that FFmpeg lacks a required capability.
    /// </summary>
    public bool IsInconclusive => Status is "unknown" or "unknown_error" or "timed_out";

    /// <summary>
    /// Gets the result reported before <see cref="IFFmpegService.CheckFFmpegVersionAsync"/> has run.
    /// </summary>
    public static FFmpegCheckResult NotRun { get; } = new("unknown", []);
}
