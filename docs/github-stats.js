(() => {
  const starsEl = document.getElementById('gh-stars-count');
  const issuesEl = document.getElementById('gh-issues-count');
  if (!starsEl || !issuesEl) return;

  const fmt = (n) => (n >= 1000 ? (n / 1000).toFixed(1).replace(/\.0$/, '') + 'k' : String(n));
  const apply = (data) => {
    if (typeof data.stargazers_count === 'number') {
      starsEl.textContent = fmt(data.stargazers_count);
    }
    if (typeof data.open_issues_count === 'number') {
      issuesEl.textContent = fmt(data.open_issues_count) + ' issues';
    }
  };

  const cacheKey = 'cdb10-gh-repo-stats';
  try {
    const cached = JSON.parse(sessionStorage.getItem(cacheKey) || 'null');
    if (cached && Date.now() - cached.ts < 600000) {
      apply(cached.data);
      return;
    }
  } catch {}

  fetch('https://api.github.com/repos/Stevekk11/CDBurner10', {
    headers: { Accept: 'application/vnd.github+json' },
  })
    .then((r) => (r.ok ? r.json() : null))
    .then((data) => {
      if (!data) return;
      apply(data);
      try {
        sessionStorage.setItem(
          cacheKey,
          JSON.stringify({
            ts: Date.now(),
            data: {
              stargazers_count: data.stargazers_count,
              open_issues_count: data.open_issues_count,
            },
          })
        );
      } catch {}
    })
    .catch(() => {});
})();
