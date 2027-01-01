import { getJson } from "./api.ts";
import { isAbortError } from "../lifecycle.ts";
import { mapWithConcurrency } from "../utils.ts";
import type {
    JellyfinItemsResponse,
    JellyfinLibraryItem,
    JellyfinMediaItem,
    JellyfinSeasonItem,
    JellyfinEpisodeItem,
    LibraryInfo,
    ShowItem,
    SeasonItem,
    EpisodeItem,
    SupportedCollectionType,
} from "../types.ts";

// Libraries whose collection type explicitly targets movies or TV shows, plus
// "folders" and untyped (null/undefined) views which cover VFS-backed libraries
// that Jellyfin exposes without a specific CollectionType but may still contain
// shows and movies analysed by the plugin.
const SUPPORTED_COLLECTION_TYPES = new Set<string>(["movies", "tvshows", "folders"]);

function isSupportedCollectionType(
    collectionType: string | null | undefined,
): collectionType is SupportedCollectionType {
    return collectionType == null || SUPPORTED_COLLECTION_TYPES.has(collectionType);
}

const LISTING_TTL_MS = 60_000;
export const SHOW_PAGE_SIZE = 100;

type Listing<T> = { loadedAt: number; value: Promise<T> };
type ShowPage = { shows: ShowItem[]; total: number };

function isFresh<T>(listing: Listing<T>): boolean {
    return Date.now() - listing.loadedAt < LISTING_TTL_MS;
}

let librariesCache: Listing<LibraryInfo[]> | undefined;
const showsByLibrary = new Map<string, Listing<ShowPage> & { loadingAll?: Promise<ShowPage> }>();
let listings = new AbortController();

export function clearListings(): void {
    listings.abort();
    listings = new AbortController();
    librariesCache = undefined;
    showsByLibrary.clear();
}

export function getLibraries(): Promise<LibraryInfo[]> {
    if (librariesCache && isFresh(librariesCache)) return librariesCache.value;

    const loading = getJson<JellyfinItemsResponse<JellyfinLibraryItem>>(
        "UserViews",
        listings.signal,
    ).then((result) => {
        if (!result.ok) {
            if (librariesCache?.value === loading) librariesCache = undefined;
            console.error("Failed to load libraries", result.error);
            return [];
        }
        return (result.data?.Items ?? [])
            .filter((item) => item.Id && isSupportedCollectionType(item.CollectionType))
            .map((item) => ({
                Id: item.Id!,
                Name: item.Name ?? "Unknown",
                CollectionType: (item.CollectionType ?? null) as SupportedCollectionType,
            }));
    });
    librariesCache = { loadedAt: Date.now(), value: loading };
    return loading;
}

async function fetchShows(
    libraryId: string,
    libraryName: string,
    start: number | undefined,
    signal: AbortSignal,
): Promise<ShowPage> {
    const params = new URLSearchParams({
        parentId: libraryId,
        includeItemTypes: "Series,Movie",
        sortBy: "SortName",
        sortOrder: "Ascending",
        recursive: "true",
        // Keep collection members visible so movies in box sets can be edited
        // individually in the timestamps browser.
        collapseBoxSetItems: "false",
        // The listing needs names and years only; thumbnails are built by URL.
        enableImages: "false",
        enableUserData: "false",
    });
    if (start !== undefined) {
        params.set("startIndex", String(start));
        params.set("limit", String(SHOW_PAGE_SIZE));
        params.set("enableTotalRecordCount", "true");
    }
    const result = await getJson<JellyfinItemsResponse<JellyfinMediaItem>>(
        `Items?${params.toString()}`,
        signal,
    );
    if (!result.ok) throw new Error(result.error);
    const shows = (result.data?.Items ?? [])
        .filter((item) => item.Id)
        .map((item) => ({
            Id: item.Id!,
            Name: item.Name ?? "Unknown",
            ProductionYear: item.ProductionYear ?? null,
            Type: item.Type === "Movie" ? "Movie" : "Series",
            LibraryId: libraryId,
            LibraryName: libraryName,
        }));
    return { shows, total: result.data?.TotalRecordCount ?? shows.length };
}

