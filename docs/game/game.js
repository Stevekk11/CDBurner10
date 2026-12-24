const TRAY_LABELS = ['Disc Loaded', 'Ejecting…', 'Tray Open', 'Loading…'];
const MIC_LABELS = ['Desk', 'Inside Bay', 'Next Room'];

const el = {
  audioBtn: document.getElementById('audio-toggle-btn'),
  driveName: document.getElementById('drive-name'),
  driveBlurb: document.getElementById('drive-blurb'),
  trayPill: document.getElementById('tray-pill'),
  alertPill: document.getElementById('alert-pill'),
  discPlatter: document.getElementById('disc-platter'),
  discSvg: document.querySelector('.disc-svg'),
  rpmVal: document.getElementById('rpm-val'),
  speedVal: document.getElementById('speed-val'),
  mbVal: document.getElementById('mb-val'),
  zoneVal: document.getElementById('zone-val'),
  trackVal: document.getElementById('track-val'),
  coastersVal: document.getElementById('coasters-val'),
  savedVal: document.getElementById('saved-val'),
  rpmBar: document.getElementById('rpm-bar'),
  bufBar: document.getElementById('buf-bar'),
  bufVal: document.getElementById('buf-val'),
  wobbleBar: document.getElementById('wobble-bar'),
  trackBar: document.getElementById('track-bar'),
  notice: document.getElementById('game-notice'),
  tipText: document.getElementById('tip-text'),
  nextTipBtn: document.getElementById('next-tip-btn'),
  drivesGrid: document.getElementById('drives-grid'),
  btnSpin: document.getElementById('btn-spin'),
  btnBrake: document.getElementById('btn-brake'),
  btnStorm: document.getElementById('btn-storm'),
  btnBlip: document.getElementById('btn-blip'),
  btnEject: document.getElementById('btn-eject'),
  btnScratch: document.getElementById('btn-scratch'),
  btnUnderrun: document.getElementById('btn-underrun'),
  btnAuto: document.getElementById('btn-auto'),
  btnCav: document.getElementById('btn-cav'),
  btnZDown: document.getElementById('btn-zdown'),
  btnZUp: document.getElementById('btn-zup'),
  btnAntiVib: document.getElementById('btn-antivib'),
  btnMic: document.getElementById('btn-mic'),
  volumeSlider: document.getElementById('volume-slider'),
  volumeVal: document.getElementById('volume-val'),
};

const state = {
  ready: false,
  audioRunning: false,
  drives: [],
  tips: [],
  disasters: [],
  currentDrive: 0,
  tipIdx: 0,
  disasterIdx: 0,
  latchedThrottle: 0,
  holdSpin: false,
  holdBrake: false,
  holdStorm: false,
  autoCav: true,
  antiVib: true,
  autoDemo: false,
  mic: 0,
  volume: 0.8,
  rpm: 0,
  wobbleG: 0,
  discAngle: 0,
  lastAnimMs: performance.now(),
};

let worker = null;
let audioCtx = null;
let workletNode = null;
let noticeTimer = null;

function setNotice(text, timeoutMs = 5000) {
  el.notice.textContent = text;
  if (noticeTimer) clearTimeout(noticeTimer);
  if (timeoutMs > 0) {
    noticeTimer = setTimeout(() => {
      if (state.audioRunning) {
        el.notice.textContent = 'Live 96 kHz WebAssembly audio active — hold W to spin up, E to eject, B to scratch, or A for Auto-Demo.';
      }
    }, timeoutMs);
  }
}

function send(msg) {
  if (worker) worker.postMessage(msg);
}

function syncThrottle() {
  const target = state.holdSpin ? 1.0 : state.latchedThrottle;
  send({ type: 'throttle', value: target });
}

function updateLatchButtons() {
  document.querySelectorAll('.latch-btn').forEach((btn) => {
    const d = Number(btn.dataset.digit);
    const val = d === 0 ? 0 : d / 9;
    btn.classList.toggle('is-active', Math.abs(state.latchedThrottle - val) < 0.02 && state.latchedThrottle > 0);
  });
}

function selectDrive(index) {
  if (!state.drives.length) return;
  const count = state.drives.length;
  state.currentDrive = ((index % count) + count) % count;
  state.latchedThrottle = 0;
  updateLatchButtons();
  send({ type: 'select-drive', index: state.currentDrive });

  const d = state.drives[state.currentDrive];
  el.driveName.textContent = d.name;
  el.driveBlurb.textContent = d.blurb;
  if (d.quirk) el.tipText.textContent = d.quirk;

  el.drivesGrid.querySelectorAll('.drive-option').forEach((btn, i) => {
    btn.setAttribute('aria-selected', i === state.currentDrive ? 'true' : 'false');
  });
  updateAntiVibLabel();
}

