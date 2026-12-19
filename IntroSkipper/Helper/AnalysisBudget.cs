// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Helper;

/// <summary>
/// Bounds the wall-clock time spent in one background analysis slice. The scheduler can
/// then yield between seasons while retaining the work request for a later slice.
/// </summary>
internal readonly struct AnalysisBudget
{
    private readonly DateTimeOffset? _deadline;
    private readonly TimeProvider? _timeProvider;

    private AnalysisBudget(DateTimeOffset? deadline, TimeProvider timeProvider)
    {
        _deadline = deadline;
        _timeProvider = timeProvider;
    }

    /// <summary>Gets a budget that does not expire.</summary>
    public static AnalysisBudget Unlimited => default;

    /// <summary>Gets a value indicating whether the budget has expired.</summary>
    /// <value><see langword="true"/> when the budget has expired.</value>
    public bool IsExhausted => _deadline is { } deadline && _timeProvider!.GetUtcNow() >= deadline;

    /// <summary>Creates a budget from the time the slice starts.</summary>
    /// <param name="minutes">The slice duration, or zero or less for no limit.</param>
    /// <param name="timeProvider">The clock used for the deadline and expiration check.</param>
    /// <returns>The budget.</returns>
    public static AnalysisBudget FromMinutes(int minutes, TimeProvider timeProvider)
        => minutes > 0 ? new AnalysisBudget(timeProvider.GetUtcNow().AddMinutes(minutes), timeProvider) : Unlimited;
}
