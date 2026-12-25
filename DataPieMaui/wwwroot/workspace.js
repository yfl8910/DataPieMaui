window.dataPie = {
    async copyText(text) { await navigator.clipboard.writeText(text); },
    showDialog(id) {
        const dialog = document.getElementById(id);
        if (!dialog || dialog.open) return;
        dialog.addEventListener('cancel', event => {
            event.preventDefault();
            (dialog.querySelector('[data-dismiss]') || dialog.querySelector('[data-accept]'))?.click();
        });
        dialog.showModal();
        (dialog.querySelector('[data-dismiss]') || dialog.querySelector('[data-accept]')).focus();
    }
};

// Escape dismisses only the top dialog. The browser itself can close several at once, without asking the page.
document.addEventListener("keydown", event => {
    if (event.key !== "Escape" || event.defaultPrevented || event.isComposing) return;
    const dialog = document.querySelector("#workspace-dialog:modal") ?? document.querySelector("dialog:modal");
    if (!dialog) return;
    event.preventDefault();
    if (event.repeat || dialog.querySelector(".object-browser-more[open]")) return;
    (dialog.querySelector("[data-dismiss]") || dialog.querySelector("[data-accept]"))?.click();
});

// Keep the SQL menu out of the way after a choice, an outside click, or Escape.
document.addEventListener("click", event => {
    for (const menu of document.querySelectorAll(".sql-more[open], .object-browser-more[open]")) {
        if (!menu.contains(event.target) || event.target.closest("button:not(:disabled)"))
            menu.open = false;
    }
});
document.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    for (const menu of document.querySelectorAll(".sql-more[open], .object-browser-more[open]")) {
        menu.open = false;
        menu.querySelector("summary")?.focus();
    }
});

// Keep native disclosure and button behavior, and add search focus and keyboard navigation.
function closeImportTarget(dropdown, restoreFocus = false) {
    dropdown.open = false;
    if (restoreFocus) dropdown.querySelector("summary").focus();
}

document.addEventListener("toggle", event => {
    const dropdown = event.target;
    if (!dropdown.matches(".import-target-dropdown[open]")) return;
    const search = dropdown.querySelector('input[type="search"]');
    if (search.disabled) {
        closeImportTarget(dropdown);
        return;
    }
    if (search.value) {
        search.value = "";
        search.dispatchEvent(new Event("input", { bubbles: true }));
    }
    search.focus();
}, true);

document.addEventListener("click", event => {
    const dropdown = event.target.closest(".import-target-dropdown");
    if (!dropdown) return;
    if (event.target.closest('summary[aria-disabled="true"]')) event.preventDefault();
    if (event.target.closest("[data-import-target]:not(:disabled)")) closeImportTarget(dropdown, true);
    if (event.target.closest(".import-target-clear")) dropdown.querySelector('input[type="search"]').focus();
});

document.addEventListener("pointerdown", event => {
    for (const dropdown of document.querySelectorAll(".import-target-dropdown[open]")) {
        if (!dropdown.contains(event.target)) closeImportTarget(dropdown);
    }
});

document.addEventListener("focusout", event => {
    const dropdown = event.target.closest(".import-target-dropdown[open]");
    if (dropdown && event.relatedTarget && !dropdown.contains(event.relatedTarget)) closeImportTarget(dropdown);
});

document.addEventListener("keydown", event => {
    const dropdown = event.target.closest(".import-target-dropdown[open]");
    if (!dropdown || event.isComposing) return;
    if (event.key === "Escape") {
        event.preventDefault();
        closeImportTarget(dropdown, true);
        return;
    }
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    const search = dropdown.querySelector('input[type="search"]');
    const options = [...dropdown.querySelectorAll("[data-import-target]:not(:disabled)")];
    const index = options.indexOf(event.target);
    if (!options.length || (index < 0 && event.target !== search)) return;
    event.preventDefault();
    if (event.key === "ArrowDown") options[Math.min(index + 1, options.length - 1)].focus();
    else if (index === 0) search.focus();
    else options[index < 0 ? options.length - 1 : index - 1].focus();
});