async function listingFor(libraryId: string, libraryName: string, all: boolean): Promise<ShowPage> {
    const { signal } = listings;
    const cached = showsByLibrary.get(libraryId);
    if (cached && isFresh(cached)) {
        const page = await cached.value;
        if (!all || page.shows.length >= page.total) return page;
        signal.throwIfAborted();
        if (cached.loadingAll) return cached.loadingAll;
        const loading = fetchShows(libraryId, libraryName, undefined, signal);
        cached.loadingAll = loading;
        try {
            const complete = await loading;
            cached.value = loading;
            cached.loadedAt = Date.now();
            return complete;
        } finally {
            cached.loadingAll = undefined;
        }
    }

    const loading = fetchShows(libraryId, libraryName, all ? undefined : 0, signal);
    showsByLibrary.set(libraryId, { loadedAt: Date.now(), value: loading });
    loading.catch(() => {
        if (showsByLibrary.get(libraryId)?.value === loading) showsByLibrary.delete(libraryId);
    });
    return loading;
}

export async function getShowPage(
    libraryId: string,
    libraryName: string,
    start: number,
    signal: AbortSignal,
): Promise<ShowPage> {
    const { shows, total } = await listingFor(libraryId, libraryName, false);
    if (start === 0 && shows.length <= SHOW_PAGE_SIZE) return { shows, total };
    if (start < shows.length) {
        return { shows: shows.slice(start, start + SHOW_PAGE_SIZE), total };
    }
    return fetchShows(libraryId, libraryName, start, signal);
}

export async function getAllShows(): Promise<ShowItem[]> {
    const { signal } = listings;
    const libraries = await getLibraries();
    const groups = await mapWithConcurrency(libraries, 4, async (library) => {
        signal.throwIfAborted();
        try {
            return (await listingFor(library.Id, library.Name, true)).shows;
        } catch (err) {
            if (isAbortError(err)) throw err;
            console.error("Failed to load shows for library", library.Id, err);
            return [];
        }
    });
    return groups.flat();
}

export async function getSeasons(seriesId: string, signal?: AbortSignal): Promise<SeasonItem[]> {
    const result = await getJson<JellyfinItemsResponse<JellyfinSeasonItem>>(
        `Shows/${encodeURIComponent(seriesId)}/Seasons?enableImages=false&enableUserData=false`,
        signal,
    );
    if (!result.ok) {
        console.error("Failed to load seasons for series", seriesId, result.error);
        return [];
    }
    return (result.data?.Items ?? [])
        .filter((item) => item.Id)
        .map((item) => ({
            Id: item.Id!,
            Name: item.Name ?? "Unknown",
            IndexNumber: item.IndexNumber ?? null,
        }));
}

export async function getEpisodes(
    seriesId: string,
    seasonId: string,
    signal?: AbortSignal,
): Promise<EpisodeItem[]> {
    const params = new URLSearchParams({
        seasonId,
        enableImages: "false",
        enableUserData: "false",
    });
    const result = await getJson<JellyfinItemsResponse<JellyfinEpisodeItem>>(
        `Shows/${encodeURIComponent(seriesId)}/Episodes?${params.toString()}`,
        signal,
    );
    if (!result.ok) {
        console.error("Failed to load episodes for series", seriesId, result.error);
        return [];
    }
    return (result.data?.Items ?? [])
        .filter((item) => item.Id)
        .map((item) => ({
            Id: item.Id!,
            Name: item.Name ?? "Unknown",
            IndexNumber: item.IndexNumber ?? null,
            RunTimeTicks: item.RunTimeTicks ?? null,
            SeriesName: item.SeriesName ?? null,
        }));
}

export function getImageUrl(itemId: string, height = 60): string {
    return (
        window.ApiClient.serverAddress() +
        "/Items/" +
        itemId +
        "/Images/Primary?fillHeight=" +
        height +
        "&quality=90"
    );
}
