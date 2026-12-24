// =============================================================================
//  WASM BRIDGE FOR BROWSER AUDIO WORKER (Optical Order)
// =============================================================================
#include <emscripten/emscripten.h>

namespace {
struct WasmSim {
    std::vector<DriveSpec> specs;
    std::unique_ptr<OpticalDrive> drive;
    Studio studio;
    AutoDriver autoDriver;
    int currentIdx = 0;
    double throttle = 0.0;
    double brake = 0.0;
    bool seekStorm = false;
    bool autoCav = true;
    bool antiVib = true;
    bool autoOn = false;
    double fadeLevel = 0.0;
    bool initialized = false;
};

WasmSim g_sim;
}

extern "C" {

EMSCRIPTEN_KEEPALIVE void sim_init() {
    if (g_sim.initialized) return;
    g_sim.specs = makeDrives();
    g_sim.currentIdx = 0;
    g_sim.drive = std::make_unique<OpticalDrive>(g_sim.specs[0]);
    g_sim.drive->start();
    g_sim.fadeLevel = 0.0;
    g_sim.initialized = true;
}

EMSCRIPTEN_KEEPALIVE int sim_get_drive_count() {
    sim_init();
    return static_cast<int>(g_sim.specs.size());
}

EMSCRIPTEN_KEEPALIVE const char* sim_get_drive_name(int idx) {
    sim_init();
    if (idx < 0 || idx >= static_cast<int>(g_sim.specs.size())) return "";
    return g_sim.specs[idx].name.c_str();
}

EMSCRIPTEN_KEEPALIVE const char* sim_get_drive_blurb(int idx) {
    sim_init();
    if (idx < 0 || idx >= static_cast<int>(g_sim.specs.size())) return "";
    return g_sim.specs[idx].blurb.c_str();
}

EMSCRIPTEN_KEEPALIVE const char* sim_get_drive_quirk(int idx) {
    sim_init();
    if (idx < 0 || idx >= static_cast<int>(g_sim.specs.size())) return "";
    return g_sim.specs[idx].funnyQuirk.c_str();
}

EMSCRIPTEN_KEEPALIVE double sim_get_drive_max_rpm(int idx) {
    sim_init();
    if (idx < 0 || idx >= static_cast<int>(g_sim.specs.size())) return 10000.0;
    return g_sim.specs[idx].maxRpm;
}

EMSCRIPTEN_KEEPALIVE int sim_get_drive_has_burn_proof(int idx) {
    sim_init();
    if (idx < 0 || idx >= static_cast<int>(g_sim.specs.size())) return 1;
    return g_sim.specs[idx].hasBurnProof ? 1 : 0;
}

EMSCRIPTEN_KEEPALIVE int sim_get_tip_count() {
    return static_cast<int>(funnyTips().size());
}

EMSCRIPTEN_KEEPALIVE const char* sim_get_tip(int idx) {
    const auto& tips = funnyTips();
    if (idx < 0 || idx >= static_cast<int>(tips.size())) return "";
    return tips[idx].c_str();
}

EMSCRIPTEN_KEEPALIVE int sim_get_disaster_count() {
    return static_cast<int>(coasterDisasters().size());
}

EMSCRIPTEN_KEEPALIVE const char* sim_get_disaster(int idx) {
    const auto& d = coasterDisasters();
    if (idx < 0 || idx >= static_cast<int>(d.size())) return "";
    return d[idx].c_str();
}

EMSCRIPTEN_KEEPALIVE void sim_select_drive(int idx) {
    sim_init();
    if (idx < 0 || idx >= static_cast<int>(g_sim.specs.size())) return;
    g_sim.currentIdx = idx;
    g_sim.drive = std::make_unique<OpticalDrive>(g_sim.specs[idx]);
    g_sim.drive->start();
    g_sim.autoDriver.reset();
    g_sim.fadeLevel = 0.0;
}

EMSCRIPTEN_KEEPALIVE void sim_set_throttle(double t) { g_sim.throttle = clampd(t, 0.0, 1.0); }
EMSCRIPTEN_KEEPALIVE void sim_set_brake(double b) { g_sim.brake = clampd(b, 0.0, 1.0); }
EMSCRIPTEN_KEEPALIVE void sim_set_seek_storm(int on) { g_sim.seekStorm = (on != 0); }
EMSCRIPTEN_KEEPALIVE void sim_set_auto_cav(int on) { g_sim.autoCav = (on != 0); }
EMSCRIPTEN_KEEPALIVE void sim_set_anti_vib(int on) { g_sim.antiVib = (on != 0); }
EMSCRIPTEN_KEEPALIVE void sim_set_auto_demo(int on) {
    g_sim.autoOn = (on != 0);
    g_sim.autoDriver.reset();
}
EMSCRIPTEN_KEEPALIVE void sim_shift_zone(int delta) {
    sim_init();
    g_sim.autoCav = false;
    g_sim.drive->shiftZone(delta);
}
EMSCRIPTEN_KEEPALIVE void sim_eject() {
    sim_init();
    g_sim.drive->toggleEject();
}
EMSCRIPTEN_KEEPALIVE void sim_seek_blip() {
    sim_init();
    g_sim.autoOn = false;
    g_sim.drive->triggerSeekBlip();
}
EMSCRIPTEN_KEEPALIVE void sim_scratch() {
    sim_init();
    g_sim.drive->triggerScratch();
}
EMSCRIPTEN_KEEPALIVE void sim_underrun() {
    sim_init();
    g_sim.drive->triggerUnderrun();
}
EMSCRIPTEN_KEEPALIVE void sim_set_mic(int mic) {
    g_sim.studio.mic.store(mic % 3);
}
EMSCRIPTEN_KEEPALIVE void sim_set_volume(double vol) {
    g_sim.studio.volume.store(clampd(vol, 0.0, 1.5));
}

EMSCRIPTEN_KEEPALIVE void sim_render(float* outInterleaved, int frames) {
    sim_init();
    if (!outInterleaved || frames <= 0) return;

    if (g_sim.autoOn) {
        g_sim.autoDriver.drive(*g_sim.drive, frames / static_cast<double>(RATE));
    } else {
        g_sim.drive->setThrottle(g_sim.throttle);
        g_sim.drive->setBrake(g_sim.brake);
        g_sim.drive->setSeekStorm(g_sim.seekStorm);
        g_sim.drive->setAutoCav(g_sim.autoCav);
    }
    g_sim.drive->setAntiVib(g_sim.antiVib);

    const double to = std::min(1.0, g_sim.fadeLevel + 0.12);
    g_sim.studio.render(*g_sim.drive, outInterleaved, frames, g_sim.fadeLevel, to);
    g_sim.fadeLevel = to;
}

// Writes 9 doubles into outDoubles and 18 ints into outInts
EMSCRIPTEN_KEEPALIVE void sim_get_telemetry(double* outDoubles, int* outInts) {
    sim_init();
    const Telemetry t = g_sim.drive->telemetry();
    const DriveSpec& s = g_sim.specs[g_sim.currentIdx];

    outDoubles[0] = t.rpm;
    outDoubles[1] = t.targetRpm;
    outDoubles[2] = t.speedX;
    outDoubles[3] = t.throttle;
    outDoubles[4] = t.brake;
    outDoubles[5] = t.track;
    outDoubles[6] = t.wobbleG;
    outDoubles[7] = t.bufferPct;
    outDoubles[8] = t.dataMBs;

    int zoneSpeed = 0;
    if (t.zone > 0 && !s.zones.empty()) {
        size_t zi = std::min(static_cast<size_t>(t.zone - 1), s.zones.size() - 1);
        zoneSpeed = static_cast<int>(s.zones[zi]);
    }

    outInts[0]  = t.zone;
    outInts[1]  = zoneSpeed;
    outInts[2]  = static_cast<int>(t.tray);
    outInts[3]  = t.discIn ? 1 : 0;
    outInts[4]  = t.spinning ? 1 : 0;
    outInts[5]  = t.seeking ? 1 : 0;
    outInts[6]  = t.burning ? 1 : 0;
    outInts[7]  = t.scratch ? 1 : 0;
    outInts[8]  = t.bufferLow ? 1 : 0;
    outInts[9]  = t.autoCav ? 1 : 0;
    outInts[10] = t.antiVib ? 1 : 0;
    outInts[11] = t.jetMode ? 1 : 0;
    outInts[12] = t.burnProofActive ? 1 : 0;
    outInts[13] = t.coasterRuined ? 1 : 0;
    outInts[14] = t.coasters;
    outInts[15] = t.savedCoasters;
    outInts[16] = g_sim.drive->takeCoasterEvent() ? 1 : 0;
    outInts[17] = g_sim.drive->takeBurnProofEvent() ? 1 : 0;
}

} // extern "C"
