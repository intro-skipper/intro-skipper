import * as api from "../store/api.ts";

// Distinguishes loaded-empty from state-unknown: a failed fetch returns null so
// callers hide the toggles instead of rendering every item as enabled.
export async function getDisabledItemIds(
    seasonId: string,
    signal: AbortSignal,
): Promise<string[] | null> {
    const result = await api.getDisabledItems(seasonId, signal);
    return result.ok && result.data ? result.data : null;
}
