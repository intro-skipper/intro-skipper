import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { reportLines, reportMarkdown } from "../src/report-text.ts";

const report = (findings, extra = {}) => ({
    ItemId: "0a1b",
    SeasonNumber: 1,
    EpisodeNumber: 7,
    Record: "Current",
    ComparedEpisodes: 0,
    OtherEpisodes: 0,
    Findings: findings,
    ...extra,
});

test("every server reason has its own sentence", () => {
    const source = readFileSync(
        new URL("../../IntroSkipper/Data/ReportReason.cs", import.meta.url),
        "utf8",
    );
    const reasons = [...source.matchAll(/^ {4}(\w+),/gm)].map((match) => match[1]);
    assert.ok(reasons.length > 20);

    for (const Reason of reasons) assert.notEqual(reportLines(report([{ Reason }]))[0], Reason);
});

test("a refused length is worded with its limit and the other episode", () => {
    const lines = reportLines(
        report(
            [{ Reason: "SharedAudioTooShort", Start: 49.6, End: 59.42, Limit: 15, OtherEpisodeNumber: 4 }],
            { ComparedEpisodes: 3, OtherEpisodes: 11 },
        ),
    );

    assert.deepEqual(lines, [
        "The longest audio shared with episode 4 lasts 9.8 s. The minimum is 15 s.",
        "Compared with 3 of 11 other episodes, using saved fingerprints.",
    ]);
});

test("a season without any match says how many pairs were checked", () => {
    const line = reportLines(report([{ Reason: "NoEpisodesMatch", ComparedPairs: 1 }]))[0];

    assert.match(line, /do not match each other either \(1 pair checked\)/);
});

test("a match that is not stored asks for a scan, a blocked one does not", () => {
    const match = { Reason: "ChapterMatched", Start: 20, End: 60 };

    assert.match(reportLines(report([match])).at(-1), /Scan the season again/);
    assert.match(
        reportLines(report([match, { Reason: "BlockedByDeletedSegment" }], { Record: "None" })).at(-1),
        /deleted before/,
    );
});

test("a movie, whose numbers Jellyfin leaves out of the response, is named by id", () => {
    const { SeasonNumber, EpisodeNumber, ...movie } = report([{ Reason: "MovieNotCompared" }]);

    assert.match(reportMarkdown(movie), /^### Introduction report: 0a1b$/m);
});

test("the copied report names the item by number and id and keeps the codes", () => {
    const markdown = reportMarkdown(report([{ Reason: "NoChapters" }]));

    assert.match(markdown, /^### Introduction report: S01E07 \(0a1b\)$/m);
    assert.match(markdown, /^Codes: NoChapters; record: Current$/m);
});
