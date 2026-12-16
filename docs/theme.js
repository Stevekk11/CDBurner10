(() => {
  const storageKey = 'color-scheme';
  const meta = document.querySelector('meta[name="color-scheme"]');
  const lightMedia = window.matchMedia('(prefers-color-scheme: light)');

  const getStoredScheme = () => {
    try {
      const value = localStorage.getItem(storageKey);
      return value === 'light' || value === 'dark' ? value : null;
    } catch {
      return null;
    }
  };

  const applyScheme = (stored) => {
    if (meta) {
      meta.content = stored || 'light dark';
    }
  };

  const getRenderedScheme = (stored) => {
    if (stored) return stored;
    return lightMedia.matches ? 'light' : 'dark';
  };

  applyScheme(getStoredScheme());

  const syncButton = () => {
    const btn = document.getElementById('theme-toggle');
    if (!btn) return;
    const rendered = getRenderedScheme(getStoredScheme());
    const label = rendered === 'dark' ? 'Switch to light mode' : 'Switch to dark mode';
    btn.setAttribute('aria-label', label);
    btn.setAttribute('title', label);
    btn.setAttribute('aria-pressed', String(rendered === 'dark'));
  };

  const init = () => {
    const btn = document.getElementById('theme-toggle');
    if (!btn) return;

    syncButton();

    btn.addEventListener('click', () => {
      const systemScheme = lightMedia.matches ? 'light' : 'dark';
      const current = getRenderedScheme(getStoredScheme());
      const target = current === 'dark' ? 'light' : 'dark';

      try {
        if (target !== systemScheme) {
          localStorage.setItem(storageKey, target);
        } else {
          localStorage.removeItem(storageKey);
        }
      } catch {}

      applyScheme(target !== systemScheme ? target : null);
      syncButton();
    });

    window.addEventListener('storage', (e) => {
      if (e.key === storageKey) {
        applyScheme(getStoredScheme());
        syncButton();
      }
    });

    lightMedia.addEventListener('change', syncButton);
  };

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init, { once: true });
  } else {
    init();
  }
})();
