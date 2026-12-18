// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Helper;

/// <summary>
/// The wall-clock budget one analysis pass may spend before it stops and leaves the seasons it
/// did not reach to the next pass. A pass that runs out of budget finishes normally: the records
/// it did not write stay open, so the next library or changed-items pass picks the seasons up
/// where this one stopped. A budget of zero or less limits nothing.
/// </summary>
internal readonly struct AnalysisBudget
{
    private readonly DateTime? _deadline;

    private AnalysisBudget(DateTime? deadline)
        : this()
        => _deadline = deadline;

    /// <summary>
    /// Gets a budget that never runs out, which is what a configuration without one asks for.
    /// </summary>
    public static AnalysisBudget Unlimited => default;

    /// <summary>
    /// Creates a budget of <paramref name="minutes"/> from the moment the pass started.
    /// </summary>
    /// <param name="minutes">Minutes the pass may run, or a value of zero or less for no limit.</param>
    /// <param name="startedAt">The moment the pass started, on the same clock as <see cref="IsExhausted"/>'s argument.</param>
    /// <returns>The budget.</returns>
    public static AnalysisBudget FromMinutes(int minutes, DateTime startedAt)
        => minutes > 0 ? new AnalysisBudget(startedAt.AddMinutes(minutes)) : Unlimited;

    /// <summary>
    /// Gets a value indicating whether the budget has run out at <paramref name="now"/>.
    /// </summary>
    /// <param name="now">The current time, on the same clock as the start of the pass.</param>
    /// <returns><see langword="true"/> when the pass may not start another season.</returns>
    public bool IsExhausted(DateTime now) => _deadline is { } deadline && now >= deadline;
}