function updateAntiVibLabel() {
  const d = state.drives[state.currentDrive];
  if (d && !d.hasBurnProof) {
    el.btnAntiVib.textContent = 'BURN-Proof: NONE (T)';
    el.btnAntiVib.setAttribute('aria-pressed', 'false');
  } else {
    el.btnAntiVib.textContent = `BURN-Proof: ${state.antiVib ? 'ON' : 'OFF'} (T)`;
    el.btnAntiVib.setAttribute('aria-pressed', state.antiVib ? 'true' : 'false');
  }
}

function renderDriveButtons() {
  el.drivesGrid.textContent = '';
  state.drives.forEach((d, idx) => {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'drive-option';
    btn.setAttribute('role', 'option');
    btn.setAttribute('aria-selected', idx === state.currentDrive ? 'true' : 'false');

    const num = document.createElement('span');
    num.className = 'drive-option-num';
    num.textContent = String(idx + 1).padStart(2, '0');

    const label = document.createElement('span');
    label.textContent = d.name;

    btn.append(num, label);
    btn.addEventListener('click', () => {
      ensureAudioStarted();
      selectDrive(idx);
    });
    el.drivesGrid.appendChild(btn);
  });
}

function applyTelemetry(t) {
  const spec = state.drives[state.currentDrive] || { maxRpm: 10000 };
  state.rpm = t.rpm;
  state.wobbleG = t.wobbleG;

  el.rpmVal.textContent = Math.round(t.rpm).toLocaleString();
  el.speedVal.textContent = `${t.speedX.toFixed(1)}x`;
  el.mbVal.textContent = `${t.dataMBs.toFixed(2)} MB/s`;
  el.zoneVal.textContent = t.zone === 0 ? 'IDLE' : `${t.zoneSpeed}x`;
  el.trackVal.textContent = `${String(Math.round(t.track * 99)).padStart(2, '0')}/99`;
  el.coastersVal.textContent = String(t.coasters);
  el.savedVal.textContent = String(t.savedCoasters);

  const scale = Math.max(600, spec.maxRpm * 1.06);
  el.rpmBar.style.inlineSize = `${Math.min(100, Math.max(0, (t.rpm / scale) * 100)).toFixed(1)}%`;
  el.bufBar.style.inlineSize = `${Math.min(100, Math.max(0, t.bufferPct)).toFixed(1)}%`;
  el.bufBar.classList.toggle('is-low', t.bufferLow || t.bufferPct < 25);
  el.bufVal.textContent = `${Math.round(t.bufferPct)}%`;
  el.wobbleBar.style.inlineSize = `${Math.min(100, Math.abs(t.wobbleG) * 62).toFixed(1)}%`;
  el.trackBar.style.inlineSize = `${Math.min(100, Math.max(0, t.track * 100)).toFixed(1)}%`;

  el.trayPill.textContent = TRAY_LABELS[t.tray] || 'Disc Loaded';
  el.discPlatter.classList.toggle('is-open', t.tray === 1 || t.tray === 2);
  el.discPlatter.classList.toggle('is-jet', t.jetMode);

  let alertText = '';
  let isDanger = false;
  if (t.coasterRuined) {
    alertText = 'COASTER!';
    isDanger = true;
  } else if (t.burnProofActive) {
    alertText = 'BURN-PROOF';
  } else if (t.scratch) {
    alertText = 'RETRY!';
    isDanger = true;
  } else if (t.jetMode) {
    alertText = 'JET 48x';
  } else if (t.seeking) {
    alertText = 'SEEK';
  }

  if (alertText) {
    el.alertPill.hidden = false;
    el.alertPill.textContent = alertText;
    el.alertPill.classList.toggle('game-pill--danger', isDanger);
  } else {
    el.alertPill.hidden = true;
  }

  if (t.tookCoasterEvent && state.disasters.length) {
    const msg = state.disasters[state.disasterIdx % state.disasters.length];
    state.disasterIdx++;
    setNotice(`COASTER #${t.coasters}: ${msg}`, 7500);
  } else if (t.tookBurnProofEvent) {
    setNotice(`BURN-Proof paused the laser & saved your disc! (#${t.savedCoasters} saved)`, 5500);
  }
}

