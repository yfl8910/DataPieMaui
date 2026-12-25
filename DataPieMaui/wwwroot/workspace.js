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
