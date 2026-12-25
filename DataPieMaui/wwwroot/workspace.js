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
        (dialog.querySelector('[data-autofocus]') || dialog.querySelector('[data-dismiss]') || dialog.querySelector('[data-accept]')).focus();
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
    // Find and replace. The coloured text under the text area shows the matches.
    const finders = new WeakMap();
    function createFinder(input) {
        const box = input.closest(".sql-code-box"), bar = box.previousElementSibling, code = input.previousElementSibling;
        const part = name => bar.querySelector(`[data-${name}]`);
        const query = part("find"), replacement = part("replace"), row = part("replace-row"), toggle = part("find-toggle"), matchCase = part("find-case");
        let hits = [], index = 0;
        function show(name, ranges) {
            if (ranges.length) CSS.highlights.set(name, new Highlight(...ranges)); else CSS.highlights.delete(name);
        }
        function paint(scroll) {
            show("sql-find", []); show("sql-find-current", []);
            // The coloured text is drawn a moment after typing.
            if (bar.hidden || !hits.length || code.textContent !== input.value) return;
            const ranges = [], walker = document.createTreeWalker(code, NodeFilter.SHOW_TEXT);
            let node = walker.nextNode(), start = 0;
            const point = offset => {
                while (node && offset > start + node.length) { start += node.length; node = walker.nextNode(); }
                return [node, offset - start];
            };
            // Only the matches near the current one are marked, so that a very common word stays fast.
            const first = Math.max(0, index - 1000);
            for (const hit of hits.slice(first, index + 1000)) {
                const range = document.createRange();
                range.setStart(...point(hit.start)); range.setEnd(...point(hit.end));
                ranges.push(range);
            }
            show("sql-find", ranges);
            show("sql-find-current", [ranges[index - first]]);
            if (!scroll) return;
            const area = box.getBoundingClientRect(), at = ranges[index - first].getBoundingClientRect(), numbers = box.firstElementChild.offsetWidth;
            if (at.top < area.top + 4 || at.bottom > area.bottom - 22) box.scrollTop += at.top - area.top - box.clientHeight / 2;
            if (at.left < area.left + numbers || at.right > area.right - 22) box.scrollLeft += at.left - area.left - box.clientWidth / 2;
        }
        // Continues at the first match at or after the position.
        function search(from, scroll = true) {
            hits = [];
            if (query.value) {
                const pattern = new RegExp(query.value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"), matchCase.getAttribute("aria-pressed") === "true" ? "g" : "gi");
                for (const match of input.value.matchAll(pattern)) hits.push({ start: match.index, end: match.index + match[0].length });
            }
            index = Math.max(0, hits.findIndex(hit => hit.start >= from));
            report(); paint(scroll);
        }
        function report() {
            part("find-count").textContent = !query.value ? "" : !hits.length ? bar.dataset.none : bar.dataset.count.replace("{0}", index + 1).replace("{1}", hits.length);
            for (const name of ["find-previous", "find-next", "replace-one", "replace-all"]) part(name).disabled = !hits.length;
        }
        function move(step) {
            if (!hits.length) return;
            index = (index + step + hits.length) % hits.length;
            report(); paint(true);
        }
        function change(start, end, text) {
            const focused = document.activeElement;
            hide();
            input.focus({ preventScroll: true });
            input.setSelectionRange(start, end);
            inserting = true;
            // Keeps the change in the undo history.
            try { text ? document.execCommand("insertText", false, text) : document.execCommand("delete"); } finally { inserting = false; }
            focused?.focus({ preventScroll: true });
        }
        function replaceOne() {
            if (!hits.length || input.disabled) return;
            const { start, end } = hits[index], text = replacement.value;
            change(start, end, text);
            search(start + text.length);
        }
        function replaceAll() {
            if (!hits.length || input.disabled) return;
            const from = hits[0].start, end = hits.at(-1).end;
            let text = "", position = from;
            for (const hit of hits) { text += input.value.slice(position, hit.start) + replacement.value; position = hit.end; }
            change(from, end, text);
            search(0);
        }
        function showReplace(visible) { row.hidden = !visible; toggle.setAttribute("aria-expanded", visible); }
        function close() {
            const hit = hits[index];
            bar.hidden = true;
            paint(false);
            input.focus({ preventScroll: true });
            if (hit) input.setSelectionRange(hit.start, hit.start);
        }
        query.addEventListener("input", () => search(hits[index]?.start ?? input.selectionStart));
        matchCase.addEventListener("click", () => {
            matchCase.setAttribute("aria-pressed", matchCase.getAttribute("aria-pressed") !== "true");
            search(hits[index]?.start ?? 0);
        });
        part("find-previous").addEventListener("click", () => move(-1));
        part("find-next").addEventListener("click", () => move(1));
        toggle.addEventListener("click", () => { showReplace(row.hidden); if (!row.hidden) replacement.focus(); });
        part("find-close").addEventListener("click", close);
        part("replace-one").addEventListener("click", replaceOne);
        part("replace-all").addEventListener("click", replaceAll);
        bar.addEventListener("keydown", event => {
            if (event.isComposing) return;
            if (event.key === "Escape") { event.preventDefault(); event.stopPropagation(); close(); }
            else if (event.key === "Enter" && event.target === query) { event.preventDefault(); move(event.shiftKey ? -1 : 1); }
            else if (event.key === "Enter" && event.target === replacement) { event.preventDefault(); replaceOne(); }
        });
        // Typing, another query tab and undo all redraw the coloured text.
        new MutationObserver(() => { if (!bar.hidden) search(hits[index]?.start ?? 0, false); }).observe(code, { childList: true, characterData: true, subtree: true });
        return {
            open(replace) {
                const chosen = selection(input);
                hide();
                bar.hidden = false;
                if (chosen && !chosen.includes("\n")) query.value = chosen;
                if (replace) showReplace(true);
                search(input.selectionStart);
                query.focus(); query.select();
            }
        };
    }
    function find(input, replace) {
        if (!finders.has(input)) finders.set(input, createFinder(input));
        finders.get(input).open(replace);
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
        if (!event.ctrlKey || event.shiftKey || event.altKey || !["KeyT", "KeyF", "KeyH"].includes(event.code) || !current?.isConnected || !current.offsetParent
            || current.closest("[inert]") || document.querySelector("dialog:modal")) return;
        event.preventDefault();
        hide();
        if (event.code !== "KeyT") return find(current, event.code === "KeyH");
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
        find(input) { if (input) find(input, false); },
        refresh(input) { hide(); if (input) reportSelection(input); },
        selection: input => input ? selection(input) : null
    };
})();