// Drag the bar between the SQL editor and its results. The height lives on the root element,
// so it survives page switches and Blazor re-renders.
(() => {
    const root = document.documentElement;
    const name = "--sql-editor-height";
    const setHeight = (bar, height) => {
        const available = bar.parentElement.clientHeight;
        root.style.setProperty(name, `${Math.round(Math.max(80, Math.min(height, available - 220)))}px`);
    };
    const editorHeight = bar => bar.previousElementSibling.getBoundingClientRect().height;
    let drag = null;
    document.addEventListener("pointerdown", event => {
        const bar = event.target.closest?.(".sql-splitter");
        if (!bar || event.button !== 0) return;
        drag = { bar, id: event.pointerId, y: event.clientY, height: editorHeight(bar) };
        bar.setPointerCapture(event.pointerId);
        event.preventDefault();
    });
    document.addEventListener("pointermove", event => {
        if (drag?.id === event.pointerId) setHeight(drag.bar, drag.height + event.clientY - drag.y);
    });
    for (const type of ["pointerup", "pointercancel"])
        document.addEventListener(type, event => { if (drag?.id === event.pointerId) drag = null; });
    document.addEventListener("dblclick", event => {
        if (event.target.closest?.(".sql-splitter")) root.style.removeProperty(name);
    });
    document.addEventListener("keydown", event => {
        if (!event.target.matches?.(".sql-splitter") || (event.key !== "ArrowUp" && event.key !== "ArrowDown")) return;
        event.preventDefault();
        setHeight(event.target, editorHeight(event.target) + (event.key === "ArrowDown" ? 24 : -24));
    });
})();

