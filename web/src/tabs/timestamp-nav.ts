import type { ShowItem } from "../types.ts";

// Navigation state discriminated union.
type NavState =
    | { view: "libraries" }
    | { view: "shows"; libraryId: string; libraryName: string }
    | { view: "episodes"; show: ShowItem; seasonId: string; seasonName: string };

/**
 * Navigation state and the dashboard loading indicator's depth count.
 * The loading indicator is cleared when `signal` aborts.
 */
export function createNavState(signal: AbortSignal) {
    let loadingDepth = 0;
    let state: NavState = { view: "libraries" };

    function showDashboardLoading(): void {
        if (loadingDepth === 0) {
            window.Dashboard.showLoadingMsg();
        }
        loadingDepth += 1;
    }

    function hideDashboardLoading(): void {
        if (loadingDepth === 0) return;
        loadingDepth -= 1;
        if (loadingDepth === 0) {
            window.Dashboard.hideLoadingMsg();
        }
    }

    signal.addEventListener(
        "abort",
        () => {
            if (loadingDepth === 0) return;
            loadingDepth = 0;
            window.Dashboard.hideLoadingMsg();
        },
        { once: true },
    );

    function getState(): NavState {
        return state;
    }

    function setState(next: NavState): void {
        state = next;
    }

    return {
        getState,
        setState,
        showDashboardLoading,
        hideDashboardLoading,
    };
}
