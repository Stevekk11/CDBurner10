(() => {
  const starsEl = document.getElementById('gh-stars-count');
  const issuesEl = document.getElementById('gh-issues-count');
  const downloadsEl = document.getElementById('gh-downloads-max');
  if (!starsEl && !issuesEl && !downloadsEl) return;

  const fmt = (n) => (n >= 1000 ? (n / 1000).toFixed(1).replace(/\.0$/, '') + 'k' : String(n));

  const computeRecentReleaseMax = (releases) => {
    if (!Array.isArray(releases)) return null;
    const mainReleases = releases
      .filter((r) => r && !r.draft && !r.prerelease && /^v\d+\.\d+\.\d+$/.test(r.tag_name || ''))
      .slice(0, 5);
    if (!mainReleases.length) return null;

    const totals = mainReleases.map((r) =>
      Array.isArray(r.assets)
        ? r.assets.reduce((sum, a) => sum + (typeof a.download_count === 'number' ? a.download_count : 0), 0)
        : 0
    );
    return Math.max(...totals);
  };

  const apply = (data) => {
    if (starsEl && typeof data.stargazers_count === 'number') {
      starsEl.textContent = fmt(data.stargazers_count);
    }
    if (issuesEl && typeof data.open_issues_count === 'number') {
      issuesEl.textContent = fmt(data.open_issues_count) + ' issues';
    }
    if (downloadsEl && typeof data.max_downloads === 'number') {
      downloadsEl.textContent = fmt(data.max_downloads) + ' already embracing discs';
    }
  };

  const cacheKey = 'cdb10-gh-repo-stats-v3';
  try {
    const cached = JSON.parse(sessionStorage.getItem(cacheKey) || 'null');
    if (cached && Date.now() - cached.ts < 600000) {
      apply(cached.data);
      return;
    }
  } catch {}

  const headers = { Accept: 'application/vnd.github+json' };
  const fetchJson = (url) =>
    fetch(url, { headers })
      .then((r) => (r.ok ? r.json() : null))
      .catch(() => null);

  Promise.all([
    fetchJson('https://api.github.com/repos/Stevekk11/CDBurner10'),
    downloadsEl ? fetchJson('https://api.github.com/repos/Stevekk11/CDBurner10/releases?per_page=15') : Promise.resolve(null),
  ]).then(([repoData, releasesData]) => {
    const merged = {
      stargazers_count: repoData && typeof repoData.stargazers_count === 'number' ? repoData.stargazers_count : null,
      open_issues_count: repoData && typeof repoData.open_issues_count === 'number' ? repoData.open_issues_count : null,
      max_downloads: computeRecentReleaseMax(releasesData),
    };
    if (merged.stargazers_count === null && merged.open_issues_count === null && merged.max_downloads === null) {
      return;
    }
    apply(merged);
    try {
      sessionStorage.setItem(cacheKey, JSON.stringify({ ts: Date.now(), data: merged }));
    } catch {}
  });
})();
