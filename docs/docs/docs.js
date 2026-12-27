/* CDBurner10 Technical Docs — Lightweight Search, Drawer, Copy & TOC */
(() => {
  const root = document.documentElement;
  const docsBase = document.body.dataset.docsBase || './';

  /* 1. Optional Light / Dark Theme Toggle (defaults to crisp Light theme) */
  const savedTheme = localStorage.getItem('cdb10-docs-theme');
  if (savedTheme === 'dark') {
    root.dataset.theme = 'dark';
  }
  const themeBtn = document.getElementById('theme-toggle');
  function syncThemeLabel() {
    if (!themeBtn) return;
    const isDark = root.dataset.theme === 'dark';
    themeBtn.setAttribute('aria-pressed', String(isDark));
    themeBtn.textContent = isDark ? 'Light' : 'Dark';
  }
  syncThemeLabel();
  if (themeBtn) {
    themeBtn.addEventListener('click', () => {
      const nextDark = root.dataset.theme !== 'dark';
      if (nextDark) {
        root.dataset.theme = 'dark';
        localStorage.setItem('cdb10-docs-theme', 'dark');
      } else {
        delete root.dataset.theme;
        localStorage.setItem('cdb10-docs-theme', 'light');
      }
      syncThemeLabel();
    });
  }

  /* 2. Mobile Navigation Drawer (<dialog> + scroll-snap + fallbacks) */
  const drawer = document.getElementById('docs-drawer');
  const openBtn = document.getElementById('drawer-open');
  if (drawer && openBtn) {
    const scroller = drawer.querySelector('.Drawer-scroller');
    const sheet = drawer.querySelector('.Drawer-sheet');
    const closeBtn = document.getElementById('drawer-close');
    const desktopNav = document.getElementById('desktop-sidebar-nav');
    const drawerNavTarget = document.getElementById('drawer-nav-target');

    if (desktopNav && drawerNavTarget) {
      drawerNavTarget.replaceChildren(
        ...Array.from(desktopNav.childNodes, (node) => node.cloneNode(true))
      );
    }

    async function openDrawer() {
      drawer.showModal();
      if (!CSS.supports('scroll-initial-target', 'nearest')) {
        scroller.scrollTo({ left: scroller.offsetWidth, behavior: 'instant' });
        await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
      }
      scroller.scrollTo({ left: 0, behavior: 'auto' });
    }

    function closeDrawer() {
      scroller.scrollTo({ left: scroller.offsetWidth, behavior: 'auto' });
    }

    if (!CSS.supports('animation-timeline: scroll()')) {
      scroller.addEventListener('scroll', () => {
        if (!sheet.offsetWidth) return;
        const ratio = Math.max(0, Math.min(1, 1 - scroller.scrollLeft / sheet.offsetWidth));
        drawer.style.setProperty('--drawer-backdrop', String(ratio));
      });
    }

    const visibleThreshold = Math.max(0.001, 1 / Math.max(window.innerWidth, 1));
    const observer = new IntersectionObserver(
      (entries) => {
        const entry = entries.at(-1);
        if (!entry) return;
        if (entry.intersectionRatio < visibleThreshold && drawer.open) {
          drawer.close();
          openBtn.setAttribute('aria-expanded', 'false');
        }
        if (entry.intersectionRatio === 1) {
          openBtn.setAttribute('aria-expanded', 'true');
        }
      },
      { root: drawer, threshold: [visibleThreshold, 1] }
    );
    observer.observe(sheet);

    openBtn.addEventListener('click', openDrawer);
    if (closeBtn) closeBtn.addEventListener('click', closeDrawer);
    drawer.addEventListener('click', (e) => {
      if (!sheet.contains(e.target)) closeDrawer();
    });
    drawer.addEventListener('cancel', (e) => {
      if (e.cancelable) {
        e.preventDefault();
        closeDrawer();
      }
    });
  }

  /* 3. Copy-to-clipboard buttons for code blocks */
  const liveRegion = document.createElement('div');
  liveRegion.className = 'visually-hidden';
  liveRegion.setAttribute('aria-live', 'polite');
  document.body.appendChild(liveRegion);

  document.querySelectorAll('.docs-main pre').forEach((pre) => {
    const wrapper = document.createElement('div');
    wrapper.className = 'code-block';
    pre.parentNode.insertBefore(wrapper, pre);
    wrapper.appendChild(pre);

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'copy-btn';
    btn.textContent = 'Copy';
    btn.setAttribute('aria-label', 'Copy code block');
    btn.addEventListener('click', async () => {
      const code = pre.querySelector('code')?.textContent ?? pre.textContent ?? '';
      try {
        await navigator.clipboard.writeText(code.trimEnd());
        btn.textContent = 'Copied';
        liveRegion.textContent = 'Code copied to clipboard.';
        setTimeout(() => { btn.textContent = 'Copy'; }, 1600);
      } catch {
        btn.textContent = 'Failed';
        setTimeout(() => { btn.textContent = 'Copy'; }, 1600);
      }
    });
    wrapper.appendChild(btn);
  });

  /* 4. Right-hand "On this page" active heading tracker */
  const tocLinks = Array.from(document.querySelectorAll('.docs-toc a[href^="#"]'));
  if (tocLinks.length > 0) {
    const headings = tocLinks
      .map((a) => document.getElementById(a.getAttribute('href').slice(1)))
      .filter(Boolean);

    const headingObserver = new IntersectionObserver(
      (entries) => {
        const visible = entries.find((e) => e.isIntersecting);
        if (!visible) return;
        tocLinks.forEach((a) => {
          a.classList.toggle('is-active', a.getAttribute('href') === `#${visible.target.id}`);
        });
      },
      { rootMargin: '-72px 0px -70% 0px', threshold: 0 }
    );
    headings.forEach((h) => headingObserver.observe(h));
  }

  /* 5. Lightweight client-side documentation search */
  const SEARCH_INDEX = [
    { title: 'Overview & Getting Started', path: '', section: 'Start', keywords: 'install msi portable settings.json ffmpeg ffprobe tsmuxer requirements windows x64 dotnet winui3' },
    { title: 'Portable Mode & Legacy Migration', path: '#portable-mode', section: 'Start', keywords: 'portable.flag config.ini usersettings.ini dxp axp cdburnerxp localappdata' },
    { title: 'CLI Reference (cdbxpcmd.exe)', path: 'cli/', section: 'CLI', keywords: 'cdbxpcmd command line automation script powershell batch arguments flags' },
    { title: 'CLI: --burn-data & --burn-iso', path: 'cli/#burn-data', section: 'CLI', keywords: 'burn-data burn-iso udf iso9660 joliet layout dxp import verify close eject' },
    { title: 'CLI: --burn-audio & --burn-video', path: 'cli/#burn-audio', section: 'CLI', keywords: 'burn-audio burn-video dao tao flac wav mp3 video_ts dvd-video' },
    { title: 'CLI: --dvd-to-mp4', path: 'cli/#dvd-to-mp4', section: 'CLI', keywords: 'dvd-to-mp4 ffmpeg nvenc qsv amf libx264 crf preset bwdif deinterlace audio sub' },
    { title: 'CLI: --finalize (Unfinalized DVD-R)', path: 'cli/#finalize', section: 'CLI', keywords: 'finalize scanonly playall unfinalized dvd-r dvd-rw lg recorder track 1' },
    { title: 'CLI: Label Variables & Exit Codes', path: 'cli/#label-variables', section: 'CLI', keywords: '$year $month $day $user $date exit codes hresult' },
    { title: 'Optical Burning & Authoring', path: 'burning/', section: 'Burning', keywords: 'imapi2 spti scsi mmc data disc iso9660 udf el torito bootable spanning' },
    { title: 'Floating DropBox', path: 'burning/#dropbox', section: 'Burning', keywords: 'dropbox floating window drag drop paste files staging data disc audio cd' },
    { title: 'ISO Editor (GUI & CLI --edit-iso)', path: 'burning/#iso-editor', section: 'Burning', keywords: 'iso editor edit iso anyburn iso master extract rename remove add udf joliet iso9660 el torito boot record uefi bios in-place save edit-iso' },
    { title: 'Audio CD Burning & Ripping', path: 'burning/#audio-cd', section: 'Burning', keywords: 'red book cd-da dao-96 sao tao cd-text replaygain crossfade cue m3u wpl nra' },
    { title: 'DVD-Video Authoring', path: 'burning/#dvd-video', section: 'Burning', keywords: 'video_ts pal ntsc mpeg2 subtitles srt ass vobsub pgs udf 1.02' },
    { title: 'Blu-ray Video Authoring (tsMuxeR)', path: 'burning/#bluray-video', section: 'Burning', keywords: 'blu-ray bdmv tsmuxer bd-25 bd-50 bd-re 1080p 1080i 720p iso' },
    { title: 'DVD Ripping, Protection & Recovery', path: 'dvd-ripping-recovery/', section: 'DVD & Recovery', keywords: 'libdvdnav libdvdread libdvdcss css arccos ripguard 99-title fake title' },
    { title: 'Hitachi/LG Riplock & 12x Read Speed', path: 'dvd-ripping-recovery/#riplock-speed', section: 'DVD & Recovery', keywords: 'riplock hitachi lg 12x speed unlockdvdriplock bufferedripstream' },
    { title: 'VobSub-to-SRT OCR & GPU Encoding', path: 'dvd-ripping-recovery/#encoding-ocr', section: 'DVD & Recovery', keywords: 'tesseract ocr vobsub srt mov_text nvenc qsv amf mf libx264 bwdif' },
    { title: 'Unfinalized DVD Recovery & Finalize', path: 'dvd-ripping-recovery/#unfinalized-dvd', section: 'DVD & Recovery', keywords: 'unfinalized camcorder raw mpeg-2 ps sector scanner finalize track 1 udf 1.02' },
    { title: 'LAN Multi-Machine Control', path: 'lan-control/', section: 'LAN', keywords: 'lan tls 1.3 multicast 239.255.10.10 49100 49101 passphrase peer pairing' },
    { title: 'LAN Protocol, Security & Firewall', path: 'lan-control/#protocol-security', section: 'LAN', keywords: 'sha-256 fingerprint challenge response 256 kib chunk firewall subnet' },
    { title: 'Configuration, Architecture & Building', path: 'configuration-and-building/', section: 'Internals', keywords: 'settings.json architecture native dll build dotnet wix msi upscaler' },
    { title: 'Telemetry & Privacy (Opt-In & Zero-Telemetry Build)', path: 'configuration-and-building/#telemetry-privacy', section: 'Internals', keywords: 'telemetry privacy posthog opt-in enabletelemetry anonymous id settings.json ip null' },
    { title: 'Companion Upscaler (Anime4K & ArtCNN)', path: 'configuration-and-building/#upscaler', section: 'Internals', keywords: 'upscaler anime4k artcnn libmpv directml onnx cuda colab cli-upscale' },
    { title: 'Building from Source & Native DLLs', path: 'configuration-and-building/#building', section: 'Internals', keywords: 'dotnet build test publish build-msi.ps1 libdvdread-8.dll libdvdnav-4.dll' }
  ];

  const searchInput = document.getElementById('docs-search-input');
  const searchResults = document.getElementById('docs-search-results');

  if (searchInput && searchResults) {
    searchInput.addEventListener('input', () => {
      const q = searchInput.value.trim().toLowerCase();
      if (!q) {
        searchResults.hidden = true;
        searchResults.replaceChildren();
        return;
      }
      const terms = q.split(/\s+/);
      const matches = SEARCH_INDEX.filter((item) => {
        const hay = `${item.title} ${item.section} ${item.keywords}`.toLowerCase();
        return terms.every((t) => hay.includes(t));
      }).slice(0, 8);

      if (matches.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'search-empty';
        empty.textContent = 'No matching documentation sections.';
        searchResults.replaceChildren(empty);
      } else {
        const nodes = matches.map((m) => {
          const link = document.createElement('a');
          link.className = 'search-result-item';
          link.href = `${docsBase}${m.path}`;

          const title = document.createElement('span');
          title.className = 'search-result-title';
          title.textContent = m.title;

          const meta = document.createElement('span');
          meta.className = 'search-result-meta';
          meta.textContent = m.section;

          link.append(title, meta);
          return link;
        });
        searchResults.replaceChildren(...nodes);
      }
      searchResults.hidden = false;
    });

    document.addEventListener('click', (e) => {
      if (!searchInput.contains(e.target) && !searchResults.contains(e.target)) {
        searchResults.hidden = true;
      }
    });

    document.addEventListener('keydown', (e) => {
      if (e.key === '/' && document.activeElement?.tagName !== 'INPUT' && document.activeElement?.tagName !== 'TEXTAREA') {
        e.preventDefault();
        searchInput.focus();
      } else if (e.key === 'Escape' && !searchResults.hidden) {
        searchResults.hidden = true;
        searchInput.blur();
      }
    });
  }
})();