async function ensureAudioStarted() {
  if (!state.ready) return;
  if (audioCtx && audioCtx.state === 'running') return;

  try {
    if (!audioCtx) {
      audioCtx = new AudioContext({ sampleRate: 48000, latencyHint: 'interactive' });
      await audioCtx.audioWorklet.addModule(new URL('./pcm-worklet.js', import.meta.url));
      workletNode = new AudioWorkletNode(audioCtx, 'pcm-ring-worklet', {
        numberOfInputs: 0,
        numberOfOutputs: 1,
        outputChannelCount: [2],
      });
      workletNode.connect(audioCtx.destination);

      const channel = new MessageChannel();
      worker.postMessage({ type: 'attach-worklet' }, [channel.port1]);
      workletNode.port.postMessage({ type: 'attach-worker' }, [channel.port2]);
    }

    await audioCtx.resume();
    state.audioRunning = true;
    el.audioBtn.textContent = 'Mute Audio';
    setNotice('Live 96 kHz WebAssembly audio active — hold W to spin up, E to eject, B to scratch, or A for Auto-Demo.', 0);
  } catch (err) {
    setNotice(`Audio could not start: ${err.message || err}`, 0);
  }
}

async function toggleAudio() {
  if (!state.ready) return;
  if (!audioCtx || audioCtx.state !== 'running') {
    await ensureAudioStarted();
  } else {
    await audioCtx.suspend();
    state.audioRunning = false;
    el.audioBtn.textContent = 'Resume Audio';
    setNotice('Audio paused. Click Resume Audio to continue.', 0);
  }
}

function shutdown() {
  if (audioCtx) {
    audioCtx.close().catch(() => {});
    audioCtx = null;
  }
  if (worker) {
    worker.terminate();
    worker = null;
  }
}

function animateDisc(now) {
  const dt = Math.min(0.1, (now - state.lastAnimMs) / 1000);
  state.lastAnimMs = now;

  if (state.rpm > 1 && el.discSvg) {
    // Visual spin speed (capped so spokes remain smoothly visible on 60Hz displays)
    const degPerSec = Math.min(1800, (state.rpm / 60) * 60);
    state.discAngle = (state.discAngle + degPerSec * dt) % 360;
    const jitter = Math.abs(state.wobbleG) > 0.15 ? (Math.sin(now * 0.08) * state.wobbleG * 1.8) : 0;
    el.discSvg.style.transform = `translateX(${jitter.toFixed(2)}px) rotate(${state.discAngle.toFixed(1)}deg)`;
  }

  requestAnimationFrame(animateDisc);
}

function bindHoldButton(btn, onChange) {
  const down = (e) => {
    e.preventDefault();
    ensureAudioStarted();
    btn.classList.add('is-active');
    onChange(true);
  };
  const up = () => {
    btn.classList.remove('is-active');
    onChange(false);
  };
  btn.addEventListener('pointerdown', down);
  btn.addEventListener('pointerup', up);
  btn.addEventListener('pointerleave', up);
  btn.addEventListener('pointercancel', up);
}

function initWorker() {
  worker = new Worker(new URL('./audio-worker.js', import.meta.url), { type: 'module' });
  worker.onmessage = (e) => {
    const msg = e.data;
    if (!msg) return;
    if (msg.type === 'ready') {
      state.ready = true;
      state.drives = msg.drives;
      state.tips = msg.tips;
      state.disasters = msg.disasters;
      renderDriveButtons();
      selectDrive(0);
      if (msg.telemetry) applyTelemetry(msg.telemetry);
      setNotice('WebAssembly engine ready! Click Start Audio (or press W / A) to hear the drive.');
    } else if (msg.type === 'telemetry') {
      applyTelemetry(msg.data);
    } else if (msg.type === 'error') {
      el.driveName.textContent = 'WebAssembly Engine Unavailable';
      el.driveBlurb.textContent = 'Compile optical-order.wasm via installer/build-game-wasm.ps1 (done automatically on deploy).';
      setNotice(`WASM load error: ${msg.message}`, 0);
    }
  };
  worker.onerror = (err) => {
    setNotice(`Worker error: ${err.message || 'failed to load optical-order.wasm'}`, 0);
  };
  worker.postMessage({ type: 'init' });
}

// Button bindings
el.audioBtn.addEventListener('click', toggleAudio);

bindHoldButton(el.btnSpin, (on) => {
  if (on && state.autoDemo) {
    state.autoDemo = false;
    el.btnAuto.setAttribute('aria-pressed', 'false');
    send({ type: 'auto-demo', on: false });
  }
  state.holdSpin = on;
  syncThrottle();
});

