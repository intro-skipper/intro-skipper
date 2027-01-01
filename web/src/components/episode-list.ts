import { el } from "./dom.ts";
import { formatTime, pluralize } from "../utils.ts";
import { childScope, ignoreAbort } from "../lifecycle.ts";
import * as api from "../store/api.ts";
import { getImageUrl } from "../store/jellyfin-client.ts";
import { MODE_OPTIONS, segmentEditor, sortSegments, sourceBadgeText } from "./segment-editor.ts";
import type { StatusState } from "./async-feedback.ts";
import type { EpisodeItem, SegmentDto, ApiResult } from "../types.ts";

/** Delay before filtering the episode list (ms). */
const FILTER_DEBOUNCE_MS = 120;
const SEGMENT_FETCH_CONCURRENCY = 6;

/** One season's worth of episodes. `signal` is the season panel's lifetime. */
type EpisodeListView = {
    episodes: EpisodeItem[];
    movieSegments?: ApiResult<SegmentDto[]>;
    disable?: {
        ids: string[];
        onChange: (itemId: string, disabled: boolean) => Promise<void>;
    };
    signal: AbortSignal;
};

function visibleSegmentLoader(signal: AbortSignal) {
    const loads = new Map<Element, () => Promise<void>>();
    const ready = new Set<Element>();
    let active = 0;
    const observer = new IntersectionObserver(
        (entries) => {
            for (const { target, isIntersecting } of entries) {
                if (isIntersecting && loads.has(target)) ready.add(target);
                else ready.delete(target);
            }
            drain();
        },
        { rootMargin: "800px 0px" },
    );

    function drain(): void {
        for (const card of ready) {
            if (active >= SEGMENT_FETCH_CONCURRENCY || signal.aborted) return;
            const load = loads.get(card)!;
            observer.unobserve(card);
            loads.delete(card);
            ready.delete(card);
            active++;
            void load().catch(ignoreAbort).finally(() => {
                active--;
                drain();
            });
        }
    }

    signal.addEventListener(
        "abort",
        () => {
            observer.disconnect();
            ready.clear();
            loads.clear();
        },
        { once: true },
    );

    return (card: HTMLElement, load: () => Promise<void>) => {
        loads.set(card, load);
        observer.observe(card);
    };
}

/**
 * The filterable episode cards of the Timestamps browser. `signal` is the
 * tab's lifetime; each render() gets the panel's, and the inline editors it
 * creates end with the next render() or clear().
 */
