import type { ShowItem, SeasonItem, EpisodeItem, Tab } from "../types.ts";
import { createNavState } from "./timestamp-nav.ts";
import { getDisabledItemIds } from "./timestamp-data.ts";
import {
    getAllShows,
    getEpisodes,
    getLibraries,
    getSeasons,
    getShowPage,
    SHOW_PAGE_SIZE,
} from "../store/jellyfin-client.ts";
import * as api from "../store/api.ts";
import { el } from "../components/dom.ts";
import { errorText, pluralize, showTitle } from "../utils.ts";
import { abortable, childScope, ignoreAbort, isAbortError } from "../lifecycle.ts";
import { breadcrumbNav, type BreadcrumbSegment } from "../components/breadcrumb-nav.ts";
import { seasonTabs } from "../components/season-tabs.ts";
import { episodeList } from "../components/episode-list.ts";
import type { StatusState } from "../components/async-feedback.ts";
import { actionBar } from "../components/action-bar.ts";
import { clickableCard } from "../components/clickable-card.ts";
import { appendManageToggle } from "../components/manage-bar.ts";

export const timestampsTab: Tab = {
    id: "timestamps",
    label: "Timestamps",
    render(container, signal) {
        createTimestampsBrowser(container, signal);
    },
};

/**
 * Three nested lifetimes: the tab (`signal`), the current view (all libraries,
 * one library's shows, or one show's episodes) and, inside an episodes view,
 * the current season panel. Navigating aborts the view scope; switching seasons
 * aborts the panel scope. Requests take the innermost signal, so a stale
 * continuation stops at its next await instead of drawing into the new view.
 */
