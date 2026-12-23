// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace IntroSkipper.Data;

/// <summary>
/// Why an item has no introduction, worked out from the current settings and saved data. It holds
/// no title or path, because people paste it into public issues.
/// </summary>
/// <param name="ItemId">The episode or movie id.</param>
/// <param name="SeasonNumber">The season number, or <see langword="null"/> for a movie or an episode that is not ready.</param>
/// <param name="EpisodeNumber">The episode number, or <see langword="null"/> likewise.</param>
/// <param name="Record">How the stored analysis record compares with the current settings.</param>
/// <param name="ComparedEpisodes">How many episodes the item's audio was compared with.</param>
/// <param name="OtherEpisodes">How many other episodes the season has.</param>
/// <param name="Findings">What was found, in the order the analyzers run by default.</param>
public sealed record IntroductionReport(
    Guid ItemId,
    int? SeasonNumber,
    int? EpisodeNumber,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ReportRecordState>))] ReportRecordState Record,
    int ComparedEpisodes,
    int OtherEpisodes,
    IReadOnlyList<ReportFinding> Findings);
