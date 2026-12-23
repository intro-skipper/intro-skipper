// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Data;

/// <summary>
/// How an item's stored analysis record compares with the current settings.
/// </summary>
public enum ReportRecordState
{
    /// <summary>No record: the item was never analyzed, was reset, or its last analysis failed.</summary>
    None,

    /// <summary>The item was analyzed under the current settings.</summary>
    Current,

    /// <summary>The item was analyzed under other settings.</summary>
    OtherSettings,
}