export function episodeList(signal: AbortSignal): {
    container: HTMLElement;
    render: (view: EpisodeListView) => void;
    clear: () => void;
    setStatus: (
        msg: string,
        state?: StatusState,
        action?: { label: string; onClick: () => void },
    ) => void;
    hasUnsavedEdits: () => boolean;
} {
    const container = el("div", { className: "ts-episodes" });
    const episodeNumber = new Intl.NumberFormat(undefined, { minimumIntegerDigits: 2 });

    const filterBar = el("div", { className: "ts-filter-bar" });
    const filterInput = el("input", {
        className: "ts-filter-input",
        type: "text",
        placeholder: "Filter episodes…",
        name: "episode-filter",
    });
    filterInput.setAttribute("aria-label", "Filter episodes by name");
    filterInput.setAttribute("autocomplete", "off");
    const countEl = el("span", { className: "ts-episode-count" });
    countEl.setAttribute("aria-live", "polite");
    filterBar.append(filterInput, countEl);

    const statusEl = el("div", { className: "ts-status-msg" });
    statusEl.setAttribute("aria-live", "polite");

    const listEl = el("div", { className: "ts-episode-list" });

    container.append(filterBar, statusEl, listEl);

    let currentEpisodes: EpisodeItem[] = [];
    let currentCards: HTMLElement[] = [];
    let filterTimer: ReturnType<typeof setTimeout> | null = null;
    // The rendered season's editors share one lifetime, ended by the next
    // render() or clear() and by the panel itself.
    let editorsScope = childScope(signal);
    let editors: Array<{ isDirty: () => boolean }> = [];
    let editorCounter = 0;

    function ticksToMinutes(ticks: number | null): string {
        if (!ticks) return "";
        const minutes = Math.round(ticks / 10_000_000 / 60);
        // A no-break space keeps the number and its unit on one line.
        return minutes + "\u00a0min";
    }

    let currentDisabledIds = new Set<string>();
    let onDisabledChange: ((itemId: string, disabled: boolean) => Promise<void>) | null = null;

    function buildCard(
        ep: EpisodeItem,
        index: number,
        movieSegments: ApiResult<SegmentDto[]> | undefined,
        observe: ReturnType<typeof visibleSegmentLoader>,
    ): HTMLElement {
        const { signal } = editorsScope;
        const card = el("div", { className: "ts-episode-card" });

        const img = el("img", {
            className: "ts-episode-thumb",
            loading: "lazy",
            src: getImageUrl(ep.Id),
            alt: "",
            width: "64",
            height: "38",
        });
        img.onerror = () => {
            img.style.display = "none";
        };
        card.append(img);

        const info = el("div", { className: "ts-episode-info" });

        const header = el("div", { className: "ts-episode-header" });
        const prefix = movieSegments ? "" : episodeNumber.format(ep.IndexNumber ?? index + 1) + ": ";
        header.append(el("span", { className: "ts-episode-name" }, prefix + ep.Name));
        const runtime = ticksToMinutes(ep.RunTimeTicks);
        if (runtime) {
            header.append(el("span", { className: "ts-episode-runtime" }, runtime));
        }
        if (onDisabledChange) {
            attachDisableToggle(ep, card, header);
        }
        info.append(header);

        function showSegments(result: ApiResult<SegmentDto[]>): void {
            if (result.ok) {
                attachSegmentUi(ep, header, info, result.data);
                return;
            }

            const errorDiv = el("div", { className: "ts-episode-error" });
            errorDiv.append(document.createTextNode("Failed to load segments"));

            const retryBtn = el("button", { className: "ts-retry-link", type: "button" }, "Retry");
            retryBtn.setAttribute("aria-label", "Retry loading segments for " + ep.Name);
            // Retry only this episode so one failed request does not force a full reload.
            const retry = async () => {
                retryBtn.textContent = "Loading…";
                // disabled (not pointer-events) so keyboard activation cannot
                // start a second concurrent retry.
                retryBtn.disabled = true;
                const retryResult = await api.getEpisodeSegments(ep.Id, signal);
                if (retryResult.ok) {
                    info.removeChild(errorDiv);
                    attachSegmentUi(ep, header, info, retryResult.data);
                } else {
                    retryBtn.textContent = "Retry";
                    retryBtn.disabled = false;
                }
            };
            retryBtn.addEventListener("click", () => void retry().catch(ignoreAbort));
            errorDiv.append(retryBtn);
            info.append(errorDiv);
        }

        if (movieSegments) {
            showSegments(movieSegments);
        } else {
            const loading = el("div", { className: "ts-status-msg" }, "Loading timestamps…");
            info.append(loading);
            observe(card, async () => {
                const result = await api.getEpisodeSegments(ep.Id, signal);
                signal.throwIfAborted();
                loading.remove();
                showSegments(result);
            });
        }
        card.append(info);
        return card;
    }

    /**
     * Renders the segment pill row plus a lazily-created inline editor toggled by
     * an Edit button in the header. Mutations refresh the pills in place, with no
     * full-season reload.
     */
    function attachSegmentUi(
        ep: EpisodeItem,
        header: HTMLElement,
        info: HTMLElement,
        segments: SegmentDto[],
    ): void {
        let pillsRow = buildSegmentPills(segments);
        info.append(pillsRow);

        const editorId = "ts-segment-editor-" + ++editorCounter;
        const editBtn = el("button", { className: "ts-edit-btn", type: "button" }, "Edit");
        editBtn.setAttribute("aria-expanded", "false");
        // aria-controls is set once the editor element exists (first toggle);
        // pointing it at a not-yet-created id would be a broken reference.
        header.append(editBtn);

        let editor: ReturnType<typeof segmentEditor> | null = null;
        editBtn.addEventListener("click", () => {
            if (!editor) {
                editor = segmentEditor({
                    itemId: ep.Id,
                    initialSegments: segments,
                    onChanged: (next) => {
                        const fresh = buildSegmentPills(next);
                        pillsRow.replaceWith(fresh);
                        pillsRow = fresh;
                    },
                    signal: editorsScope.signal,
                });
                editor.container.id = editorId;
                editBtn.setAttribute("aria-controls", editorId);
                info.append(editor.container);
                editors.push(editor);
                editBtn.setAttribute("aria-expanded", "true");
                return;
            }

            const visible = editor.container.style.display !== "none";
            editor.container.style.display = visible ? "none" : "";
            editBtn.setAttribute("aria-expanded", String(!visible));
        });
    }

    /**
     * Pill switch controlling whether the item's automatic segments reach
     * Jellyfin. Checked means enabled; disabled items keep their stored
     * segments and dim the card.
     */
    function attachDisableToggle(ep: EpisodeItem, card: HTMLElement, header: HTMLElement): void {
        const toggle = el("input", { className: "ts-episode-disable-toggle", type: "checkbox" });
        const disabled = currentDisabledIds.has(ep.Id);
        toggle.checked = !disabled;
        toggle.setAttribute("aria-label", "Enable media segments for " + ep.Name);
        toggle.title = "Turn off to hide this item's detected segments from Jellyfin";
        card.classList.toggle("ts-episode-disabled", disabled);

        toggle.addEventListener("change", async () => {
            toggle.disabled = true;
            const nowDisabled = !toggle.checked;
            try {
                await onDisabledChange?.(ep.Id, nowDisabled);
                // Keep the cached set in sync so later card rebuilds within
                // this render see the toggled state.
                if (nowDisabled) currentDisabledIds.add(ep.Id);
                else currentDisabledIds.delete(ep.Id);
                card.classList.toggle("ts-episode-disabled", nowDisabled);
            } catch {
                toggle.checked = !toggle.checked;
                window.Dashboard.alert("Failed to update media-segment setting");
            } finally {
                toggle.disabled = false;
            }
        });

        // The label gives the small switch its 44px hit area.
        header.append(el("label", { className: "ts-episode-toggle" }, toggle));
    }

    function buildSegmentPills(segments: SegmentDto[]): HTMLElement {
        const row = el("div", { className: "ts-episode-timestamps" });
        const active = sortSegments(segments.filter((s) => !s.Suppressed));
        for (const mode of MODE_OPTIONS) {
            const ofMode = active.filter((s) => s.Type === mode.value);
            if (ofMode.length === 0) {
                row.append(
                    el(
                        "span",
                        { className: "ts-timestamp-missing" },
                        el("span", { className: "ts-pill-mode" }, mode.label),
                        "–",
                    ),
                );
                continue;
            }

            for (const seg of ofMode) {
                const pill = el(
                    "span",
                    { className: "ts-timestamp-pill" + (seg.Source === "User" ? " user" : "") },
                    el("span", { className: "ts-pill-mode" }, mode.label),
                    formatTime(seg.Start) + " – " + formatTime(seg.End),
                );
                pill.append(el("span", { className: "ts-pill-source" }, sourceBadgeText(seg)));
                row.append(pill);
            }
        }
        return row;
    }

    function applyFilter(): void {
        const query = filterInput.value.toLowerCase();
        let visibleCount = 0;
        currentCards.forEach((card, i) => {
            const hidden = query !== "" && !currentEpisodes[i].Name.toLowerCase().includes(query);
            if (card.hidden !== hidden) card.hidden = hidden;
            if (!hidden) visibleCount++;
        });

        if (query && visibleCount === 0) {
            countEl.textContent = "No matching episodes";
            return;
        }

        countEl.textContent = pluralize(visibleCount, "episode");
    }

    filterInput.addEventListener(
        "input",
        () => {
            if (filterTimer) clearTimeout(filterTimer);
            filterTimer = setTimeout(() => {
                applyFilter();
            }, FILTER_DEBOUNCE_MS);
        },
        { signal },
    );

    signal.addEventListener(
        "abort",
        () => {
            if (filterTimer) clearTimeout(filterTimer);
        },
        { once: true },
    );

    function dropEditors(): void {
        editorsScope.abort();
        editors = [];
    }

    return {
        container,

        render(view) {
            dropEditors();
            editorsScope = childScope(view.signal);
            currentDisabledIds = new Set(view.disable?.ids);
            onDisabledChange = view.disable?.onChange ?? null;
            currentEpisodes = view.episodes;
            listEl.replaceChildren();
            currentCards = [];
            if (filterTimer) clearTimeout(filterTimer);
            filterInput.value = "";

            if (view.episodes.length === 0) {
                listEl.append(el("div", { className: "ts-status-msg" }, "No episodes found."));
                countEl.textContent = "";
                return;
            }

            const observe = visibleSegmentLoader(editorsScope.signal);
            for (let i = 0; i < view.episodes.length; i++) {
                const card = buildCard(view.episodes[i], i, view.movieSegments, observe);
                currentCards.push(card);
                listEl.append(card);
            }

            countEl.textContent = pluralize(view.episodes.length, "episode");
            statusEl.replaceChildren();
        },

        clear() {
            dropEditors();
            listEl.replaceChildren();
            currentCards = [];
            currentEpisodes = [];
            currentDisabledIds = new Set();
            onDisabledChange = null;
            if (filterTimer) clearTimeout(filterTimer);
            countEl.textContent = "";
            filterInput.value = "";
        },

        setStatus(msg, state, action) {
            if (state) statusEl.dataset.state = state;
            else delete statusEl.dataset.state;
            if (!msg) {
                statusEl.replaceChildren();
                return;
            }
            statusEl.replaceChildren(document.createTextNode(msg));
            if (action) {
                const actionBtn = el(
                    "button",
                    { className: "ts-retry-link", type: "button" },
                    action.label,
                );
                actionBtn.addEventListener("click", action.onClick);
                statusEl.append(" ", actionBtn);
            }
        },

        // True while any live inline editor (expanded or collapsed) holds
        // unsaved typed input.
        hasUnsavedEdits() {
            return editors.some((editor) => editor.isDirty());
        },
    };
}
