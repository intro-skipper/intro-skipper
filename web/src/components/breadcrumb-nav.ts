import { el } from "./dom.ts";
import { showTitle } from "../utils.ts";
import { isAbortError } from "../lifecycle.ts";
import type { ShowItem } from "../types.ts";

/** Delay before executing a search query (ms). */
const SEARCH_DEBOUNCE_MS = 150;
const RESULT_BATCH_SIZE = 50;

let searchListCounter = 0;

export type BreadcrumbSegment = {
    label: string;
    onClick?: () => void;
};

type BreadcrumbNavOptions = {
    segments: BreadcrumbSegment[];
    getShows: () => Promise<ShowItem[]>;
    onSearchSelect: (show: ShowItem) => void;
    /** The tab's lifetime; the search box's listeners end with it. */
    signal: AbortSignal;
};

export function breadcrumbNav(opts: BreadcrumbNavOptions): {
    container: HTMLElement;
    updateSegments: (segments: BreadcrumbSegment[]) => void;
} {
    const { signal } = opts;
    const container = el("div", { className: "ts-top-bar" });
    const crumbsNav = el("nav", { className: "ts-breadcrumbs-nav", "aria-label": "Breadcrumb" });
    const crumbsEl = el("ol", { className: "ts-breadcrumbs" });
    crumbsNav.append(crumbsEl);

    const searchWrapper = el("div", { className: "ts-search-wrapper" });
    const searchIcon = el("span", { className: "ts-search-icon" }, "\u2315");
    searchIcon.setAttribute("aria-hidden", "true");
    const searchInput = el("input", {
        className: "ts-search-input",
        type: "search",
        placeholder: "Search all shows\u2026",
    });
    searchInput.setAttribute("aria-label", "Search all shows");
    searchInput.setAttribute("autocomplete", "off");
    searchInput.setAttribute("name", "show-search");
    searchInput.setAttribute("role", "combobox");
    searchInput.setAttribute("aria-autocomplete", "list");
    searchInput.setAttribute("aria-haspopup", "listbox");

    const resultsEl = el("div", { className: "ts-search-results" });
    resultsEl.id = "ts-show-search-results-" + String(++searchListCounter);
    resultsEl.setAttribute("role", "listbox");
    resultsEl.setAttribute("aria-label", "Search results");
    searchInput.setAttribute("aria-controls", resultsEl.id);
    searchInput.setAttribute("aria-expanded", "false");

    searchWrapper.append(searchIcon, searchInput, resultsEl);
    container.append(crumbsNav, searchWrapper);

    let currentResults: ShowItem[] = [];
    let activeResultIndex = -1;
    let activeResult: HTMLElement | null = null;
    let observer: IntersectionObserver | null = null;
    let debounceTimer: ReturnType<typeof setTimeout> | undefined;
    let searchVersion = 0;

    function closeResults(): void {
        searchVersion++;
        clearTimeout(debounceTimer);
        observer?.disconnect();
        observer = null;
        activeResultIndex = -1;
        activeResult = null;
        currentResults = [];
        resultsEl.replaceChildren();
        resultsEl.classList.remove("open");
        searchInput.setAttribute("aria-expanded", "false");
        searchInput.removeAttribute("aria-activedescendant");
    }

    function startsLibrary(index: number): boolean {
        return currentResults[index - 1]?.LibraryId !== currentResults[index].LibraryId;
    }

    function renderBatch(batch: HTMLElement): void {
        if (batch.firstChild) return;
        batch.style.blockSize = "";
        const start = Number(batch.dataset.start);
        const end = Math.min(start + RESULT_BATCH_SIZE, currentResults.length);
        for (let i = start; i < end; i++) {
            const show = currentResults[i];
            if (startsLibrary(i)) {
                batch.append(el("div", { className: "ts-search-group-label" }, show.LibraryName));
            }
            const option = el(
                "div",
                {
                    className: "ts-search-result",
                    id: `${resultsEl.id}-${i}`,
                    role: "option",
                    "aria-selected": "false",
                    "aria-posinset": String(i + 1),
                    "aria-setsize": String(currentResults.length),
                    "data-index": String(i),
                },
                showTitle(show),
            );
            batch.append(option);
        }
    }

    function renderBatches(): void {
        observer = new IntersectionObserver((entries) => {
            for (const entry of entries) {
                const batch = entry.target as HTMLElement;
                if (!batch.isConnected) continue;
                if (entry.isIntersecting) {
                    renderBatch(batch);
                } else if (batch.firstChild && !batch.contains(activeResult)) {
                    batch.style.blockSize = `${entry.boundingClientRect.height}px`;
                    batch.replaceChildren();
                }
            }
        }, { root: resultsEl, rootMargin: "320px 0px" });
        for (let i = 0; i < currentResults.length; i += RESULT_BATCH_SIZE) {
            const batch = el("div", { "data-start": String(i) });
            const end = Math.min(i + RESULT_BATCH_SIZE, currentResults.length);
            let rows = end - i;
            for (let j = i; j < end; j++) {
                if (startsLibrary(j)) rows++;
            }
            batch.style.blockSize = `calc(${rows} * var(--is-search-row-height))`;
            resultsEl.append(batch);
            observer.observe(batch);
        }
    }

    function setActiveResult(index: number, scroll = true): void {
        const next = Math.max(0, Math.min(index, currentResults.length - 1));
        if (next === activeResultIndex) {
            if (scroll) activeResult?.scrollIntoView({ block: "nearest" });
            return;
        }
        activeResult?.classList.remove("active");
        activeResult?.setAttribute("aria-selected", "false");
        const batch = resultsEl.children[Math.floor(next / RESULT_BATCH_SIZE)] as HTMLElement;
        const previous = activeResult?.parentElement;
        if (previous !== batch) {
            observer?.unobserve(batch);
            if (previous) observer?.observe(previous);
        }
        renderBatch(batch);
        activeResultIndex = next;
        activeResult = batch.querySelector<HTMLElement>(`[data-index="${next}"]`)!;
        activeResult.classList.add("active");
        activeResult.setAttribute("aria-selected", "true");
        searchInput.setAttribute("aria-activedescendant", activeResult.id);
        if (scroll) activeResult.scrollIntoView({ block: "nearest" });
    }

    function selectResult(show: ShowItem): void {
        searchInput.value = "";
        closeResults();
        opts.onSearchSelect(show);
    }

    function renderSegments(segments: BreadcrumbSegment[]): void {
        crumbsEl.replaceChildren();

        segments.forEach((seg, i) => {
            const item = el("li", { className: "ts-breadcrumb-item" });
            if (i > 0) {
                item.append(el("span", { className: "ts-breadcrumb-sep" }, "\u203A"));
            }

            const isLast = i === segments.length - 1;
            if (isLast || !seg.onClick) {
                const span = el("span", { className: "ts-breadcrumb-current" }, seg.label);
                if (isLast) {
                    span.setAttribute("aria-current", "page");
                }
                item.append(span);
            } else {
                const link = el(
                    "button",
                    { className: "ts-breadcrumb-link", type: "button" },
                    seg.label,
                );
                link.addEventListener("click", () => seg.onClick?.());
                item.append(link);
            }

            crumbsEl.append(item);
        });
    }

    async function renderSearchResults(): Promise<void> {
        closeResults();
        const query = searchInput.value.toLowerCase();
        if (!query.trim()) return;
        const version = searchVersion;
        const status = el("div", { className: "ts-search-empty", role: "status" }, "Searching…");
        resultsEl.append(status);
        resultsEl.classList.add("open");
        searchInput.setAttribute("aria-expanded", "true");
        let shows;
        try {
            shows = await opts.getShows();
        } catch (err) {
            if (!isAbortError(err)) status.textContent = "Failed to load shows.";
            return;
        }
        if (version !== searchVersion) return;
        currentResults = shows.filter((show) => show.Name.toLowerCase().includes(query));
        if (!currentResults.length) {
            status.textContent = "No shows found.";
            return;
        }
        status.remove();
        renderBatches();
        resultsEl.scrollTop = 0;
        setActiveResult(0);
    }

    resultsEl.addEventListener("mousedown", (event) => event.preventDefault(), { signal });
    resultsEl.addEventListener("mousemove", (event) => {
        const target = event.target;
        if (target instanceof HTMLElement && target.dataset.index !== undefined) {
            setActiveResult(Number(target.dataset.index), false);
        }
    }, { signal });
    resultsEl.addEventListener("click", (event) => {
        const target = event.target;
        if (target instanceof HTMLElement && target.dataset.index !== undefined) {
            selectResult(currentResults[Number(target.dataset.index)]);
        }
    }, { signal });
    searchInput.addEventListener(
        "input",
        () => {
            closeResults();
            if (searchInput.value.trim()) {
                debounceTimer = setTimeout(renderSearchResults, SEARCH_DEBOUNCE_MS);
            }
        },
        { signal },
    );
    signal.addEventListener("abort", closeResults, { once: true });

    const handleKeydown = (event: KeyboardEvent) => {
        if (event.key === "ArrowDown") {
            if (!searchInput.value.trim()) return;
            if (!resultsEl.classList.contains("open")) {
                void renderSearchResults();
            }
            if (currentResults.length > 0) {
                event.preventDefault();
                setActiveResult(activeResultIndex < 0 ? 0 : activeResultIndex + 1);
            }
        } else if (event.key === "ArrowUp") {
            if (!resultsEl.classList.contains("open") || currentResults.length === 0) return;
            event.preventDefault();
            setActiveResult(activeResultIndex - 1);
        } else if (event.key === "Home") {
            if (!resultsEl.classList.contains("open") || currentResults.length === 0) return;
            event.preventDefault();
            setActiveResult(0);
        } else if (event.key === "End") {
            if (!resultsEl.classList.contains("open") || currentResults.length === 0) return;
            event.preventDefault();
            setActiveResult(currentResults.length - 1);
        } else if (event.key === "Enter") {
            if (!resultsEl.classList.contains("open") || activeResultIndex < 0) return;
            event.preventDefault();
            selectResult(currentResults[activeResultIndex]);
        } else if (event.key === "Escape") {
            closeResults();
        }
    };

    const handleFocusout = (event: FocusEvent) => {
        const nextTarget = event.relatedTarget;
        if (!(nextTarget instanceof Node) || !searchWrapper.contains(nextTarget)) {
            closeResults();
        }
    };

    const handleFocus = () => {
        if (searchInput.value.trim()) {
            void renderSearchResults();
        }
    };

    searchInput.addEventListener("keydown", handleKeydown, { signal });
    searchWrapper.addEventListener("focusout", handleFocusout, { signal });
    searchInput.addEventListener("focus", handleFocus, { signal });

    renderSegments(opts.segments);

    return {
        container,
        updateSegments(segments: BreadcrumbSegment[]) {
            renderSegments(segments);
        },
    };
}
