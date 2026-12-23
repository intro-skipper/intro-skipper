// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Data;

/// <summary>
/// A chapter whose name matched a mode's pattern but which another rule refused.
/// </summary>
/// <param name="Name">The chapter name.</param>
/// <param name="Range">The chapter's range in file seconds.</param>
/// <param name="Reason">The rule that refused it.</param>
/// <param name="Limit">The duration limit it missed, in seconds, or <see langword="null"/> for a rule without one.</param>
internal sealed record ChapterNearMiss(string Name, TimeRange Range, ReportReason Reason, double? Limit);
