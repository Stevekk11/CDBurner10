class PcmRingWorklet extends AudioWorkletProcessor {
  constructor() {
    super();
    this.capacity = 48000; // 1 second stereo ring capacity (frames)
    this.ringL = new Float32Array(this.capacity);
    this.ringR = new Float32Array(this.capacity);
    this.readPos = 0;
    this.writePos = 0;
    this.queued = 0;
    this.workerPort = null;
    this.pendingRequests = 0;
    this.targetFrames = 3072; // ~64ms jitter buffer

    this.port.onmessage = (e) => {
      const msg = e.data;
      if (msg && msg.type === 'attach-worker' && e.ports && e.ports[0]) {
        this.workerPort = e.ports[0];
        this.workerPort.onmessage = (we) => this.onWorkerChunk(we.data);
        this.requestMore();
      } else if (msg && msg.type === 'reset') {
        this.readPos = 0;
        this.writePos = 0;
        this.queued = 0;
        this.pendingRequests = 0;
      }
    };
  }

  onWorkerChunk(msg) {
    if (!msg || msg.type !== 'pcm') return;
    this.pendingRequests = Math.max(0, this.pendingRequests - 1);
    const data = msg.samples;
    const frames = data.length >> 1;
    for (let i = 0; i < frames; i++) {
      if (this.queued >= this.capacity) break;
      this.ringL[this.writePos] = data[i * 2];
      this.ringR[this.writePos] = data[i * 2 + 1];
      this.writePos = (this.writePos + 1) % this.capacity;
      this.queued++;
    }
    this.requestMore();
  }

  requestMore() {
    if (!this.workerPort) return;
    const chunkFrames = 512;
    while (this.queued + this.pendingRequests * chunkFrames < this.targetFrames) {
      this.pendingRequests++;
      this.workerPort.postMessage({ type: 'render', frames: chunkFrames });
    }
  }

  process(_inputs, outputs) {
    const out = outputs[0];
    if (!out || out.length === 0) return true;
    const outL = out[0];
    const outR = out.length > 1 ? out[1] : out[0];
    const n = outL.length;

    for (let i = 0; i < n; i++) {
      if (this.queued > 0) {
        outL[i] = this.ringL[this.readPos];
        outR[i] = this.ringR[this.readPos];
        this.readPos = (this.readPos + 1) % this.capacity;
        this.queued--;
      } else {
        outL[i] = 0;
        outR[i] = 0;
      }
    }

    this.requestMore();
    return true;
  }
}

registerProcessor('pcm-ring-worklet', PcmRingWorklet);
