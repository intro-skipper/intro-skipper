// Words the introduction report. The server sends reason codes and numbers only.
import { formatTimeInput, pluralize } from "./utils.ts";
import type { IntroductionReport, ReportFinding } from "./types.ts";

const seconds = (value: number): string => Number(value.toFixed(1)) + " s";

const range = (f: ReportFinding): string =>
    formatTimeInput(Math.round(f.Start ?? 0)) + " to " + formatTimeInput(Math.round(f.End ?? 0));

const length = (f: ReportFinding): string => seconds((f.End ?? 0) - (f.Start ?? 0));

const chapter = (f: ReportFinding): string => `The chapter "${f.ChapterName ?? ""}"`;

// 0 stands for an episode without a number.
const other = (f: ReportFinding): string =>
    f.OtherEpisodeNumber ? "episode " + f.OtherEpisodeNumber : "another episode";

const REASONS: Record<string, (f: ReportFinding) => string> = {
    HasIntroduction: (f) => `This item already has an introduction from ${range(f)}.`,
    NotReady: () =>
        "Jellyfin has not finished reading this item. It is analyzed once its runtime and season are known.",
    MissingEpisode: () => "Jellyfin lists this episode as missing, so there is no file to analyze.",
    LibraryDisabled: () => "Intro Skipper is turned off for this library in Jellyfin's library settings.",
    FileMissing: () => "The media file is not on disk.",
    Excluded: () => "An exclusion in the plugin settings matches this item.",
    ScanDisabled: () => "Introduction scanning is turned off in the plugin settings.",
    SeasonActionNone: () => "Introduction analysis is set to None for this season.",
    SpecialsNotScanned: () => "Automatic scans skip specials. Scan this season by hand to analyze them.",
    FileReplaced: () => "The media file was replaced after the last analysis. Scan the season again.",
    ChaptersUnreadable: () =>
        "The chapters in the media file could not be read, so analysis skips this item.",
    ChapterMatchingOff: () => "Chapter matching has no usable introduction pattern.",
    NoChapters: () => "The item has no chapters.",
    NoChapterNameMatched: () => "No chapter name matches the introduction pattern.",
    ChapterTooShort: (f) =>
        `${chapter(f)} matches but lasts ${length(f)}. The minimum is ${seconds(f.Limit ?? 0)}.`,
    ChapterTooLong: (f) =>
        `${chapter(f)} matches but lasts ${length(f)}. The maximum is ${seconds(f.Limit ?? 0)}.`,
    ChapterNextToMatch: (f) =>
        `${chapter(f)} matches, but so does the next chapter, so neither boundary is certain.`,
    ChapterRemovedByOffsets: (f) =>
        `A chapter matches from ${range(f)}, but the start and end offsets leave nothing of it.`,
    ChapterMatched: (f) => `A chapter matches from ${range(f)}.`,
    MovieNotCompared: () => "Movies are not compared by audio, so only chapters can give an introduction.",
    ChromaprintUnavailable: () => "The installed FFmpeg cannot fingerprint audio.",
    NoOtherEpisodes: () =>
        "The season has no other episode to compare the audio with. Excluded episodes, missing files and ones Jellyfin has not read yet do not count.",
    FingerprintFailed: () => "Fingerprinting this item's audio failed. The Jellyfin log has the error.",
    FingerprintMissing: () =>
        "This item has no saved audio fingerprint for the current settings, so its audio was not compared.",
    OtherFingerprintsMissing: () =>
        "No other episode has a saved audio fingerprint for the current settings.",
    NoSharedAudio: () => "No compared episode shares audio with this one.",
    SharedAudioTooShort: (f) =>
        `The longest audio shared with ${other(f)} lasts ${length(f)}. The minimum is ${seconds(f.Limit ?? 0)}.`,
    OtherEpisodesMatch: () =>
        "Other episodes of this season do share an introduction. This one may have a different one, none, or another audio track.",
    NoEpisodesMatch: (f) =>
        `The other episodes do not match each other either (${pluralize(f.ComparedPairs ?? 0, "pair")} checked). Each may have a different introduction, or none. Only named chapters can mark those.`,
    SharedAudioTooLong: (f) =>
        `The audio shared with ${other(f)} lasts ${length(f)}. The maximum is ${seconds(f.Limit ?? 0)}.`,
    SharedAudioMatched: (f) => `The audio matches ${other(f)} from ${range(f)}.`,
    BlockedByDeletedSegment: () =>
        "That range was deleted before, so scans do not add it again. Restore it under Edit.",
    ConsensusNotChecked: () =>
        "This season also needs several nearby episodes to agree, which this report does not check.",
};

// Findings that leave nothing for a rescan to explain.
const FINAL = new Set([
    "HasIntroduction",
    "NotReady",
    "MissingEpisode",
    "LibraryDisabled",
    "FileMissing",
    "Excluded",
    "ScanDisabled",
    "SeasonActionNone",
    "FileReplaced",
    "ChaptersUnreadable",
]);

/** The report as sentences, in order. A reason this version does not know is shown by its code. */
export function reportLines(report: IntroductionReport): string[] {
    const lines = report.Findings.map((f) => REASONS[f.Reason]?.(f) ?? f.Reason);
    if (report.ComparedEpisodes > 0) {
        lines.push(
            `Compared with ${report.ComparedEpisodes} of ${pluralize(report.OtherEpisodes, "other episode")}, using saved fingerprints.`,
        );
    }

    if (report.Findings.some((f) => FINAL.has(f.Reason))) return lines;

    const last = report.Findings.at(-1)?.Reason;
    if (last === "BlockedByDeletedSegment") return lines;
    const matched = last === "ChapterMatched" || last === "SharedAudioMatched";
    if (report.Record === "None") {
        lines.push(
            "There is no analysis on record: the item was never scanned, was reset, or its last scan failed.",
        );
    } else if (report.Record === "OtherSettings") {
        lines.push("The last analysis used other settings, so a new scan can give another result.");
    } else if (matched) {
        lines.push("The last scan did not store this match. Scan the season again.");
    }
    return lines;
}

/** Which item the report is about, without its title, since people paste it into public issues. */
export function reportSubject(report: IntroductionReport): string {
    if (report.SeasonNumber == null || report.EpisodeNumber == null) return report.ItemId;
    const pad = (value: number): string => String(value).padStart(2, "0");
    return `S${pad(report.SeasonNumber)}E${pad(report.EpisodeNumber)} (${report.ItemId})`;
}

/** The report as Markdown, with the reason codes for whoever reads the issue. */
export function reportMarkdown(report: IntroductionReport): string {
    return [
        "### Introduction report: " + reportSubject(report),
        "",
        ...reportLines(report).map((line) => "- " + line),
        "",
        `Codes: ${report.Findings.map((f) => f.Reason).join(", ")}; record: ${report.Record}`,
    ].join("\n");
}