function createTimestampsBrowser(container: HTMLElement, signal: AbortSignal): void {
    const nav$ = createNavState(signal);
    let viewScope = childScope(signal);
    let panelScope = childScope(viewScope.signal);
    let currentSeasonTabs: ReturnType<typeof seasonTabs> | null = null;
    let currentSeasons: SeasonItem[] = [];

    const contentEl = el("div", { className: "ts-view" });
    const libraryOffsets = new Map<string, number>();

    const nav = breadcrumbNav({
        segments: [{ label: "All Libraries" }],
        getShows: getAllShows,
        onSearchSelect: (show) => {
            void navigateToShow(show).catch(ignoreAbort);
        },
        signal,
    });

    const epList = episodeList(signal);
    const actions = actionBar({
        onScanComplete: () => refreshUnlessEditing(),
        signal,
    });

    const panelEl = el("section", { className: "ts-season-panel", id: "timestamps-season-panel" });
    panelEl.tabIndex = -1;
    panelEl.append(actions.container, epList.container);

    container.append(nav.container, contentEl);

    void navigateToLibraries().catch(ignoreAbort);

    function nextView(): AbortSignal {
        viewScope.abort();
        viewScope = childScope(signal);
        panelScope = childScope(viewScope.signal);
        return viewScope.signal;
    }

    function nextPanel(): AbortSignal {
        panelScope.abort();
        panelScope = childScope(viewScope.signal);
        return panelScope.signal;
    }

    function statusLine(message: string, state?: StatusState): HTMLElement {
        const attrs: Record<string, string> = { className: "ts-status-msg" };
        if (state) {
            attrs["data-state"] = state;
        }
        return el("div", attrs, message);
    }

    function setPanelTabState(tabId: string | null): void {
        if (tabId) {
            panelEl.setAttribute("role", "tabpanel");
            panelEl.setAttribute("aria-labelledby", tabId);
        } else {
            panelEl.removeAttribute("role");
            panelEl.removeAttribute("aria-labelledby");
        }
    }

    function setPanelBusy(isBusy: boolean): void {
        panelEl.setAttribute("aria-busy", String(isBusy));
    }

    function resetViewContent(): void {
        currentSeasonTabs = null;
        currentSeasons = [];
        epList.clear();
        contentEl.replaceChildren();
        setPanelBusy(false);
        setPanelTabState(null);
        actions.toggle(false);
    }

    async function navigateToLibraries(): Promise<void> {
        const view = nextView();

        nav$.setState({ view: "libraries" });
        resetViewContent();
        updateBreadcrumbs();

        nav$.showDashboardLoading();
        try {
            const libraries = await abortable(getLibraries(), view);

            for (const lib of libraries) {
                const countEl = el(
                    "span",
                    { className: "ts-episode-runtime" },
                    "Loading items…",
                );
                void getShowPage(lib.Id, lib.Name, 0, view).then(
                    ({ total }) => {
                        if (!view.aborted) countEl.textContent = pluralize(total, "item");
                    },
                    () => {
                        if (!view.aborted) countEl.textContent = "Unavailable";
                    },
                );

                const card = clickableCard({
                    title: lib.Name,
                    subtitle: countEl,
                    onClick: () => {
                        void navigateToShows(lib.Id, lib.Name).catch(ignoreAbort);
                    },
                });

                contentEl.append(card);
            }
        } catch (err) {
            if (isAbortError(err)) throw err;
            contentEl.append(
                statusLine("Failed to load libraries: " + errorText(err), "error"),
            );
        } finally {
            nav$.hideDashboardLoading();
        }
    }

    async function navigateToShows(
        libraryId: string,
        libraryName: string,
        offset = libraryOffsets.get(libraryId) ?? 0,
    ): Promise<void> {
        const view = nextView();

        nav$.setState({ view: "shows", libraryId, libraryName });
        resetViewContent();
        updateBreadcrumbs();

        contentEl.append(statusLine("Loading shows…"));
        let page;
        try {
            page = await abortable(getShowPage(libraryId, libraryName, offset, view), view);
        } catch (err) {
            if (isAbortError(err)) throw err;
            contentEl.replaceChildren(statusLine("Failed to load shows: " + errorText(err), "error"));
            return;
        }

        if (page.shows.length === 0) {
            if (offset > 0) return navigateToShows(libraryId, libraryName, 0);
            contentEl.replaceChildren(statusLine("No shows found in this library."));
            return;
        }

        libraryOffsets.set(libraryId, offset);
        const changePage = (start: number) => {
            void navigateToShows(libraryId, libraryName, start)
                .then(() => contentEl.querySelector<HTMLElement>(".ts-episode-card-button")?.focus())
                .catch(ignoreAbort);
        };
        contentEl.replaceChildren();
        if (page.total > SHOW_PAGE_SIZE) {
            contentEl.append(pageControls(offset, page.total, changePage));
        }
        for (const show of page.shows) {
            const card = clickableCard({
                title: showTitle(show),
                subtitle: show.Type,
                onClick: () => {
                    void navigateToShow(show).catch(ignoreAbort);
                },
            });
            contentEl.append(card);
        }
        if (page.total > SHOW_PAGE_SIZE) {
            contentEl.append(pageControls(offset, page.total, changePage));
        }
    }

    async function navigateToShow(show: ShowItem): Promise<void> {
        const view = nextView();

        resetViewContent();

        if (show.Type === "Movie") {
            nav$.setState({ view: "episodes", show, seasonId: show.Id, seasonName: "" });
            updateBreadcrumbs();

            const movieBar = el("div", { className: "ts-season-bar" });
            appendManageToggle(movieBar, {
                managePanelId: actions.container.id,
                onManageToggle: (open) => actions.toggle(open),
            });

            contentEl.append(movieBar, panelEl);
            await loadMovieEpisodes(show);
            return;
        }

        nav$.showDashboardLoading();
        try {
            const seasons = await getSeasons(show.Id, view);

            if (seasons.length === 0) {
                contentEl.append(statusLine("No seasons found."));
                return;
            }

            const firstSeason = seasons[0];
            currentSeasons = seasons;
            nav$.setState({
                view: "episodes",
                show,
                seasonId: firstSeason.Id,
                seasonName: firstSeason.Name,
            });
            updateBreadcrumbs();

            currentSeasonTabs = seasonTabs({
                seasons,
                activeSeasonId: firstSeason.Id,
                panelId: panelEl.id,
                managePanelId: actions.container.id,
                onSeasonSelect: (season) => {
                    void switchSeason(show, season).catch(ignoreAbort);
                },
                onManageToggle: (open) => actions.toggle(open),
            });

            setPanelTabState(currentSeasonTabs.getTabId(firstSeason.Id));
            contentEl.append(currentSeasonTabs.container, panelEl);

            await loadSeasonEpisodes(show, firstSeason, seasons);
        } catch (err) {
            if (isAbortError(err)) throw err;
            contentEl.append(
                statusLine("Failed to load seasons: " + errorText(err), "error"),
            );
        } finally {
            nav$.hideDashboardLoading();
        }
    }

    async function switchSeason(show: ShowItem, season: SeasonItem): Promise<void> {
        if (signal.aborted) return;

        nav$.setState({ view: "episodes", show, seasonId: season.Id, seasonName: season.Name });
        setPanelTabState(currentSeasonTabs?.getTabId(season.Id) ?? null);
        updateBreadcrumbs();
        await loadSeasonEpisodes(show, season, currentSeasons);
    }

    async function loadSeasonEpisodes(
        show: ShowItem,
        season: SeasonItem,
        seriesSeasons: readonly SeasonItem[] = currentSeasons,
    ): Promise<void> {
        const panel = nextPanel();
        // Scan and Erase target this season from now on, even if its episodes
        // never arrive.
        void actions
            .loadForSeason(show.Id, season.Id, false, panel, seriesSeasons)
            .catch(ignoreAbort);

        setPanelBusy(true);
        epList.clear();
        epList.setStatus("Loading episodes…");
        actions.toggle(false);

        nav$.showDashboardLoading();
        try {
            const [episodes, disabledItemIds] = await Promise.all([
                getEpisodes(show.Id, season.Id, panel),
                getDisabledItemIds(season.Id, panel),
            ]);

            if (episodes.length === 0) {
                epList.setStatus("No episodes found.");
                return;
            }

            epList.render({
                episodes,
                disable: disableOption(disabledItemIds),
                signal: panel,
            });
            warnDisableStateUnknown(
                disabledItemIds,
                "Failed to load media-segment settings; the enable/disable toggles are hidden.",
            );
        } catch (err) {
            if (isAbortError(err)) throw err;
            epList.setStatus("Failed to load episodes: " + errorText(err), "error");
        } finally {
            if (!panel.aborted) {
                setPanelBusy(false);
            }
            nav$.hideDashboardLoading();
        }
    }

    async function loadMovieEpisodes(show: ShowItem): Promise<void> {
        const panel = nextPanel();
        void actions.loadForSeason(show.Id, show.Id, true, panel).catch(ignoreAbort);

        setPanelBusy(true);
        epList.clear();
        epList.setStatus("Loading timestamps…");
        actions.toggle(false);

        nav$.showDashboardLoading();
        try {
            const movieEp: EpisodeItem = {
                Id: show.Id,
                Name: show.Name,
                IndexNumber: null,
                RunTimeTicks: null,
                SeriesName: null,
            };

            const [result, disabledItemIds] = await Promise.all([
                api.getEpisodeSegments(show.Id, panel),
                // A movie's season-state key is its own ID.
                getDisabledItemIds(show.Id, panel),
            ]);

            epList.render({
                episodes: [movieEp],
                movieSegments: result,
                disable: disableOption(disabledItemIds),
                signal: panel,
            });
            warnDisableStateUnknown(
                disabledItemIds,
                "Failed to load media-segment settings; the enable/disable toggle is hidden.",
            );
        } catch (err) {
            if (isAbortError(err)) throw err;
            epList.setStatus("Failed to load timestamps: " + errorText(err), "error");
        } finally {
            if (!panel.aborted) {
                setPanelBusy(false);
            }
            nav$.hideDashboardLoading();
        }
    }

    // Maps the fetched disabled ids to the episode list's disable option. Null
    // (state unknown) hides the toggles rather than rendering a fabricated
    // all-enabled state; warnDisableStateUnknown surfaces the failure after render.
    function disableOption(
        disabledItemIds: string[] | null,
    ): { ids: string[]; onChange: (itemId: string, disabled: boolean) => Promise<void> } | undefined {
        return disabledItemIds === null
            ? undefined
            : { ids: disabledItemIds, onChange: updateItemDisabled };
    }

    function warnDisableStateUnknown(disabledItemIds: string[] | null, message: string): void {
        if (disabledItemIds === null) {
            epList.setStatus(message, "error");
        }
    }

    async function updateItemDisabled(itemId: string, disabled: boolean): Promise<void> {
        const result = await api.setItemDisabled(itemId, disabled);
        if (!result.ok) {
            // The toggle handler owns the user-facing message; this is only a signal.
            throw new Error("setItemDisabled failed");
        }
    }

    // Reloads the panel after a scan or erase changed the stored segments.
    // When an inline editor holds unsaved typed input, the reload is withheld
    // behind an explicit button so it cannot silently discard those edits.
    async function refreshUnlessEditing(): Promise<void> {
        if (epList.hasUnsavedEdits()) {
            epList.setStatus(
                "Results changed on the server. An editor has unsaved changes.",
                "warning",
                {
                    label: "Refresh",
                    onClick: () => {
                        void refreshEpisodes().catch(ignoreAbort);
                    },
                },
            );
            return;
        }
        await refreshEpisodes();
    }

    async function refreshEpisodes(): Promise<void> {
        const state = nav$.getState();
        if (signal.aborted || state.view !== "episodes") return;

        const { show, seasonId, seasonName } = state;
        if (show.Type === "Movie") {
            await loadMovieEpisodes(show);
            return;
        }

        const season: SeasonItem = { Id: seasonId, Name: seasonName, IndexNumber: null };
        await loadSeasonEpisodes(show, season, currentSeasons);
    }

    function updateBreadcrumbs(): void {
        const state = nav$.getState();
        const segments: BreadcrumbSegment[] = [];

        segments.push({
            label: "All Libraries",
            onClick:
                state.view !== "libraries"
                    ? () => {
                          void navigateToLibraries().catch(ignoreAbort);
                      }
                    : undefined,
        });

        if (state.view === "shows" || state.view === "episodes") {
            const libName = state.view === "shows" ? state.libraryName : state.show.LibraryName;
            const libId = state.view === "shows" ? state.libraryId : state.show.LibraryId;

            segments.push({
                label: libName,
                onClick:
                    state.view !== "shows"
                        ? () => {
                              void navigateToShows(libId, libName).catch(ignoreAbort);
                          }
                        : undefined,
            });
        }

        if (state.view === "episodes") {
            const show = state.show;
            segments.push({
                label: showTitle(show),
                onClick:
                    show.Type !== "Movie"
                        ? () => {
                              void navigateToShow(show).catch(ignoreAbort);
                          }
                        : undefined,
            });

            if (show.Type !== "Movie" && state.seasonName) {
                segments.push({ label: state.seasonName });
            }
        }

        nav.updateSegments(segments);
    }
}

function pageControls(offset: number, total: number, changePage: (start: number) => void): HTMLElement {
    const controls = el("nav", { className: "ts-page-controls", "aria-label": "Library pages" });
    const prev = el("button", { type: "button" }, "Previous");
    const next = el("button", { type: "button" }, "Next");
    prev.disabled = offset === 0;
    next.disabled = offset + SHOW_PAGE_SIZE >= total;
    prev.addEventListener("click", () => changePage(offset - SHOW_PAGE_SIZE));
    next.addEventListener("click", () => changePage(offset + SHOW_PAGE_SIZE));

    const range = el("select", { "aria-label": "Library item range" });
    for (let start = 0; start < total; start += SHOW_PAGE_SIZE) {
        const end = Math.min(start + SHOW_PAGE_SIZE, total);
        range.append(el("option", { value: String(start) }, `${start + 1}–${end} of ${total}`));
    }
    range.value = String(offset);
    range.addEventListener("change", () => changePage(Number(range.value)));
    controls.append(prev, range, next);
    return controls;
}
