// Loaded in the head, so that the first paint already has the right colors.
window.dataPieTheme = (() => {
    const system = matchMedia('(prefers-color-scheme: dark)');
    let choice = 'light';
    try { choice = localStorage.getItem('theme') || choice; } catch { }
    const apply = () => {
        document.documentElement.dataset.theme = choice === 'dark' || choice === 'system' && system.matches ? 'dark' : 'light';
    };
    system.addEventListener('change', apply);
    apply();
    return {
        set(value) {
            choice = value;
            try { localStorage.setItem('theme', value); } catch { }
            apply();
        }
    };
})();
