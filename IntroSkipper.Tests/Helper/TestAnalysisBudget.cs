// SPDX-FileCopyrightText: 2026 rlauuzo
// SPDX-FileCopyrightText: 2026 AbandonedCart
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Tests;

using System;
using IntroSkipper.Helper;
using Microsoft.Extensions.Time.Testing;
using Xunit;

/// <summary>Checks the time-budget value used by automatic library slices.</summary>
public sealed class TestAnalysisBudget
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 46, 40, TimeSpan.Zero);

    [Fact]
    public void UnlimitedBudget_DoesNotExpire()
    {
        var time = new FakeTimeProvider(Start);
        Assert.False(AnalysisBudget.Unlimited.IsExhausted);
        time.Advance(TimeSpan.FromDays(365));
        Assert.False(AnalysisBudget.Unlimited.IsExhausted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NonPositiveMinutes_MeanUnlimited(int minutes)
    {
        var time = new FakeTimeProvider(Start);
        var budget = AnalysisBudget.FromMinutes(minutes, time);

        time.Advance(TimeSpan.FromDays(30));
        Assert.False(budget.IsExhausted);
    }

    [Fact]
    public void Budget_ExpiresAtItsDeadline()
    {
        var time = new FakeTimeProvider(Start);
        var budget = AnalysisBudget.FromMinutes(90, time);

        Assert.False(budget.IsExhausted);
        time.Advance(TimeSpan.FromMinutes(89).Add(TimeSpan.FromSeconds(59)));
        Assert.False(budget.IsExhausted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(budget.IsExhausted);
    }

    [Fact]
    public void MaximumConfiguredBudget_DoesNotOverflow()
    {
        var time = new FakeTimeProvider(Start);

        var budget = AnalysisBudget.FromMinutes(int.MaxValue, time);

        Assert.False(budget.IsExhausted);
    }
}
