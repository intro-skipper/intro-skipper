import assert from "node:assert/strict";
import test from "node:test";
import { clearListings, getAllShows, getShowPage } from "../src/store/jellyfin-client.ts";

globalThis.window = {
    ApiClient: {
        serverAddress: () => "http://jellyfin",
        accessToken: () => "",
    },
};

const signal = new AbortController().signal;
const requests = [];

test.beforeEach(() => {
    clearListings();
    requests.length = 0;
    globalThis.fetch = async (url) => {
        const { pathname, searchParams } = new URL(url);
        if (pathname === "/UserViews") {
            return Response.json({
                Items: [{ Id: "tv", Name: "TV" }, { Id: "films", Name: "Films" }],
            });
        }
        const id = searchParams.get("parentId");
        const total = id === "tv" ? 237 : 1;
        const start = Number(searchParams.get("startIndex"));
        const limit = Number(searchParams.get("limit") ?? total);
        requests.push({ id, start, limit });
        return Response.json({
            TotalRecordCount: total,
            Items: Array.from({ length: Math.min(limit, total - start) }, (_, i) => ({
                Id: `${id}-${start + i}`,
                Type: id === "tv" ? "Series" : "Movie",
                Name: `Title ${start + i}`,
            })),
        });
    };
});

test("library count and opening the library share one bounded request", async () => {
    const [count, first] = await Promise.all([
        getShowPage("tv", "TV", 0, signal),
        getShowPage("tv", "TV", 0, signal),
    ]);
    assert.equal(count.total, 237);
    assert.equal(first.shows.length, 100);
    const last = await getShowPage("tv", "TV", 200, signal);
    assert.equal(last.shows.length, 37);
    assert.equal(last.shows.at(-1).Id, "tv-236");
    assert.deepEqual(requests, [
        { id: "tv", start: 0, limit: 100 },
        { id: "tv", start: 200, limit: 100 },
    ]);
});

test("search and suggestions share a full listing without truncating later results", async () => {
    await getShowPage("tv", "TV", 0, signal);
    await getShowPage("films", "Films", 0, signal);
    const [search, suggestions] = await Promise.all([getAllShows(), getAllShows()]);
    assert.equal(search.length, 238);
    assert.equal(suggestions[236].Id, "tv-236");
    assert.equal(search[237].LibraryName, "Films");
    const middle = await getShowPage("tv", "TV", 100, signal);
    assert.equal(middle.shows[0].Id, "tv-100");
    assert.equal(middle.shows.at(-1).Id, "tv-199");
    assert.deepEqual(requests.map(({ id }) => id), ["tv", "films", "tv"]);
});

test("page teardown aborts shared reads and a remount fetches fresh listings", async () => {
    await getShowPage("tv", "TV", 0, signal);
    const originalFetch = globalThis.fetch;
    globalThis.fetch = (_, { signal }) => new Promise((_, reject) => {
        signal.addEventListener("abort", () => reject(signal.reason), { once: true });
    });
    const pending = getShowPage("films", "Films", 0, signal);
    clearListings();
    await assert.rejects(pending, { name: "AbortError" });
    globalThis.fetch = originalFetch;
    await getShowPage("tv", "TV", 0, signal);
    assert.equal(requests.length, 2);
});

test("a failed full listing does not pass off other libraries as a complete search", async () => {
    await getShowPage("tv", "TV", 0, signal);
    const originalFetch = globalThis.fetch;
    globalThis.fetch = (url, init) => new URL(url).searchParams.get("parentId") === "tv"
        ? Response.json({ title: "TV unavailable" }, { status: 503 })
        : originalFetch(url, init);

    await assert.rejects(getAllShows(), /TV unavailable/);
    globalThis.fetch = originalFetch;
    assert.equal((await getAllShows()).length, 238);
});

test("a timed-out read fails even when the browser reports it as an abort", async (t) => {
    const timeout = new AbortController();
    const timer = t.mock.method(AbortSignal, "timeout", () => timeout.signal);
    const originalFetch = globalThis.fetch;
    globalThis.fetch = (_, { signal }) => new Promise((_, reject) => {
        signal.addEventListener("abort", () => {
            // Firefox and WebKit reject a timed-out fetch with an AbortError.
            reject(new DOMException("The operation was aborted.", "AbortError"));
        }, { once: true });
    });
    const search = getAllShows();
    timeout.abort(new DOMException("The operation timed out.", "TimeoutError"));
    await assert.rejects(search, /The operation timed out/);
    timer.mock.restore();
    globalThis.fetch = originalFetch;
    assert.equal((await getAllShows()).length, 238);
    assert.equal(requests.length, 2);
});

test("a stalled request times out without poisoning the next search", async (t) => {
    const timeout = new AbortController();
    const timer = t.mock.method(AbortSignal, "timeout", () => timeout.signal);
    const originalFetch = globalThis.fetch;
    globalThis.fetch = (_, { signal }) => new Promise((_, reject) => {
        signal.addEventListener("abort", () => reject(signal.reason), { once: true });
    });
    const search = getAllShows();
    timeout.abort(new DOMException("Listing timed out", "TimeoutError"));
    await assert.rejects(search, /Listing timed out/);
    timer.mock.restore();
    globalThis.fetch = originalFetch;
    assert.equal((await getAllShows()).length, 238);
});
