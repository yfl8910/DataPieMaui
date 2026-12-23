window.dataPie = {
    async copyText(text) { await navigator.clipboard.writeText(text); },
    showDialog(id) {
        const dialog = document.getElementById(id);
        if (!dialog || dialog.open) return;
        dialog.addEventListener('cancel', event => {
            event.preventDefault();
            (dialog.querySelector('[data-dismiss]') || dialog.querySelector('[data-accept]')).click();
        });
        dialog.showModal();
        (dialog.querySelector('[data-dismiss]') || dialog.querySelector('[data-accept]')).focus();
    }
};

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