// Suggestions and selection for the SQL editor. The text area keeps its own editing and undo.
dataPie.sqlEditor = (() => {
    const editors = new WeakMap();
    const list = document.createElement("div");
    list.id = "sql-suggestions";
    list.className = "sql-suggestions";
    list.setAttribute("role", "listbox");
    list.hidden = true;
    let current = null, owner = null, items = [], from = 0, active = 0, caret = 0, request = 0, inserting = false;

    const selection = input => {
        const text = input.value.slice(input.selectionStart, input.selectionEnd);
        return text.trim() ? text : null;
    };
    function hide() {
        request++;
        if (list.hidden) return;
        list.hidden = true;
        owner?.removeAttribute("aria-activedescendant");
        owner?.setAttribute("aria-expanded", "false");
        owner = null;
    }
    function reportSelection(input) {
        const editor = editors.get(input), selected = selection(input) !== null;
        if (!editor || editor.selected === selected) return;
        editor.selected = selected;
        editor.component.invokeMethodAsync("SelectionChanged", selected).catch(() => { });
    }
    function activate(index) {
        active = (index + items.length) % items.length;
        [...list.children].forEach((option, i) => option.setAttribute("aria-selected", i === active));
        list.children[active].scrollIntoView({ block: "nearest" });
        owner.setAttribute("aria-activedescendant", list.children[active].id);
    }
    // The coloured text under the text area has the same layout, so it gives the exact place of a character.
    function place(input) {
        const box = input.closest(".sql-code-box").getBoundingClientRect();
        const line = input.value.lastIndexOf("\n", from - 1) + 1;
        const walker = document.createTreeWalker(input.previousElementSibling, NodeFilter.SHOW_TEXT);
        const row = input.value.slice(0, line).split("\n").length - 1;
        const area = input.getBoundingClientRect();
        let x = area.left + 10, y = area.top + 10 + (row + 1) * 22, left = from;
        for (let node; from > line && (node = walker.nextNode());) {
            if (left > node.length) { left -= node.length; continue; }
            const range = document.createRange();
            range.setStart(node, left - 1);
            range.setEnd(node, left);
            x = range.getBoundingClientRect().right;
            break;
        }
        if (y < box.top || y - 22 > box.bottom) return false;
        list.style.left = `${Math.max(8, Math.min(x - 9, innerWidth - list.offsetWidth - 8))}px`;
        const above = y + list.offsetHeight + 8 > innerHeight && y - 22 - list.offsetHeight > 8;
        list.style.top = `${above ? y - 24 - list.offsetHeight : y + 2}px`;
        return true;
    }
    async function suggest(input, force) {
        const editor = editors.get(input), id = ++request, text = input.value, position = input.selectionStart;
        if (position !== input.selectionEnd || text.length > 100000) return hide();
        let found = null;
        try { found = await editor.component.invokeMethodAsync("SuggestAsync", text, position, force); } catch { }
        if (id !== request) return;
        if (!found || document.activeElement !== input || input.value !== text || input.selectionStart !== position) return hide();
        items = found.items;
        from = found.from;
        caret = position;
        owner = input;
        list.replaceChildren(...items.map((item, i) => {
            const option = document.createElement("div"), name = document.createElement("span"), detail = document.createElement("small");
            option.id = `sql-suggestion-${i}`;
            option.setAttribute("role", "option");
            name.textContent = item.label;
            detail.textContent = item.detail;
            option.append(name, detail);
            option.addEventListener("mousedown", event => { event.preventDefault(); accept(i); });
            return option;
        }));
        if (!list.isConnected) document.body.append(list);
        list.hidden = false;
        input.setAttribute("aria-expanded", "true");
        list.scrollTop = 0;
        activate(0);
        if (!place(input)) hide();
    }
    function accept(index) {
        const input = owner, item = items[index];
        hide();
        input.focus();
        input.setSelectionRange(from, caret);
        inserting = true;
        // Keeps the change in the undo history.
        try { document.execCommand("insertText", false, item.text); } finally { inserting = false; }
    }
    function keydown(event) {
        const input = event.currentTarget;
        if (event.isComposing) return;
        if (event.ctrlKey && event.code === "Space") {
            event.preventDefault();
            suggest(input, true);
            return;
        }
        if (event.ctrlKey && !event.shiftKey && !event.altKey && (event.code === "KeyS" || event.code === "KeyO")) {
            // The web view would save or open its own page.
            event.preventDefault();
            hide();
            editors.get(input).component.invokeMethodAsync("FileShortcut", event.code === "KeyS").catch(() => { });
            return;
        }
        if (list.hidden) return;
        if (event.key === "ArrowDown" || event.key === "ArrowUp") {
            event.preventDefault();
            activate(active + (event.key === "ArrowDown" ? 1 : -1));
        } else if ((event.key === "Enter" || event.key === "Tab") && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey) {
            event.preventDefault();
            accept(active);
        } else if (event.key === "Escape") {
            event.preventDefault();
            event.stopPropagation();
            hide();
        } else if (["ArrowLeft", "ArrowRight", "Home", "End", "PageUp", "PageDown", "Enter", "Tab"].includes(event.key)) hide();
    }
    document.addEventListener("selectionchange", () => {
        const input = document.activeElement;
        if (!editors.has(input)) return;
        reportSelection(input);
        if (!list.hidden && (input.selectionStart !== input.selectionEnd || input.selectionStart < from)) hide();
    });
    addEventListener("resize", hide);
    // Works anywhere on the query page, except behind a dialog.
    document.addEventListener("keydown", event => {
        if (!event.ctrlKey || event.shiftKey || event.altKey || event.code !== "KeyT" || !current?.isConnected || !current.offsetParent || current.closest("[inert]")) return;
        event.preventDefault();
        hide();
        editors.get(current).component.invokeMethodAsync("NewShortcut").catch(() => { });
    });
    return {
        attach(input, component) {
            current = input;
            if (!input || editors.has(input)) return;
            editors.set(input, { component, selected: false });
            input.setAttribute("aria-autocomplete", "list");
            input.setAttribute("aria-controls", list.id);
            input.addEventListener("keydown", keydown);
            input.addEventListener("input", event => {
                reportSelection(input);
                if (inserting) return;
                if (event.isComposing) return hide();
                // Deleting narrows an open list but does not open one.
                if (event.inputType === "insertText" || !list.hidden && event.inputType === "deleteContentBackward") suggest(input, false);
                else hide();
            });
            input.addEventListener("compositionend", () => suggest(input, false));
            input.addEventListener("blur", hide);
            input.addEventListener("mousedown", hide);
            input.closest(".sql-code-box").addEventListener("scroll", hide);
        },
        // Shows the active query in a long tab strip and lets typing start at once in a new one.
        showQuery(input, focus) {
            if (focus) input?.focus();
            input?.closest(".sql-workbench-main")?.querySelector('.sql-query-tab.active')?.scrollIntoView({ block: "nearest", inline: "nearest" });
        },
        refresh(input) { hide(); if (input) reportSelection(input); },
        selection: input => input ? selection(input) : null
    };
})();
