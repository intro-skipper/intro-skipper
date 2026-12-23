// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Data;

/// <summary>
/// How the longest audio two episodes share measures against the introduction duration limits.
/// </summary>
internal enum SharedAudioVerdict
{
    /// <summary>The shared region is within the limits.</summary>
    Accepted,

    /// <summary>The episodes share less than the minimum, or nothing.</summary>
    TooShort,

    /// <summary>The shared region exceeds the maximum.</summary>
    TooLong,
}
