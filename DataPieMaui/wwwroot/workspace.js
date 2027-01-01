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
        const name = dialog.querySelector("[data-new-name]");
        if (name?.value) name.select();
    }
};

// Handle the shortcut before the SQL editor's file-save handler.
document.addEventListener("keydown", event => {
    if (!event.ctrlKey || event.code !== "KeyS" || event.shiftKey || event.altKey || event.isComposing) return;
    const save = event.target.closest("dialog[open]")?.querySelector("[data-definition-save]");
    if (!save) return;
    event.preventDefault();
    event.stopPropagation();
    if (!event.repeat && !save.disabled) save.click();
}, true);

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
    const down = event.key === "ArrowDown";
    const next = options[index < 0 ? (down ? 0 : options.length - 1) : index + (down ? 1 : -1)];
    if (next) { next.focus(); return; }

    const current = options[index];
    const row = current.closest("li");
    const list = row.parentElement;
    const neighbor = () => down ? row.nextElementSibling : row.previousElementSibling;
    const spacer = neighbor();
    if (!spacer?.offsetHeight || spacer.querySelector("[data-import-target]")) {
        if (!down) search.focus();
        return;
    }

    // At the edge of the rendered rows, wait for the next row to be mounted.
    const observer = new MutationObserver(() => {
        if (!dropdown.open || !current.isConnected || document.activeElement !== current) { stop(); return; }
        const option = neighbor()?.querySelector("[data-import-target]:not(:disabled)");
        if (option) { option.focus(); stop(); }
    });
    const timeout = setTimeout(stop, 500);
    function stop() { clearTimeout(timeout); observer.disconnect(); }
    observer.observe(list, { childList: true });
    // Include the overscan rows between the focused option and the viewport.
    list.scrollTop = down ? row.offsetTop + row.offsetHeight - list.clientHeight + row.offsetHeight
        : row.offsetTop - row.offsetHeight;
});

// Up and Down move a procedure in the execution order. The list scrolls only to keep it in view.
document.addEventListener("keydown", event => {
    if ((event.key === "ArrowDown" || event.key === "ArrowUp") && event.target.closest?.(".run-list")) event.preventDefault();
});

// Up and Down move through the lists of tables, views and procedures. The object is opened after a short rest.
(() => {
    const names = ".object-browser-item, .sql-object-name";
    const rowOf = item => item.closest(".sql-object-row") ?? item;
    // The empty space that stands for rows that are not drawn yet.
    const undrawn = element => element?.tagName === "DIV" && element.offsetHeight > 0 && !element.matches(names) && !element.querySelector(names) ? element : null;
    let opening;
    document.addEventListener("keydown", event => {
        if (event.key !== "ArrowDown" && event.key !== "ArrowUp" || event.ctrlKey || event.shiftKey || event.altKey) return;
        const item = event.target.closest?.(names);
        if (!item) return;
        event.preventDefault();
        const down = event.key === "ArrowDown", next = down ? "nextElementSibling" : "previousElementSibling", back = down ? "previousElementSibling" : "nextElementSibling";
        const row = rowOf(item), list = item.closest(".object-browser-list, .sql-object-list");
        // Scrolling draws the missing rows, and the next key press moves on. A longer way could remove the focused row.
        if (undrawn(row[next])) return list.scrollBy(0, down ? row.offsetHeight : -row.offsetHeight);
        const items = [...list.querySelectorAll(names)].filter(other => other.offsetParent && !other.disabled);
        const target = items[items.indexOf(item) + (down ? 1 : -1)];
        if (!target) return;
        const space = rowOf(target).parentElement !== row.parentElement || rowOf(target) !== row[next] ? undrawn(rowOf(target)[back]) : null;
        if (space) return space.scrollIntoView({ block: down ? "start" : "end" });
        target.focus();
        clearTimeout(opening);
        opening = setTimeout(() => { if (document.activeElement === target) target.click(); }, 150);
    });
})();
