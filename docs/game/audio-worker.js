import initOpticalOrder from './optical-order.js';

let wasm = null;
let audioPtr = 0;
let audioCapacityFrames = 0;
let dblPtr = 0;
let intPtr = 0;
let workletPort = null;
let lastTelemetryMs = 0;

function ensureAudioBuffer(frames) {
  if (frames <= audioCapacityFrames && audioPtr !== 0) return;
  if (audioPtr !== 0) wasm._free(audioPtr);
  audioPtr = wasm._malloc(frames * 2 * 4);
  audioCapacityFrames = frames;
}

function readTelemetry() {
  wasm._sim_get_telemetry(dblPtr, intPtr);
  // Read HEAP views fresh after Wasm calls in case ALLOW_MEMORY_GROWTH detached the buffer.
  const d = new Float64Array(wasm.HEAPF64.buffer, dblPtr, 9);
  const k = new Int32Array(wasm.HEAP32.buffer, intPtr, 18);
  return {
    rpm: d[0],
    targetRpm: d[1],
    speedX: d[2],
    throttle: d[3],
    brake: d[4],
    track: d[5],
    wobbleG: d[6],
    bufferPct: d[7],
    dataMBs: d[8],
    zone: k[0],
    zoneSpeed: k[1],
    tray: k[2],
    discIn: k[3] === 1,
    spinning: k[4] === 1,
    seeking: k[5] === 1,
    burning: k[6] === 1,
    scratch: k[7] === 1,
    bufferLow: k[8] === 1,
    autoCav: k[9] === 1,
    antiVib: k[10] === 1,
    jetMode: k[11] === 1,
    burnProofActive: k[12] === 1,
    coasterRuined: k[13] === 1,
    coasters: k[14],
    savedCoasters: k[15],
    tookCoasterEvent: k[16] === 1,
    tookBurnProofEvent: k[17] === 1,
  };
}

function handleRenderRequest(frames) {
  if (!wasm || !workletPort) return;
  ensureAudioBuffer(frames);
  wasm._sim_render(audioPtr, frames);

  // Copy interleaved stereo samples out of linear memory into a transferable Float32Array.
  const pcm = new Float32Array(wasm.HEAPF32.buffer, audioPtr, frames * 2).slice();
  workletPort.postMessage({ type: 'pcm', samples: pcm }, [pcm.buffer]);

  const now = performance.now();
  if (now - lastTelemetryMs >= 45) {
    lastTelemetryMs = now;
    self.postMessage({ type: 'telemetry', data: readTelemetry() });
  }
}

self.onmessage = async (e) => {
  const msg = e.data;
  if (!msg) return;

  if (msg.type === 'init') {
    try {
      wasm = await initOpticalOrder();
      wasm._sim_init();
      dblPtr = wasm._malloc(9 * 8);
      intPtr = wasm._malloc(18 * 4);
      ensureAudioBuffer(512);

      const driveCount = wasm._sim_get_drive_count();
      const drives = [];
      for (let i = 0; i < driveCount; i++) {
        drives.push({
          index: i,
          name: wasm.UTF8ToString(wasm._sim_get_drive_name(i)),
          blurb: wasm.UTF8ToString(wasm._sim_get_drive_blurb(i)),
          quirk: wasm.UTF8ToString(wasm._sim_get_drive_quirk(i)),
          maxRpm: wasm._sim_get_drive_max_rpm(i),
          hasBurnProof: wasm._sim_get_drive_has_burn_proof(i) === 1,
        });
      }

      const tipCount = wasm._sim_get_tip_count();
      const tips = [];
      for (let i = 0; i < tipCount; i++) {
        tips.push(wasm.UTF8ToString(wasm._sim_get_tip(i)));
      }

      const disasterCount = wasm._sim_get_disaster_count();
      const disasters = [];
      for (let i = 0; i < disasterCount; i++) {
        disasters.push(wasm.UTF8ToString(wasm._sim_get_disaster(i)));
      }

      self.postMessage({
        type: 'ready',
        drives,
        tips,
        disasters,
        telemetry: readTelemetry(),
      });
    } catch (err) {
      self.postMessage({ type: 'error', message: String(err) });
    }
    return;
  }

  if (msg.type === 'attach-worklet' && e.ports && e.ports[0]) {
    workletPort = e.ports[0];
    workletPort.onmessage = (we) => {
      if (we.data && we.data.type === 'render') {
        handleRenderRequest(we.data.frames || 512);
      }
    };
    return;
  }

  if (!wasm) return;

  switch (msg.type) {
    case 'select-drive':
      wasm._sim_select_drive(msg.index | 0);
      break;
    case 'throttle':
      wasm._sim_set_throttle(Number(msg.value) || 0);
      break;
    case 'brake':
      wasm._sim_set_brake(Number(msg.value) || 0);
      break;
    case 'seek-storm':
      wasm._sim_set_seek_storm(msg.on ? 1 : 0);
      break;
    case 'auto-cav':
      wasm._sim_set_auto_cav(msg.on ? 1 : 0);
      break;
    case 'anti-vib':
      wasm._sim_set_anti_vib(msg.on ? 1 : 0);
      break;
    case 'auto-demo':
      wasm._sim_set_auto_demo(msg.on ? 1 : 0);
      break;
    case 'shift-zone':
      wasm._sim_shift_zone(msg.delta | 0);
      break;
    case 'eject':
      wasm._sim_eject();
      break;
    case 'seek-blip':
      wasm._sim_seek_blip();
      break;
    case 'scratch':
      wasm._sim_scratch();
      break;
    case 'underrun':
      wasm._sim_underrun();
      break;
    case 'mic':
      wasm._sim_set_mic(msg.value | 0);
      break;
    case 'volume':
      wasm._sim_set_volume(Number(msg.value) || 0);
      break;
    case 'poll-telemetry':
      self.postMessage({ type: 'telemetry', data: readTelemetry() });
      break;
  }
};
