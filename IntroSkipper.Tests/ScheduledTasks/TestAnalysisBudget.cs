// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using IntroSkipper.Helper;
using Xunit;

/// <summary>
/// The budget that keeps one pass from holding the server for hours: a pass may start
/// seasons until its deadline, and the seasons it did not reach wait for the next pass.
/// </summary>
public sealed class TestAnalysisBudget
{
    private static readonly DateTime Start = new(2026, 12, 18, 12, 46, 40, DateTimeKind.Utc);

    [Fact]
    public void NoLimit_IsNeverExhausted()
    {
        Assert.False(AnalysisBudget.Unlimited.IsExhausted(Start));
        Assert.False(AnalysisBudget.Unlimited.IsExhausted(Start.AddYears(1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ZeroOrNegativeMinutes_AllowTheWholePass(int minutes)
        => Assert.False(AnalysisBudget.FromMinutes(minutes, Start).IsExhausted(Start.AddDays(30)));

    [Fact]
    public void Budget_HoldsUntilItsDeadlineAndFailsAfter()
    {
        var budget = AnalysisBudget.FromMinutes(90, Start);

        Assert.False(budget.IsExhausted(Start));
        Assert.False(budget.IsExhausted(Start.AddMinutes(89).AddSeconds(59)));
        Assert.True(budget.IsExhausted(Start.AddMinutes(90)));
        Assert.True(budget.IsExhausted(Start.AddMinutes(91)));
    }
}