bindHoldButton(el.btnBrake, (on) => {
  if (on && state.autoDemo) {
    state.autoDemo = false;
    el.btnAuto.setAttribute('aria-pressed', 'false');
    send({ type: 'auto-demo', on: false });
  }
  state.holdBrake = on;
  send({ type: 'brake', value: on ? 0.9 : 0 });
});

bindHoldButton(el.btnStorm, (on) => {
  state.holdStorm = on;
  send({ type: 'seek-storm', on });
});

el.btnBlip.addEventListener('click', () => {
  ensureAudioStarted();
  state.autoDemo = false;
  el.btnAuto.setAttribute('aria-pressed', 'false');
  send({ type: 'seek-blip' });
});

el.btnEject.addEventListener('click', () => {
  ensureAudioStarted();
  send({ type: 'eject' });
  setNotice('Cup holder toggled!');
});

el.btnScratch.addEventListener('click', () => {
  ensureAudioStarted();
  send({ type: 'scratch' });
  setNotice('Bad sector! Retrying track… (grab the toothpaste)');
});

el.btnUnderrun.addEventListener('click', () => {
  ensureAudioStarted();
  send({ type: 'underrun' });
  const d = state.drives[state.currentDrive];
  setNotice(
    d && d.hasBurnProof && state.antiVib
      ? 'Host I/O stalled! Buffer draining… (BURN-Proof standing by)'
      : 'Host I/O stalled! NO BURN-Proof — brace for a coaster!'
  );
});

el.btnAuto.addEventListener('click', () => {
  ensureAudioStarted();
  state.autoDemo = !state.autoDemo;
  el.btnAuto.setAttribute('aria-pressed', state.autoDemo ? 'true' : 'false');
  send({ type: 'auto-demo', on: state.autoDemo });
  setNotice(state.autoDemo ? 'Auto-demo: full 48x burn cycle engaged' : 'Auto-demo stopped');
});

el.btnCav.addEventListener('click', () => {
  ensureAudioStarted();
  state.autoCav = !state.autoCav;
  el.btnCav.textContent = `Mode: ${state.autoCav ? 'CAV' : 'Z-CLV'} (G)`;
  el.btnCav.setAttribute('aria-pressed', state.autoCav ? 'true' : 'false');
  send({ type: 'auto-cav', on: state.autoCav });
});

el.btnZDown.addEventListener('click', () => {
  ensureAudioStarted();
  state.autoCav = false;
  el.btnCav.textContent = 'Mode: Z-CLV (G)';
  el.btnCav.setAttribute('aria-pressed', 'false');
  send({ type: 'shift-zone', delta: -1 });
});

el.btnZUp.addEventListener('click', () => {
  ensureAudioStarted();
  state.autoCav = false;
  el.btnCav.textContent = 'Mode: Z-CLV (G)';
  el.btnCav.setAttribute('aria-pressed', 'false');
  send({ type: 'shift-zone', delta: 1 });
});

el.btnAntiVib.addEventListener('click', () => {
  ensureAudioStarted();
  state.antiVib = !state.antiVib;
  send({ type: 'anti-vib', on: state.antiVib });
  updateAntiVibLabel();
  setNotice(state.antiVib ? 'Anti-vibration & BURN-Proof ON' : 'Anti-vibration OFF: desk resonance & coasters unlocked!');
});

el.btnMic.addEventListener('click', () => {
  ensureAudioStarted();
  state.mic = (state.mic + 1) % 3;
  el.btnMic.textContent = `Mic: ${MIC_LABELS[state.mic]} (C)`;
  send({ type: 'mic', value: state.mic });
});

el.nextTipBtn.addEventListener('click', () => {
  if (!state.tips.length) return;
  state.tipIdx = (state.tipIdx + 1) % state.tips.length;
  el.tipText.textContent = `Tip: ${state.tips[state.tipIdx]}`;
});

el.volumeSlider.addEventListener('input', () => {
  state.volume = Number(el.volumeSlider.value) / 100;
  el.volumeVal.textContent = `${Math.round(state.volume * 100)}%`;
  send({ type: 'volume', value: state.volume });
});

