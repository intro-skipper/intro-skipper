import type { FieldSpec } from "../config/field-spec.ts";
import { configSchema, type KeyOfKind } from "../config/schema.ts";
import { configStore, trimmedEntries } from "../store/config-store.ts";
import { isAbortError } from "../lifecycle.ts";
import { el } from "./dom.ts";
import { setDescribedBy } from "./field-bind.ts";
import { appendFieldMeta } from "./field-meta.ts";

type ListKey = KeyOfKind<"list">;
const MAX_SUGGESTIONS = 100;

/** Behaviour a tab adds to a list field; the label and copy come from the schema. */
export type ExclusionListBehaviour = {
    /** Fetched on first focus and offered as a datalist. */
    suggestions?: () => Promise<string[]>;
    /** Runs before an entry is added; returning false drops it. */
    confirmAdd?: (value: string) => Promise<boolean>;
};

function hasEntry(entries: string[], value: string): boolean {
    return entries.some((entry) => entry.toLocaleLowerCase() === value.toLocaleLowerCase());
}

function readValues(field: ListKey): string[] {
    return trimmedEntries(configStore.get(field));
}

export function exclusionListField(
    id: ListKey,
    { signal, ...behaviour }: ExclusionListBehaviour & { signal: AbortSignal },
): HTMLElement {
    const spec: Extract<FieldSpec, { kind: "list" }> = configSchema[id];
    const container = el("div", { className: "input-container exclusion-list-field" });
    const inputId = "field-" + id;
    const suggestionsId = inputId + "-suggestions";
    const datalist = el("datalist", { id: suggestionsId });
    let suggestions: string[] = [];

    const label = el("label", { className: "input-label", for: inputId }, spec.label);
    const input = document.createElement("input");
    input.type = "text";
    input.id = inputId;
    input.name = id;
    input.autocomplete = "off";
    if (spec.placeholder) {
        input.placeholder = spec.placeholder;
    }

    const addButton = el(
        "button",
        { className: "exclusion-add-button", type: "button" },
        "Add",
    );
    const inputRow = el("div", { className: "exclusion-input-row" });
    inputRow.append(input, addButton);

    const errorDiv = el("div", {
        className: "field-error",
        id: inputId + "-error",
        role: "status",
        "aria-live": "polite",
        "aria-atomic": "true",
    });

    const list = el("ul", { className: "exclusion-list-values" });
    const empty = el("div", { className: "exclusion-list-empty" }, "No entries");
    const describedByIds = [errorDiv.id];

    container.append(label, inputRow, errorDiv);
    describedByIds.push(...appendFieldMeta(container, { ...spec, idBase: inputId }));
    container.append(list, empty);
    setDescribedBy(input, describedByIds);

    function showError(message: string | null): void {
        errorDiv.textContent = message ?? "";
        if (message) {
            input.setAttribute("aria-invalid", "true");
        } else {
            input.removeAttribute("aria-invalid");
        }
    }

    function render(): void {
        const values = readValues(id);
        list.replaceChildren();

        for (const value of values) {
            const item = el("li", { className: "exclusion-list-item" });
            const text = el("span", { className: "exclusion-list-value" }, value);
            const removeButton = el(
                "button",
                {
                    className: "exclusion-remove-button",
                    type: "button",
                    "aria-label": "Remove " + value,
                },
                "×",
            );
            removeButton.addEventListener("click", () => {
                configStore.set(
                    id,
                    readValues(id).filter((entry) => entry !== value),
                );
                showError(null);
            });
            item.append(text, removeButton);
            list.append(item);
        }
    }

    function refreshSuggestions(): void {
        const query = input.value.trim().toLocaleLowerCase();
        const seen = new Set<string>();
        const options: HTMLOptionElement[] = [];
        for (const value of suggestions) {
            const key = value.toLocaleLowerCase();
            if (!key.includes(query) || seen.has(key)) continue;
            seen.add(key);
            options.push(el("option", { value }));
            if (options.length === MAX_SUGGESTIONS) break;
        }
        datalist.replaceChildren(...options);
    }

    async function addCurrentValue(): Promise<void> {
        const value = input.value.trim();
        if (value.length === 0) {
            showError("Enter a value before adding it.");
            return;
        }

        const values = readValues(id);
        if (hasEntry(values, value)) {
            showError("This entry is already listed.");
            return;
        }

        if (behaviour.confirmAdd && !(await behaviour.confirmAdd(value))) {
            return;
        }

        configStore.set(id, [...values, value]);
        input.value = "";
        refreshSuggestions();
        showError(null);
        input.focus();
    }

    function handleAdd(): void {
        addCurrentValue().catch((error: unknown) => {
            console.error("Failed to add exclusion entry", error);
            showError("Failed to add entry.");
        });
    }

    addButton.addEventListener("click", handleAdd);
    input.addEventListener("keydown", (event) => {
        if (event.key === "Enter") {
            event.preventDefault();
            handleAdd();
        }
    });

    configStore.subscribe("loaded", render, { signal });
    configStore.subscribe(
        "changed",
        ({ field }) => {
            if (field === id) {
                render();
            }
        },
        { signal },
    );

    if (configStore.isLoaded()) {
        render();
    }

    // Suggestions are fetched on first focus so rendering the tab costs no requests.
    const loadSuggestions = behaviour.suggestions;
    if (loadSuggestions) {
        const status = el("div", { className: "status-message", role: "status" });
        input.setAttribute("list", suggestionsId);
        inputRow.after(datalist, status);
        input.addEventListener("input", refreshSuggestions, { signal });

        const load = async () => {
            status.textContent = "";
            try {
                const values = await loadSuggestions();
                if (signal.aborted) return;
                suggestions = trimmedEntries(values);
                refreshSuggestions();
            } catch (error) {
                if (signal.aborted || isAbortError(error)) return;
                status.textContent = "Suggestions unavailable. You can still type a value.";
                input.addEventListener("focus", load, { once: true, signal });
            }
        };
        input.addEventListener("focus", load, { once: true, signal });
    }

    return container;
}
