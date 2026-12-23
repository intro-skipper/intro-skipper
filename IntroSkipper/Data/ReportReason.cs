// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

namespace IntroSkipper.Data;

/// <summary>
/// One thing an <see cref="IntroductionReport"/> found. The names are part of the HTTP API; the
/// dashboard words them.
/// </summary>
public enum ReportReason
{
    /// <summary>The item already has an active introduction.</summary>
    HasIntroduction,

    /// <summary>Jellyfin has not probed the item, attached it to a season or given it a path.</summary>
    NotReady,

    /// <summary>Jellyfin lists the episode as missing: it has no media file.</summary>
    MissingEpisode,

    /// <summary>The plugin is disabled for the item's library.</summary>
    LibraryDisabled,

    /// <summary>The media file is not on disk.</summary>
    FileMissing,

    /// <summary>An exclusion rule matches the item.</summary>
    Excluded,

    /// <summary>Introduction scanning is off in the settings.</summary>
    ScanDisabled,

    /// <summary>The season's analyzer action for Introduction is None.</summary>
    SeasonActionNone,

    /// <summary>The item is a special, and only a manual scan analyzes specials.</summary>
    SpecialsNotScanned,

    /// <summary>The media file was replaced after the last analysis.</summary>
    FileReplaced,

    /// <summary>The embedded chapters could not be read, which keeps the item out of analysis.</summary>
    ChaptersUnreadable,

    /// <summary>Chapter matching has no usable pattern.</summary>
    ChapterMatchingOff,

    /// <summary>The item has no chapters.</summary>
    NoChapters,

    /// <summary>The item has chapters, none with a matching name.</summary>
    NoChapterNameMatched,

    /// <summary>A chapter's name matches, but it is shorter than the minimum.</summary>
    ChapterTooShort,

    /// <summary>A chapter's name matches, but it is longer than the maximum.</summary>
    ChapterTooLong,

    /// <summary>A chapter's name matches, but so does the next one's, which makes the boundary ambiguous.</summary>
    ChapterNextToMatch,

    /// <summary>A chapter matches, but the configured offsets leave nothing of it.</summary>
    ChapterRemovedByOffsets,

    /// <summary>A chapter matches.</summary>
    ChapterMatched,

    /// <summary>Audio is never compared for movies.</summary>
    MovieNotCompared,

    /// <summary>The installed ffmpeg cannot fingerprint audio.</summary>
    ChromaprintUnavailable,

    /// <summary>The season has no other episode to compare with, not counting excluded, unprobed or missing ones.</summary>
    NoOtherEpisodes,

    /// <summary>The item could not be fingerprinted since the last full scan.</summary>
    FingerprintFailed,

    /// <summary>The item has no saved fingerprint for the current window and audio stream.</summary>
    FingerprintMissing,

    /// <summary>No other episode has a saved fingerprint.</summary>
    OtherFingerprintsMissing,

    /// <summary>No compared episode shares audio with the item.</summary>
    NoSharedAudio,

    /// <summary>The longest shared audio is shorter than the minimum.</summary>
    SharedAudioTooShort,

    /// <summary>The item matches nothing, but two other episodes share audio of an accepted length.</summary>
    OtherEpisodesMatch,

    /// <summary>The item matches nothing, and no compared pair of other episodes shares enough audio either.</summary>
    NoEpisodesMatch,

    /// <summary>The longest shared audio is longer than the maximum.</summary>
    SharedAudioTooLong,

    /// <summary>Another episode shares audio of an accepted length.</summary>
    SharedAudioMatched,

    /// <summary>The match before this finding falls in a range the user deleted.</summary>
    BlockedByDeletedSegment,

    /// <summary>The season also needs local consensus, which the report does not check.</summary>
    ConsensusNotChecked,
}
