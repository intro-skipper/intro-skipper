// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace IntroSkipper.Data;

/// <summary>
/// One finding of an <see cref="IntroductionReport"/>. Times and durations are in seconds.
/// </summary>
/// <param name="Reason">What was found.</param>
/// <param name="Start">The start of the range the finding is about, when it has one.</param>
/// <param name="End">The end of that range.</param>
/// <param name="Limit">The duration limit the range missed, when the reason is about one.</param>
/// <param name="ChapterName">The name of the chapter the finding is about, when there is one.</param>
/// <param name="OtherEpisodeNumber">The number of the episode the audio was compared with, when there is one.</param>
/// <param name="ComparedPairs">How many pairs of other episodes were compared, when the finding is about those.</param>
public sealed record ReportFinding(
    [property: JsonConverter(typeof(JsonStringEnumConverter<ReportReason>))] ReportReason Reason,
    double? Start = null,
    double? End = null,
    double? Limit = null,
    string? ChapterName = null,
    int? OtherEpisodeNumber = null,
    int? ComparedPairs = null);