document.querySelectorAll('.latch-btn').forEach((btn) => {
  btn.addEventListener('click', () => {
    ensureAudioStarted();
    const digit = Number(btn.dataset.digit);
    state.latchedThrottle = digit === 0 ? 0 : digit / 9;
    state.autoDemo = false;
    state.autoCav = true;
    el.btnAuto.setAttribute('aria-pressed', 'false');
    el.btnCav.textContent = 'Mode: CAV (G)';
    el.btnCav.setAttribute('aria-pressed', 'true');
    send({ type: 'auto-demo', on: false });
    send({ type: 'auto-cav', on: true });
    syncThrottle();
    updateLatchButtons();
  });
});

// Keyboard shortcuts matching native Optical Order
window.addEventListener('keydown', (e) => {
  if (e.target && (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA')) return;
  const k = e.key.toLowerCase();

  if (['arrowup', 'arrowdown', 'arrowleft', 'arrowright', ' '].includes(k)) {
    e.preventDefault();
  }

  ensureAudioStarted();

  if (k === 'w' || k === 'arrowup') {
    if (!state.holdSpin) {
      state.holdSpin = true;
      state.latchedThrottle = 0;
      state.autoDemo = false;
      el.btnAuto.setAttribute('aria-pressed', 'false');
      el.btnSpin.classList.add('is-active');
      send({ type: 'auto-demo', on: false });
      syncThrottle();
      updateLatchButtons();
    }
  } else if (k === 's' || k === 'arrowdown') {
    if (!state.holdBrake) {
      state.holdBrake = true;
      state.latchedThrottle = 0;
      state.autoDemo = false;
      el.btnAuto.setAttribute('aria-pressed', 'false');
      el.btnBrake.classList.add('is-active');
      send({ type: 'auto-demo', on: false });
      send({ type: 'brake', value: 0.9 });
      updateLatchButtons();
    }
  } else if (k === 'v') {
    if (!state.holdStorm) {
      state.holdStorm = true;
      el.btnStorm.classList.add('is-active');
      send({ type: 'seek-storm', on: true });
    }
  } else if (e.repeat) {
    return;
  } else if (k === ' ') {
    el.btnBlip.click();
  } else if (k === 'e') {
    el.btnEject.click();
  } else if (k === 'b') {
    el.btnScratch.click();
  } else if (k === 'u') {
    el.btnUnderrun.click();
  } else if (k === 'a') {
    el.btnAuto.click();
  } else if (k === 'g') {
    el.btnCav.click();
  } else if (k === 'x') {
    el.btnZUp.click();
  } else if (k === 'z') {
    el.btnZDown.click();
  } else if (k === 't') {
    el.btnAntiVib.click();
  } else if (k === 'c') {
    el.btnMic.click();
  } else if (k === 'h') {
    el.nextTipBtn.click();
  } else if (k === 'arrowright' || k === 'n') {
    selectDrive(state.currentDrive + 1);
  } else if (k === 'arrowleft' || k === 'p') {
    selectDrive(state.currentDrive - 1);
  } else if (k >= '0' && k <= '9') {
    const d = Number(k);
    state.latchedThrottle = d === 0 ? 0 : d / 9;
    state.autoDemo = false;
    state.autoCav = true;
    el.btnAuto.setAttribute('aria-pressed', 'false');
    el.btnCav.textContent = 'Mode: CAV (G)';
    el.btnCav.setAttribute('aria-pressed', 'true');
    send({ type: 'auto-demo', on: false });
    send({ type: 'auto-cav', on: true });
    syncThrottle();
    updateLatchButtons();
  } else if (k === '+' || k === '=') {
    el.volumeSlider.value = String(Math.min(150, Number(el.volumeSlider.value) + 10));
    el.volumeSlider.dispatchEvent(new Event('input'));
  } else if (k === '-') {
    el.volumeSlider.value = String(Math.max(0, Number(el.volumeSlider.value) - 10));
    el.volumeSlider.dispatchEvent(new Event('input'));
  }
});

window.addEventListener('keyup', (e) => {
  const k = e.key.toLowerCase();
  if (k === 'w' || k === 'arrowup') {
    state.holdSpin = false;
    el.btnSpin.classList.remove('is-active');
    syncThrottle();
  } else if (k === 's' || k === 'arrowdown') {
    state.holdBrake = false;
    el.btnBrake.classList.remove('is-active');
    send({ type: 'brake', value: 0 });
  } else if (k === 'v') {
    state.holdStorm = false;
    el.btnStorm.classList.remove('is-active');
    send({ type: 'seek-storm', on: false });
  }
});

window.addEventListener('pagehide', shutdown);

initWorker();
requestAnimationFrame(animateDisc);
