import { el } from "./dom.ts";
import { copyText } from "./clipboard.ts";
import { ignoreAbort } from "../lifecycle.ts";
import { reportLines, reportMarkdown } from "../report-text.ts";
import * as api from "../store/api.ts";
import type { EpisodeItem } from "../types.ts";

let reportCounter = 0;

/**
 * The "Why?" button of an episode without an introduction, and the panel it opens. Every
 * opening asks the server again, so the panel never shows an answer from before a scan.
 * `getSignal` returns the lifetime of the rendered season.
 */
export function introductionReport(
    ep: EpisodeItem,
    getSignal: () => AbortSignal,
): { button: HTMLElement; panel: HTMLElement; close: () => void } {
    const panel = el("div", { className: "ts-report", id: "ts-report-" + ++reportCounter });
    panel.hidden = true;
    panel.setAttribute("aria-live", "polite");

    const button = el("button", { className: "ts-retry-link", type: "button" }, "Why?");
    button.setAttribute("aria-label", "Why does " + ep.Name + " have no introduction?");
    button.setAttribute("aria-expanded", "false");
    button.setAttribute("aria-controls", panel.id);

    // Counts openings, so an answer that arrives after the panel was closed is dropped.
    let opening = 0;

    function close(): void {
        opening++;
        panel.hidden = true;
        panel.replaceChildren();
        button.setAttribute("aria-expanded", "false");
    }

    async function open(): Promise<void> {
        const current = ++opening;
        button.setAttribute("aria-expanded", "true");
        panel.hidden = false;
        panel.replaceChildren("Checking chapters and shared audio…");

        const result = await api.getIntroductionReport(ep.Id, getSignal());
        if (current !== opening) return;
        if (!result.ok) {
            panel.replaceChildren("Failed to load the report: " + result.error);
            return;
        }

        const list = el("ul", { className: "ts-report-lines" });
        for (const line of reportLines(result.data)) list.append(el("li", {}, line));

        const markdown = reportMarkdown(result.data);
        const copyBtn = el("button", { className: "ts-retry-link", type: "button" }, "Copy report");
        copyBtn.addEventListener("click", async () => {
            if (await copyText(markdown)) {
                window.Dashboard.alert("Report copied to clipboard");
                return;
            }
            // Neither clipboard path works here: leave the text selected for a manual copy.
            const area = el("textarea", { readonly: "", rows: "8", "aria-label": "Report" });
            area.value = markdown;
            copyBtn.replaceWith(area);
            area.focus();
            area.select();
        });
        panel.replaceChildren(list, copyBtn);
    }

    button.addEventListener("click", () => {
        if (panel.hidden) open().catch(ignoreAbort);
        else close();
    });

    return { button, panel, close };
}
