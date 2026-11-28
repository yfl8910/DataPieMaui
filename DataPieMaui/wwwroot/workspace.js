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

dataPie.insertSql = (area, text) => {
    if (!area || area.disabled) return;
    area.setRangeText(text, area.selectionStart, area.selectionEnd, "end");
    area.dispatchEvent(new Event("input", { bubbles: true }));
    area.focus();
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
