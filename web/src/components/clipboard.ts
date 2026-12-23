import { el } from "./dom.ts";

/**
 * Copies text to the clipboard and answers whether it worked. Dashboards served over plain
 * HTTP have no navigator.clipboard, so it falls back to selecting an offscreen textarea.
 */
export async function copyText(text: string): Promise<boolean> {
    try {
        if (navigator.clipboard) {
            await navigator.clipboard.writeText(text);
            return true;
        }
    } catch {
        /* fall through to the textarea fallback */
    }

    const scratch = el("textarea", { readonly: "", "aria-hidden": "true" });
    scratch.value = text;
    scratch.style.position = "fixed";
    scratch.style.opacity = "0";
    document.body.append(scratch);
    scratch.select();
    let copied = false;
    try {
        copied = document.execCommand("copy");
    } catch {
        copied = false;
    }
    scratch.remove();
    return copied;
}
