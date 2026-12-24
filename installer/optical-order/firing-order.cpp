// =============================================================================
//  OPTICAL ORDER  -  a physically based optical drive sound simulator in C++17
//  (adapted from Firing Order, reusing its DSP, studio, audio & terminal core)
//  SPDX-License-Identifier: MIT
// =============================================================================
//
//  There are no audio samples and no third-party libraries in here. Every sound
//  is synthesized live at 96,000 Hz from a physical model of an optical drive:
//
//    * a 3-phase brushless DC spindle motor with pole commutation & PWM whine
//    * polycarbonate disc aerodynamics inside a 5.25" bay & bezel slit (from a
//      quiet 1x hum to a 10,800 rpm 52x jet-engine turbine roar)
//    * voice-coil laser focus & tracking actuator ticks ("tik-tik-tik")
//    * worm-gear stepper or linear sled motor seeks ("GRZZT! krt-krt-bzt!")
//    * motorized tray / slot-load gears, latch clack & magnetic hub clamp snap
//    * disc eccentricity & desk/chassis rattle when anti-vibration is off
//
//  BUILD
//    Linux     g++ -O2 -std=c++17 firing-order.cpp -o firing-order -pthread -ldl
//    macOS     clang++ -O2 -std=c++17 firing-order.cpp -o firing-order -framework AudioToolbox
//    Windows   cl /O2 /std:c++17 /EHsc /utf-8 firing-order.cpp           (Visual Studio)
//              g++ -O2 -std=c++17 firing-order.cpp -o firing-order.exe -static -lwinmm   (MinGW)
//    (always build with optimisation on; a debug build may be too slow for live audio)
//
//  RUN
//    firing-order                              interactive, live sound
//    firing-order --list                       list the optical drives
//    firing-order --render 1 burn_48x.wav 30   render drive 1 to a WAV, 30 seconds
//    firing-order --render-all folder 30       render every drive
//    firing-order --test                       check every drive on this computer
//
//  ADD YOUR OWN DRIVE: see makeDrives(), section 5. Loudness is set automatically.
// =============================================================================

#if defined(_WIN32)
  #ifndef NOMINMAX
  #define NOMINMAX
  #endif
  #ifndef WIN32_LEAN_AND_MEAN
  #define WIN32_LEAN_AND_MEAN
  #endif
  #include <windows.h>
  #include <mmsystem.h>
  #ifdef _MSC_VER
    #pragma comment(lib, "winmm.lib")
    #pragma comment(lib, "user32.lib")
  #endif
#else
  #include <dlfcn.h>
  #include <fcntl.h>
  #include <signal.h>
  #include <termios.h>
  #include <unistd.h>
  #if defined(__APPLE__)
    #include <AudioToolbox/AudioToolbox.h>
  #endif
#endif
#if defined(__SSE2__) || defined(_M_X64)
  #include <xmmintrin.h>
  #define HAS_SSE 1
#endif

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include "tray_samples.h"

// =============================================================================
//  1. CONSTANTS AND SMALL HELPERS
// =============================================================================

constexpr double PI   = 3.14159265358979323846;
constexpr int    RATE = 48000;            // output sample rate
constexpr double SR   = RATE * 2.0;       // simulation rate (2x oversampled)
constexpr double DT   = 1.0 / SR;

static double clampd(double x, double lo, double hi) { return x < lo ? lo : (x > hi ? hi : x); }
static double smooth01(double x) { x = clampd(x, 0, 1); return x * x * (3 - 2 * x); }
static double lpCoef(double fc, double sr = SR) { return 1.0 - std::exp(-2 * PI * fc / sr); }

// Very small numbers make CPUs crawl; tell the CPU to round them to zero.
static void flushDenormals() {
#ifdef HAS_SSE
    _mm_setcsr(_mm_getcsr() | 0x8040);
#endif
}

struct Rng {
    uint32_t s = 0x9E3779B9u;
    uint32_t next() { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return s; }
    double uni()   { return next() * (1.0 / 4294967296.0); }       // 0..1
    double bi()    { return uni() * 2.0 - 1.0; }                    // -1..1
    double gauss() { return (uni() + uni() + uni() + uni() - 2.0) * 1.732; }
};

struct OnePole {                                                    // 6 dB/oct low-pass
    double a = 1, z = 0;
    void   set(double fc, double sr = SR) { a = lpCoef(fc, sr); }
    double lp(double x) { z += a * (x - z); return z; }
    double hp(double x) { z += a * (x - z); return x - z; }
};

struct Biquad {
    double b0 = 1, b1 = 0, b2 = 0, a1 = 0, a2 = 0, z1 = 0, z2 = 0;
    void bandpass(double f, double q, double sr) {
        double w = 2 * PI * f / sr, al = std::sin(w) / (2 * q), a0 = 1 + al;
        b0 = al / a0; b1 = 0; b2 = -b0; a1 = -2 * std::cos(w) / a0; a2 = (1 - al) / a0;
    }
    void lowpass(double f, double q, double sr) {
        double w = 2 * PI * f / sr, al = std::sin(w) / (2 * q), a0 = 1 + al, c = std::cos(w);
        b1 = (1 - c) / a0; b0 = b2 = b1 / 2; a1 = -2 * c / a0; a2 = (1 - al) / a0;
    }
    double run(double x) {
        double y = b0 * x + z1;
        z1 = b1 * x - a1 * y + z2;
        z2 = b2 * x - a2 * y;
        return y;
    }
};

struct Delay {
    std::vector<float> buf;
    size_t mask = 0, w = 0;
    void init(double maxSamples) {
        size_t n = 16;
        while (n < static_cast<size_t>(maxSamples) + 8) n <<= 1;
        buf.assign(n, 0.0f); mask = n - 1; w = 0;
    }
    void write(double x) { buf[w & mask] = static_cast<float>(x); ++w; }
    double read(double d) const {                                   // d >= 1
        size_t i = static_cast<size_t>(d);
        double f = d - static_cast<double>(i);
        return buf[(w - i) & mask] * (1 - f) + buf[(w - i - 1) & mask] * f;
    }
};

// =============================================================================
//  2. ACOUSTIC BAY CAVITY: 1-D waveguides for the 5.25" bay & bezel slit
// =============================================================================

struct Pipe {
    Delay fwd, bwd;                 // wave running toward the bezel / reflecting back
    OnePole lossF, lossB;           // plastic & sheet-metal wall damping
    double D = 10;                  // travel time in samples
    double g = 0.92;                // broadband reflection loss
    double outF = 0, outB = 0;

    void init(double len, double c, double lossHz, double gain) {
        D = std::max(3.0, len / c * SR);
        fwd.init(D * 1.5 + 8); bwd.init(D * 1.5 + 8);
        lossF.set(lossHz); lossB.set(lossHz);
        g = gain;
    }
    void arrive() {
        outF = lossF.lp(fwd.read(D)) * g;
        outB = lossB.lp(bwd.read(D)) * g;
    }
    void send(double inF, double inB) { fwd.write(inF); bwd.write(inB); }
};

// =============================================================================
//  3. OPTICAL DRIVE DESCRIPTION
// =============================================================================

enum class LoaderKind { Tray, Slot, TopLid };
enum class MediaKind  { CD, DVD, BD, GD, MiniDVD };

struct DriveSpec {
    std::string name, blurb, funnyQuirk;
    LoaderKind loader = LoaderKind::Tray;
    MediaKind  media  = MediaKind::CD;

    double idleRpm = 500;           // quiet spinning speed (1x-2x idle)
    double maxRpm  = 10000;         // full burn/read speed (48x CD ~ 10,000 rpm)
    double maxX    = 48.0;          // advertised speed rating (e.g. 48x CD, 16x DVD)
    double discDia = 1.0;           // 1.0 = 120 mm disc, 0.67 = 80 mm mini-disc
    double inertia = 0.00018;       // spindle + disc rotational inertia (kg*m^2)
    double torque  = 0.095;         // BLDC spindle torque (N*m, sets spin-up punch)
    double brakeT  = 0.14;          // electromagnetic braking strength (N*m)
    int    poles   = 12;            // BLDC commutation poles per rev

    // Sled / stepper motor & optical pickup
    bool   stepper    = true;       // true = worm-gear stepper, false = linear voice-coil
    double seekSpeed  = 3.4;        // full-stroke tracks/sec
    double stepRate   = 420.0;      // stepper pulses per full-stroke unit
    double sledHz     = 520.0;      // stepper gear resonance
    double sledLevel  = 1.0;        // seek loudness
    double clickLevel = 0.85;       // laser focus/tracking clickiness
    double focusHz    = 2400.0;     // objective lens actuator click pitch
    double dyingLaser = 0.0;        // 0..1: extra spontaneous focus retries

    // Aerodynamics, bay cavity & chassis
    double bayLen     = 0.175;      // 5.25" bay acoustic length (metres)
    double bayLossHz  = 5200.0;
    double jetLevel   = 1.15;       // high-RPM aerodynamic jet-engine roar
    double motorLevel = 0.75;       // BLDC turbine & PWM whine
    double wobble     = 0.28;       // disc eccentricity / label imbalance
    double deskBoom   = 0.65;       // chassis-to-desk vibration coupling
    double trayPitch  = 320.0;      // tray/slot DC motor pitch, Hz
    double trayTime   = 1.15;       // seconds to open/close
    bool   cracked      = false;    // unhinged cracked / off-center disc chaos
    bool   hasBurnProof = true;     // hardware BURN-Proof / JustLink buffer underrun protection

    std::array<double, 3> chassis{{680, 1750, 3600}};    // metal/plastic bay formants, Hz
    std::array<double, 2> jetHz{{1150, 2950}};           // bezel vent turbine tones, Hz

    std::vector<double> zones{1, 4, 8, 16, 24, 32, 40, 48};  // selectable speed zones (like gears)
};

// =============================================================================
//  4. THE OPTICAL DRIVE SIMULATION
// =============================================================================

enum class TrayState { Closed, Ejecting, Open, Loading };

struct Telemetry {
    double rpm = 0, targetRpm = 0, speedX = 0, throttle = 0, brake = 0;
    double track = 0;               // 0.0 (inner lead-in) .. 1.0 (outer lead-out)
    double wobbleG = 0;             // instantaneous tracking / vibration excursion (-1.6 .. +1.6)
    double bufferPct = 100.0;       // burn buffer fill 0..100%
    double dataMBs = 0;             // transfer rate MB/s
    int    zone = 0;                // 0 = idle, 1..N = speed zone
    TrayState tray = TrayState::Closed;
    bool   discIn = true, spinning = false, seeking = false, burning = false;
    bool   scratch = false, bufferLow = false, autoCav = true, antiVib = true;
    bool   jetMode = false, burnProofActive = false, coasterRuined = false;
    int    coasters = 0, savedCoasters = 0;
};

class OpticalDrive {
public:
    DriveSpec spec;

    explicit OpticalDrive(const DriveSpec& s, bool calibrate = true) : spec(s) {
        build();
        if (calibrate) calibrateLevels();
    }

    // ---- controls (mirrors Engine's clean interface) ------------------------
    void setThrottle(double t) { gasTarget = clampd(t, 0, 1); }
    void setBrake(double b)    { brakeTarget = clampd(b, 0, 1); }
    void setSeekStorm(bool on) { seekStorm = on; }
    void setAutoCav(bool on)   { autoCav = on; }
    void setAntiVib(bool on)   { antiVib = on; }

    void start() {
        tray = TrayState::Loading;
        trayT = 0.0;
        trayStage = 0;
        discIn = true;
        omega = 0;
        headPos = 0.35;
        headTarget = 0.02;
        zone = 0;
        if (spec.loader != LoaderKind::TopLid) playTraySample(false);
    }
    void warmStart() {
        tray = TrayState::Closed;
        discIn = true;
        omega = spec.idleRpm * 2 * PI / 60;
        headPos = headTarget = 0.08;
        zone = 1;
    }

    void toggleEject() {
        if (tray == TrayState::Closed || tray == TrayState::Loading) {
            tray = TrayState::Ejecting;
            trayT = 0.0;
            trayStage = (rpm() < 220.0) ? 1 : 0;
            scratchT = 0.0;
            zone = 0;
            if (trayStage == 1 && spec.loader != LoaderKind::TopLid) playTraySample(true);
            else if (spec.loader == LoaderKind::TopLid) { latchClick = 1.0; clampSnap = 0.65; }
        } else if (tray == TrayState::Open || tray == TrayState::Ejecting) {
            tray = TrayState::Loading;
            trayT = 0.0;
            trayStage = 0;
            discIn = true;
            if (spec.loader != LoaderKind::TopLid) playTraySample(false);
            else latchClick = 0.85;
        }
    }

    void triggerSeekBlip() {
        if (tray != TrayState::Closed || !discIn) return;
        double next = clampd(headPos + (rng.bi() * 0.45), 0.02, 0.98);
        if (std::fabs(next - headPos) < 0.08) next = headPos > 0.5 ? 0.12 : 0.88;
        headTarget = next;
        focusPulse(0.75);
    }

    void triggerScratch() {
        if (tray != TrayState::Closed || !discIn) return;
        scratchT = 2.6 + 1.2 * rng.uni();
        retryTimer = 0.0;
        buffer = std::max(0.0, buffer - 68.0);
        focusPulse(1.0);
    }

    void triggerUnderrun() {
        if (tray != TrayState::Closed || !discIn) return;
        underrunDrainT = 2.2;
        buffer = std::min(buffer, 26.0);
        focusPulse(0.65);
    }

    bool takeCoasterEvent() {
        const bool ev = coasterEvent;
        coasterEvent = false;
        return ev;
    }
    bool takeBurnProofEvent() {
        const bool ev = burnProofEvent;
        burnProofEvent = false;
        return ev;
    }

    enum class Shift { Ok, AtEnd };
    Shift shiftZone(int dir) {
        if (tray != TrayState::Closed || !discIn) return Shift::AtEnd;
        const int maxZ = static_cast<int>(spec.zones.size());
        int to = std::max(0, std::min(maxZ, zone + dir));
        if (to == zone) return Shift::AtEnd;
        zone = to;
        // Changing speed zones (Z-CLV) triggers a quick sled seek & focus check
        if (zone > 0) {
            headTarget = clampd(0.08 + 0.86 * (zone - 1) / std::max(1, maxZ - 1) + 0.04 * rng.bi(), 0.03, 0.97);
            focusPulse(0.65);
        }
        return Shift::Ok;
    }
    void setZone(int z) {
        zone = std::max(0, std::min(static_cast<int>(spec.zones.size()), z));
    }

    Telemetry telemetry() const {
        Telemetry t;
        t.rpm = rpm();
        t.targetRpm = targetRpmNow;
        t.throttle = thr;
        t.brake = brake;
        const double maxR = std::max(1.0, spec.maxRpm);
        const double cavFactor = 0.42 + 0.58 * headPos;
        t.speedX = (t.rpm / maxR) * spec.maxX * (autoCav ? cavFactor : 1.0);
        if (t.rpm < 30.0) t.speedX = 0.0;
        const double baseMB = spec.media == MediaKind::BD ? 4.50
                            : spec.media == MediaKind::DVD ? 1.385
                            : spec.media == MediaKind::MiniDVD ? 1.385
                            : 0.150;
        t.dataMBs = t.speedX * baseMB;
        t.track = headPos;
        t.wobbleG = wobbleMeter;
        t.bufferPct = buffer;
        t.zone = zone;
        t.tray = tray;
        t.discIn = discIn;
        t.spinning = tray == TrayState::Closed && t.rpm > 80.0;
        t.seeking = std::fabs(headVel) > 0.08;
        t.burning = t.spinning && thr > 0.45 && scratchT <= 0.0;
        t.scratch = scratchT > 0.0;
        t.bufferLow = buffer < 35.0;
        t.autoCav = autoCav;
        t.antiVib = antiVib;
        t.jetMode = t.rpm > 6500.0;
        t.burnProofActive = burnProofPause;
        t.coasterRuined = coasterPanicT > 0.0 || lastDiscCoaster;
        t.coasters = coasterCount;
        t.savedCoasters = savedCoasterCount;
        return t;
    }

    double rpm() const { return omega * 60.0 / (2.0 * PI); }

    double desk = 0.0;              // chassis/desk vibration (5th mic signal, mirrors Engine::road)

    // One simulation step at 96 kHz. Fills stereo bay radiation, aerodynamic air, and mechanics.
    void step(double& bayL, double& bayR, double& air, double& mech) {
        updateControls();
        updateTrayAndMechanics();
        updateSpindle();
        updateSledAndLaser();

        const double motorSig = synthMotor();
        const double aeroSig  = synthAero();
        const double sledSig  = synthSled();
        const double focusSig = synthFocus();
        const double traySig  = synthTray();
        desk = synthDesk();

        // Feed acoustic energy into the two 5.25" bay waveguides (left/right bezel vents)
        bayPipeL.arrive();
        bayPipeR.arrive();
        const double exciteL = aeroSig * 0.95 + motorSig * 0.55 + sledSig * 0.65 + focusSig * 0.50 + traySig * 0.60;
        const double exciteR = aeroSig * 0.90 + motorSig * 0.50 + sledSig * 0.45 + focusSig * 0.60 + traySig * 0.55;
        const double reflL = -bezelLpL.lp(bayPipeL.outF) * 0.72;
        const double reflR = -bezelLpR.lp(bayPipeR.outF) * 0.72;
        bayPipeL.send(bayPipeL.outB + exciteL * 0.48, reflL);
        bayPipeR.send(bayPipeR.outB + exciteR * 0.48, reflR);

        const double radL = bayPipeL.outF + reflL + exciteL * 0.35;
        const double radR = bayPipeR.outF + reflR + exciteR * 0.35;

        // Chassis formants colour the mechanical channel
        const double rawMech = motorSig * 0.75 + sledSig * 1.15 + focusSig * 1.35 + traySig * 1.10;
        const double chas = res[0].run(rawMech) * 1.1 + res[1].run(rawMech) * 0.95 + res[2].run(rawMech) * 0.75;
        const double mechMix = mechLp.lp(rawMech * 0.45 + chas * 0.85);

        bayL = radL * gBay + traySig * 0.68;
        bayR = radR * gBay + traySig * 0.68;
        air  = aeroSig * gAir;
        mech = mechMix * gMech + traySig * 0.42;
    }

private:
    Rng rng;
    Pipe bayPipeL, bayPipeR;
    OnePole bezelLpL, bezelLpR, mechLp;
    OnePole aeroLp, aeroHp, bearingLp, trayBrushLp, deskLp, rattleHp, stepLp;
    Biquad res[3], jetFormant[2], focusBp, sledBp, bearingBp, trayGearBp, clampBp;

    // State
    TrayState tray = TrayState::Closed;
    bool   discIn = true, autoCav = true, antiVib = true, seekStorm = false;
    bool   muteExtras = false, holdRpm = false;
    double gasTarget = 0, brakeTarget = 0, thr = 0, brake = 0;
    double omega = 0, targetRpmNow = 0, motorT = 0, shaftPh = 0;
    double pwmPh = 0, wobDrift = 0, wobbleMeter = 0;
    unsigned sampleTick = 0;
    double headPos = 0.1, headTarget = 0.1, headVel = 0, stepPh = 0;
    double focusEnv = 0, focusRing = 0, focusPh = 0, clickCooldown = 0;
    double latchClick = 0, clampSnap = 0, endThud = 0;
    double trayT = 0, trayMotorOn = 0, trayPh = 0;
    const uint8_t* trayBuf = nullptr;
    size_t trayBufLen = 0;
    double trayBufPos = 0.0, trayBufRate = 0.25;
    int    trayStage = 0, zone = 0;
    double scratchT = 0, retryTimer = 0, idleSeekTimer = 1.5, buffer = 100.0;
    double underrunDrainT = 0, coasterPanicT = 0;
    bool   burnProofPause = false, lastDiscCoaster = false;
    bool   coasterEvent = false, burnProofEvent = false;
    int    coasterCount = 0, savedCoasterCount = 0;
    double gBay = 1.0, gAir = 1.0, gMech = 1.0;

    void build() {
        const double cAir = 343.0;
        bayPipeL.init(spec.bayLen * 1.00, cAir, spec.bayLossHz, 0.88);
        bayPipeR.init(spec.bayLen * 1.09, cAir, spec.bayLossHz * 0.96, 0.88);
        bezelLpL.set(4200); bezelLpR.set(3900);
        mechLp.set(11000);

        for (int i = 0; i < 3; ++i) res[i].bandpass(spec.chassis[i], i == 0 ? 2.4 : 3.2, SR);
        jetFormant[0].bandpass(spec.jetHz[0], 3.8, SR);
        jetFormant[1].bandpass(spec.jetHz[1], 4.5, SR);
        focusBp.bandpass(spec.focusHz, 6.5, SR);
        sledBp.bandpass(spec.sledHz, 3.2, SR);
        bearingBp.bandpass(820.0, 2.2, SR);
        trayGearBp.bandpass(clampd(spec.trayPitch * 3.8, 650.0, 2400.0), 3.2, SR);
        clampBp.bandpass(540.0, 2.8, SR);

        aeroLp.set(2200); aeroHp.set(160);
        bearingLp.set(1400); trayBrushLp.set(3200);
        deskLp.set(210); rattleHp.set(1800); stepLp.set(4500);
    }

    // Virtual dyno normalization so every drive sits at a consistent studio level.
    void calibrateLevels() {
        OpticalDrive t(spec, false);
        t.tray = TrayState::Closed; t.discIn = true; t.holdRpm = true;
        t.thr = t.gasTarget = 0.85;
        t.omega = spec.maxRpm * 0.78 * 2.0 * PI / 60.0;
        t.headTarget = 0.9; t.headPos = 0.1;
        t.muteExtras = true;
        double eBay = 0, eAir = 0, eMech = 0; int k = 0;
        OnePole hL, hR, hA, hM; hL.set(35); hR.set(35); hA.set(35); hM.set(35);
        const int warm = static_cast<int>(SR * 0.20), total = static_cast<int>(SR * 0.55);
        for (int s = 0; s < total; ++s) {
            if (s % static_cast<int>(SR * 0.14) == 0) t.headTarget = t.headTarget > 0.5 ? 0.12 : 0.88;
            double a, b, c, d; t.step(a, b, c, d);
            a = hL.hp(a); b = hR.hp(b); c = hA.hp(c); d = hM.hp(d);
            if (s > warm) { eBay += a * a + b * b; eAir += c * c; eMech += d * d; ++k; }
        }
        gBay  = 1.0 / std::sqrt(eBay  / (k + 1) + 1e-12);
        gAir  = 1.0 / std::sqrt(eAir  / (k + 1) + 1e-12);
        gMech = 1.0 / std::sqrt(eMech / (k + 1) + 1e-12);
    }

    void focusPulse(double amp = 0.8) {
        focusEnv = std::max(focusEnv, amp);
        focusRing = 1.0;
    }

    void playTraySample(bool eject) {
        trayBuf = eject ? TRAY_EJECT_ULAW : TRAY_LOAD_ULAW;
        trayBufLen = eject ? TRAY_EJECT_ULAW_LEN : TRAY_LOAD_ULAW_LEN;
        trayBufPos = 0.0;
        const double pitchScale = clampd(spec.trayPitch / 320.0, 0.78, 1.25);
        trayBufRate = (TRAY_SAMPLE_RATE / SR) * pitchScale;
    }

    static double travel(double now, double to, double upSec, double downSec) {
        return now + clampd(to - now, -DT / downSec, DT / upSec);
    }

    void updateControls() {
        thr   = travel(thr,   gasTarget,   0.18, 0.25);
        brake = travel(brake, brakeTarget, 0.14, 0.12);
        if (tray == TrayState::Closed && discIn && autoCav) {
            // Map continuous throttle to a zone indicator for the HUD
            const int maxZ = static_cast<int>(spec.zones.size());
            if (thr < 0.03) zone = 0;
            else zone = std::max(1, std::min(maxZ, static_cast<int>(std::ceil(thr * maxZ))));
        }
    }

    void updateTrayAndMechanics() {
        trayMotorOn = 0.0;
        if (tray == TrayState::Ejecting) {
            trayT += DT;
            // Stage 0: brake disc down before opening
            if (trayStage == 0) {
                if (rpm() < 180.0 || trayT > 0.75) {
                    trayStage = 1; trayT = 0.0;
                    if (spec.loader != LoaderKind::TopLid) playTraySample(true);
                    else { latchClick = 1.0; clampSnap = 0.85; }
                }
            } else if (trayStage == 1) {
                if (spec.loader == LoaderKind::TopLid) {
                    // Spring-loaded console lid pop ("CLICK-THWACK!")
                    if (trayT > 0.04 && trayT - DT <= 0.04) endThud = 1.0;
                    if (trayT >= 0.25) { tray = TrayState::Open; discIn = false; }
                } else {
                    trayMotorOn = 1.0;
                    if (!trayBuf) {
                        tray = TrayState::Open;
                        discIn = false;
                    }
                }
            }
        } else if (tray == TrayState::Loading) {
            trayT += DT;
            if (trayStage == 0) {
                if (spec.loader == LoaderKind::TopLid) {
                    if (trayT > 0.08 && trayT - DT <= 0.08) { endThud = 0.95; latchClick = 1.0; }
                    if (trayT >= 0.24) { trayStage = 1; trayT = 0.0; clampSnap = 0.9; headTarget = 0.02; }
                } else {
                    trayMotorOn = 1.0;
                    if (!trayBuf) {
                        trayStage = 1; trayT = 0.0;
                        headTarget = 0.02;                 // sled homes to inner TOC track
                    }
                }
            } else if (trayStage == 1) {
                // Laser focus search: "tik ... tik ... tik!"
                if (trayT > 0.12 && trayT - DT <= 0.12) focusPulse(0.95);
                if (trayT > 0.26 && trayT - DT <= 0.26) focusPulse(0.85);
                if (trayT > 0.42 && trayT - DT <= 0.42) focusPulse(0.70);
                if (trayT > 0.56) {
                    tray = TrayState::Closed;
                    headTarget = 0.09;
                    lastDiscCoaster = false;
                    burnProofPause = false;
                    buffer = 100.0;
                }
            }
        }
    }

    void updateSpindle() {
        double wantRpm = 0.0;
        if (tray == TrayState::Closed && discIn) {
            if (autoCav) {
                wantRpm = spec.idleRpm + thr * (spec.maxRpm - spec.idleRpm);
            } else {
                if (zone == 0) wantRpm = spec.idleRpm;
                else {
                    const double zX = spec.zones[static_cast<size_t>(zone - 1)];
                    const double frac = clampd(zX / std::max(1.0, spec.maxX), 0.0, 1.0);
                    wantRpm = spec.idleRpm + frac * (spec.maxRpm - spec.idleRpm);
                }
            }
            if (brake > 0.05) wantRpm *= (1.0 - 0.95 * brake);
            if (coasterPanicT > 0.0) {
                // Unprotected buffer underrun! Slam brakes while sled freaks out before shame-eject
                wantRpm = 0.0;
            } else if (burnProofPause) {
                // BURN-Proof active: step spindle down cleanly while waiting for host RAM buffer to refill
                wantRpm = std::min(wantRpm, std::max(spec.idleRpm * 1.4, spec.maxRpm * 0.42));
            } else if (scratchT > 0.0) {
                // Scratched disc: drive drops speed to retry reading, then surges back up!
                const double phase = std::fmod(scratchT, 1.1);
                wantRpm = phase > 0.45 ? std::min(wantRpm, std::max(spec.idleRpm * 1.4, spec.maxRpm * 0.28))
                                       : std::min(spec.maxRpm * 0.72, wantRpm * 0.85);
            }
        } else if (tray == TrayState::Loading && trayStage == 1 && trayT > 0.30) {
            wantRpm = spec.idleRpm * 1.35; // initial TOC spin-up pulse
        }
        targetRpmNow = wantRpm;

        const double wantW = wantRpm * 2.0 * PI / 60.0;
        const double maxW  = std::max(10.0, spec.maxRpm * 2.0 * PI / 60.0);
        const double err   = wantW - omega;

        // Proportional + feedforward BLDC controller + aerodynamic drag + bearing friction
        const double dragK = (spec.torque * 0.45) / (maxW * maxW);
        const double aeroDrag = dragK * omega * omega;
        const double bearingDrag = 0.004 * spec.torque * clampd(omega / 15.0, 0.0, 1.0);
        const double kp = spec.torque / std::max(10.0, 0.08 * maxW);

        double cmdT = clampd(aeroDrag + bearingDrag + err * kp, -spec.brakeT, spec.torque);
        if (tray == TrayState::Ejecting && trayStage == 0) cmdT = -spec.brakeT * 2.5 * clampd(omega / 25.0, 0.0, 1.0);
        if (tray == TrayState::Open) cmdT = 0.0;
        if (brake > 0.05) cmdT = -brake * spec.brakeT * clampd(omega / 20.0, 0.0, 1.0);

        motorT = cmdT;
        if (!holdRpm) {
            const double netT = cmdT - aeroDrag - bearingDrag;
            omega = std::max(0.0, omega + (netT / spec.inertia) * DT);
        }

        const double rps = omega / (2.0 * PI);
        shaftPh += rps * DT;
        if (shaftPh >= 1.0) shaftPh -= std::floor(shaftPh);

        // Real Burn Buffer & BURN-Proof vs. Unprotected Coaster simulation
        if (tray == TrayState::Closed && discIn) {
            const bool protectedNow = spec.hasBurnProof && antiVib;

            if (coasterPanicT > 0.0) {
                coasterPanicT -= DT;
                buffer = 0.0;
                if (coasterPanicT <= 0.0) {
                    // Shame-eject the ruined disc!
                    toggleEject();
                }
            } else {
                if (underrunDrainT > 0.0) underrunDrainT -= DT;
                const bool highUnprotected = !protectedNow && rpm() > spec.maxRpm * 0.78 && thr > 0.55;
                if (underrunDrainT > 0.0) {
                    buffer = clampd(buffer - 42.0 * DT, 0.0, 100.0);
                } else if (scratchT > 0.0) {
                    buffer = clampd(buffer - 26.0 * DT, 0.0, 100.0);
                } else if (burnProofPause) {
                    // Host RAM refills buffer while laser is safely paused
                    buffer = clampd(buffer + 42.0 * DT, 0.0, 100.0);
                    if (buffer >= 88.0) {
                        burnProofPause = false;
                        // Audible BURN-Proof relink: tiny seek back & focus click!
                        headTarget = clampd(headPos - 0.04, 0.02, 0.96);
                        focusPulse(0.85);
                    }
                } else if (highUnprotected && !muteExtras) {
                    // Unprotected high-speed burn slowly starves host IDE bus (faster on cracked disc!)
                    buffer = clampd(buffer - (spec.cracked ? 14.0 : 8.5) * DT, 0.0, 100.0);
                } else {
                    buffer = clampd(buffer + 24.0 * DT, 0.0, 100.0);
                }

                // Trigger BURN-Proof pause OR catastrophic coaster underrun!
                if (protectedNow && buffer < 12.0 && !burnProofPause) {
                    burnProofPause = true;
                    underrunDrainT = 0.0;
                    ++savedCoasterCount;
                    burnProofEvent = true;
                    focusPulse(0.70);
                } else if (!protectedNow && buffer <= 0.5 && !muteExtras) {
                    // BUFFER UNDERRUN ON UNPROTECTED DRIVE -> COASTER CREATED!
                    buffer = 0.0;
                    underrunDrainT = 0.0;
                    scratchT = 0.0;
                    coasterPanicT = 0.85;
                    lastDiscCoaster = true;
                    ++coasterCount;
                    coasterEvent = true;
                    headTarget = 0.01;          // angry slam back to track 0
                    focusPulse(1.0);
                }
            }
        } else {
            buffer = 100.0;
            burnProofPause = false;
            underrunDrainT = 0.0;
            coasterPanicT = 0.0;
        }
    }

    void updateSledAndLaser() {
        if (coasterPanicT > 0.0) {
            retryTimer -= DT;
            if (retryTimer <= 0.0) {
                // Angry Nero burn-failed error alarm: frantic focus clicks + track-0 slam!
                retryTimer = 0.075;
                focusPulse(1.0);
                headTarget = (headPos > 0.12) ? 0.01 : 0.18;
            }
        } else if (scratchT > 0.0) {
            scratchT -= DT;
            retryTimer -= DT;
            if (retryTimer <= 0.0) {
                // Classic scratched-disc frantic retry pattern: tik-tik-GRZZT!
                retryTimer = 0.09 + 0.14 * rng.uni();
                focusPulse(0.75 + 0.25 * rng.uni());
                headTarget = clampd(headPos + rng.bi() * 0.16, 0.04, 0.96);
            }
        } else if (tray == TrayState::Closed && discIn && !muteExtras) {
            if (seekStorm) {
                // Continuous random access torture test (like Windows 98 setup!)
                idleSeekTimer -= DT;
                if (idleSeekTimer <= 0.0) {
                    idleSeekTimer = 0.055 + 0.095 * rng.uni();
                    headTarget = 0.04 + 0.92 * rng.uni();
                    focusPulse(0.50 + 0.35 * rng.uni());
                }
            } else if (thr > 0.45) {
                // Continuous sequential burn: steadily advances outward toward lead-out
                headTarget += DT * (0.015 + 0.035 * thr);
                if (headTarget > 0.97) headTarget = 0.08;
                // Occasional burn calibration / OPC micro-tick
                if (rng.uni() < DT * (0.6 + 1.5 * spec.dyingLaser)) focusPulse(0.35);
            } else {
                // Idle / light reading: occasional TOC or OS poll click/seek
                idleSeekTimer -= DT;
                if (idleSeekTimer <= 0.0) {
                    idleSeekTimer = (spec.dyingLaser > 0.2 ? 0.35 : 1.6) + 2.2 * rng.uni();
                    if (rng.uni() < 0.45 + 0.4 * spec.dyingLaser) {
                        focusPulse(0.55 + 0.4 * spec.dyingLaser);
                    }
                    if (rng.uni() < 0.35 + 0.3 * spec.dyingLaser) {
                        headTarget = clampd(headPos + rng.bi() * 0.22, 0.04, 0.94);
                    }
                }
            }
        }

        // Move sled toward target
        const double diff = headTarget - headPos;
        if (std::fabs(diff) > 0.0025) {
            const double dir = diff > 0 ? 1.0 : -1.0;
            const double targetV = dir * spec.seekSpeed * clampd(std::fabs(diff) * 14.0, 0.22, 1.0);
            headVel += (targetV - headVel) * DT * 85.0;
            headPos = clampd(headPos + headVel * DT, 0.0, 1.0);
        } else {
            if (std::fabs(headVel) > 0.35) focusPulse(0.42);   // settle tick at end of seek
            headVel *= 0.88;
        }
    }

    // ---- 1. BLDC Spindle Motor & Bearing Whine ------------------------------
    double synthMotor() {
        const double r = rpm();
        if (r < 5.0 && std::fabs(motorT) < 1e-4) return 0.0;
        const double u = clampd(r / 10000.0, 0.0, 1.3);

        // 3-phase commutation tone (poles * rps) + harmonics
        const double p = 2.0 * PI * shaftPh * spec.poles;
        const double torqueBoost = 0.25 + 1.65 * clampd(std::fabs(motorT) / std::max(1e-4, spec.torque), 0.0, 1.2);
        double hum = (std::sin(p) * 0.55 + std::sin(2.0 * p + 0.4) * 0.30 + std::sin(3.0 * p + 1.1) * 0.14)
                     * torqueBoost * (0.18 + 0.85 * std::sqrt(u));

        // Low-RPM magnetic cogging click (distinct motor pulse when spinning up from rest)
        if (r < 1200.0 && r > 12.0) {
            const double cog = std::pow(std::max(0.0, std::cos(p)), 12.0);
            hum += cog * 0.45 * (1.0 - r / 1200.0) * torqueBoost;
        }

        // PWM brushless driver whine (sings softly during strong spin-up / braking!)
        const double pwmFreq = 1650.0 + 1900.0 * u + 450.0 * clampd(std::fabs(motorT) / spec.torque, 0.0, 1.0);
        pwmPh += pwmFreq * DT;
        if (pwmPh >= 1.0) pwmPh -= 1.0;
        const double pwm = std::sin(2.0 * PI * pwmPh) * 0.12 * clampd(std::fabs(motorT) / spec.torque, 0.0, 1.0) * (0.2 + 0.8 * u);

        // Spindle ball-bearing rush modulated at 1x shaft rotation
        const double bearNz = bearingBp.run(bearingLp.lp(rng.bi()));
        const double bearing = bearNz * (0.25 + 1.4 * u) * (1.0 + 0.35 * std::sin(2.0 * PI * shaftPh));

        return (hum + pwm + bearing * 0.55) * spec.motorLevel * clampd(r / 90.0, 0.0, 1.0);
    }

    // ---- 2. Aerodynamic Disc Whoosh / 48x Jet-Engine Roar -------------------
    double synthAero() {
        const double r = rpm();
        if (r < 80.0 || !discIn) return 0.0;

        // Rim speed scales with RPM and disc diameter
        const double u = clampd((r / 10000.0) * spec.discDia, 0.0, 1.4);
        const double aeroAmp = std::pow(u, 2.25) * spec.jetLevel;

        // Dynamic turbulent air cutoff rises dramatically as the disc approaches 48x!
        if ((sampleTick++ & 31u) == 0u) {
            aeroLp.set(clampd(280.0 + 5200.0 * u, 280.0, 8500.0));
            aeroHp.set(clampd(90.0 + 480.0 * u, 90.0, 900.0));
        }
        const double nz = aeroHp.hp(aeroLp.lp(rng.bi()));

        // Bezel-slot turbine formants: give the iconic jet-engine spool-up pitch!
        const double jet = jetFormant[0].run(nz) * (0.7 + 1.4 * u) + jetFormant[1].run(nz) * (0.4 + 1.6 * u * u);

        // Eccentricity / label wobble modulates the whoosh at 1x & 2x shaft rate
        wobDrift += 0.0005 * (rng.bi() - wobDrift);
        const double vibScale = antiVib ? 0.55 : 1.55;
        const double ecc = spec.wobble * vibScale * (spec.cracked ? 1.85 : 1.0);
        const double mod = 1.0 + ecc * (0.48 * std::sin(2.0 * PI * shaftPh) + 0.22 * std::sin(4.0 * PI * shaftPh + 0.8));

        // Faint polycarbonate flutter edge tone at high RPM
        const double flutter = std::sin(2.0 * PI * shaftPh * 3.0 + wobDrift * 6.0) * 0.08 * ecc * u * u;

        return (nz * 1.15 + jet * 1.35 + flutter) * aeroAmp * mod;
    }

    // ---- 3. Sled / Stepper Motor Seeking ("GRZZT! krt-krt-bzt!") ------------
    double synthSled() {
        const double spd = std::fabs(headVel);
        if (spd < 0.03) return 0.0;

        double y = 0.0;
        if (spec.stepper) {
            // Worm-gear stepper: stepped sawtooth/pulse train through mechanical gear resonance
            stepPh += spd * spec.stepRate * DT;
            if (stepPh >= 1.0) stepPh -= std::floor(stepPh);
            const double pulse = (stepPh < 0.22 ? 1.0 : -0.35) + 0.35 * rng.bi();
            const double gritty = stepLp.lp(pulse);
            y = sledBp.run(gritty) * 2.2 + gritty * 0.22;
        } else {
            // Linear voice-coil sled (Blu-ray / high-end): crisp damped whoosh + micro-tick
            y = sledBp.run(rng.bi()) * 1.1 * clampd(spd / spec.seekSpeed, 0.0, 1.0);
        }
        return y * spec.sledLevel * clampd(spd / 0.4, 0.0, 1.0);
    }

    // ---- 4. Laser Focus & Tracking Actuator Clicks ("tik-tik-tik") ----------
    double synthFocus() {
        double y = 0.0;
        if (focusEnv > 1e-4) {
            focusEnv -= focusEnv * DT * 260.0;
            focusRing -= focusRing * DT * 85.0;
            focusPh += spec.focusHz * DT;
            if (focusPh >= 1.0) focusPh -= 1.0;
            // Crisp objective-lens voice-coil click: sharp impulse + resonant ping
            const double click = (std::sin(2.0 * PI * focusPh) * 0.65 + rng.bi() * 0.55) * focusEnv;
            y += focusBp.run(click) * 2.6 + click * 0.18;
        }

        // Subtle continuous micro-tracking chitter while spinning & reading
        if (tray == TrayState::Closed && discIn && rpm() > 120.0 && !muteExtras) {
            if (clickCooldown > 0.0) clickCooldown -= DT;
            const double chitterRate = (scratchT > 0.0 ? 28.0 : (thr > 0.4 ? 9.0 : 3.5)) * (0.4 + spec.clickLevel);
            if (clickCooldown <= 0.0 && rng.uni() < DT * chitterRate) {
                focusPulse(0.16 + 0.28 * rng.uni() * spec.clickLevel);
                clickCooldown = 0.018 + 0.035 * rng.uni();
            }
        }
        return y * spec.clickLevel;
    }

    // ---- 5. Motorized Tray / Slot-Load (authentic CC0 recording) & Top-Lid --
    double synthTray() {
        double y = 0.0;
        if (trayBuf && trayBufLen > 1) {
            const size_t i = static_cast<size_t>(trayBufPos);
            if (i + 1 < trayBufLen) {
                const double frac = trayBufPos - static_cast<double>(i);
                const double s0 = ulawToFloat(trayBuf[i]);
                const double s1 = ulawToFloat(trayBuf[i + 1]);
                y += (s0 + (s1 - s0) * frac) * 1.45;
                trayBufPos += trayBufRate;
            } else {
                trayBuf = nullptr;
            }
        }
        if (latchClick > 1e-4) {
            latchClick -= latchClick * DT * 260.0;
            y += (focusBp.run(rng.bi() * latchClick) * 3.8 + rng.bi() * latchClick * 0.45);
        }
        if (clampSnap > 1e-4) {
            clampSnap -= clampSnap * DT * 140.0;
            y += (clampBp.run((0.7 + 0.9 * rng.bi()) * clampSnap) * 4.2 + deskLp.lp(rng.bi() * clampSnap) * 1.8);
        }
        if (endThud > 1e-4) {
            endThud -= endThud * DT * 95.0;
            y += (deskLp.lp(rng.bi() * endThud) * 5.2 + clampBp.run(rng.bi() * endThud) * 1.6);
        }
        return y;
    }

    // ---- 6. Chassis & Desk Vibration (mirrors Engine::road) -----------------
    double synthDesk() {
        if (muteExtras || !discIn || rpm() < 150.0) { wobbleMeter *= 0.999; return 0.0; }
        const double u = clampd(rpm() / 10000.0, 0.0, 1.3);
        const double vibScale = antiVib ? 0.38 : 1.55;
        const double ecc = spec.wobble * vibScale * (spec.cracked ? 2.2 : 1.0);
        const double fund = std::sin(2.0 * PI * shaftPh) + 0.45 * std::sin(4.0 * PI * shaftPh + 0.5);
        const double drone = fund * ecc * std::pow(u, 1.75) * spec.deskBoom * 1.8;

        // Sheet-metal case rattle if vibration is heavy (especially with anti-vib off or cracked disc!)
        double rattle = 0.0;
        const double excess = ecc * u * u - 0.16;
        if (excess > 0.0) {
            const double buzz = rattleHp.hp(rng.bi()) * (0.4 + 0.6 * std::fabs(fund));
            rattle = buzz * clampd(excess * 3.5, 0.0, 1.5) * spec.deskBoom * 0.65;
        }

        // Update HUD wobble / tracking meter smoothly
        const double targetMeter = (fund * ecc * u * 1.45) + (std::fabs(headVel) > 0.1 ? headVel * 0.25 : 0.0);
        wobbleMeter += (clampd(targetMeter, -1.6, 1.6) - wobbleMeter) * DT * 28.0;
        return drone + rattle;
    }
};

// =============================================================================
//  5. THE OPTICAL DRIVES & FUNNY TIPS
// =============================================================================

static std::vector<DriveSpec> makeDrives() {
    std::vector<DriveSpec> list;
    auto add = [&](const std::string& name, const std::string& blurb, const std::function<void(DriveSpec&)>& f) {
        DriveSpec s; s.name = name; s.blurb = blurb; f(s); list.push_back(s);
    };

    add("48x CD-RW Jet Burner", "5.25\" IDE legend, 10,000 rpm full-afterburner CAV burn", [](DriveSpec& s) {
        s.idleRpm = 520; s.maxRpm = 10000; s.maxX = 48; s.inertia = 0.00019; s.torque = 0.095; s.poles = 12;
        s.stepper = true; s.seekSpeed = 3.8; s.stepRate = 410; s.sledHz = 540; s.sledLevel = 0.95;
        s.clickLevel = 0.90; s.focusHz = 2500; s.jetLevel = 1.30; s.motorLevel = 0.85; s.wobble = 0.30; s.deskBoom = 0.70;
        s.jetHz = {{1180, 3050}}; s.chassis = {{660, 1720, 3650}};
        s.zones = {1, 4, 8, 16, 24, 32, 40, 48};
        s.funnyQuirk = "Tip: Clear the runway before selecting 48x. Your desk is now a taxiway.";
    });

    add("52x Ultra-Speed CD-ROM", "10,800 rpm polycarbonate turbine, zero acoustic damping", [](DriveSpec& s) {
        s.idleRpm = 560; s.maxRpm = 10800; s.maxX = 52; s.inertia = 0.00017; s.torque = 0.11; s.poles = 12;
        s.stepper = true; s.seekSpeed = 4.2; s.stepRate = 480; s.sledHz = 610; s.sledLevel = 1.05;
        s.clickLevel = 0.85; s.focusHz = 2750; s.jetLevel = 1.55; s.motorLevel = 0.95; s.wobble = 0.36; s.deskBoom = 0.85;
        s.jetHz = {{1320, 3400}}; s.chassis = {{740, 1950, 4100}};
        s.zones = {4, 8, 16, 24, 32, 40, 48, 52};
        s.funnyQuirk = "Tip: At 52x the disc rim travels at 245 km/h. Please wear safety goggles.";
    });

    add("1984 1x Audio CD-ROM", "200-500 rpm heavy steel caddy, gentle clicks & warm hum", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.idleRpm = 220; s.maxRpm = 520; s.maxX = 1; s.inertia = 0.00032; s.torque = 0.020; s.brakeT = 0.035; s.poles = 9;
        s.stepper = true; s.seekSpeed = 1.3; s.stepRate = 220; s.sledHz = 340; s.sledLevel = 0.90;
        s.clickLevel = 1.10; s.focusHz = 1850; s.jetLevel = 0.18; s.motorLevel = 1.15; s.wobble = 0.14; s.deskBoom = 0.35;
        s.trayPitch = 210; s.trayTime = 1.6; s.bayLen = 0.21;
        s.jetHz = {{620, 1600}}; s.chassis = {{480, 1250, 2600}};
        s.zones = {1};
        s.funnyQuirk = "Tip: 150 KB/s was plenty in 1984. Go make a sandwich while it reads track 2.";
    });

    add("4x Quad-Speed 1995", "clunky worm-gear stepper, iconic Windows 95 setup seeks", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.idleRpm = 420; s.maxRpm = 2100; s.maxX = 4; s.inertia = 0.00025; s.torque = 0.045; s.poles = 9;
        s.stepper = true; s.seekSpeed = 2.1; s.stepRate = 310; s.sledHz = 410; s.sledLevel = 1.35;
        s.clickLevel = 1.15; s.focusHz = 2100; s.jetLevel = 0.45; s.motorLevel = 0.95; s.wobble = 0.24; s.deskBoom = 0.55;
        s.trayPitch = 260; s.trayTime = 1.4;
        s.jetHz = {{780, 2100}}; s.chassis = {{560, 1450, 3000}};
        s.zones = {1, 2, 4};
        s.funnyQuirk = "Tip: Hold V for authentic Windows 95 CAB-file extraction nostalgia.";
    });

    add("16x DVD-RW Desktop", "9,200 rpm Z-CLV burner, crisp zone shifts & dual-layer clicks", [](DriveSpec& s) {
        s.media = MediaKind::DVD;
        s.idleRpm = 600; s.maxRpm = 9200; s.maxX = 16; s.inertia = 0.00020; s.torque = 0.088; s.poles = 12;
        s.stepper = true; s.seekSpeed = 3.9; s.stepRate = 450; s.sledHz = 590; s.sledLevel = 0.85;
        s.clickLevel = 0.80; s.focusHz = 2650; s.jetLevel = 1.15; s.motorLevel = 0.80; s.wobble = 0.25; s.deskBoom = 0.60;
        s.jetHz = {{1100, 2850}}; s.chassis = {{700, 1800, 3800}};
        s.zones = {2, 4, 6, 8, 12, 16};
        s.funnyQuirk = "Tip: Layer break at 50% — please hold your breath for the next 4.7 GB.";
    });

    add("16x Blu-ray BDXL", "precision linear sled, tight high-pitch servo & smooth turbine", [](DriveSpec& s) {
        s.media = MediaKind::BD;
        s.idleRpm = 700; s.maxRpm = 7600; s.maxX = 16; s.inertia = 0.00018; s.torque = 0.095; s.poles = 18;
        s.stepper = false; s.seekSpeed = 5.4; s.sledHz = 1250; s.sledLevel = 0.55;
        s.clickLevel = 0.65; s.focusHz = 3300; s.jetLevel = 0.95; s.motorLevel = 0.90; s.wobble = 0.16; s.deskBoom = 0.42;
        s.trayPitch = 390; s.trayTime = 1.05;
        s.jetHz = {{1450, 3600}}; s.chassis = {{880, 2200, 4600}};
        s.zones = {2, 4, 6, 8, 10, 12, 16};
        s.funnyQuirk = "Tip: Blue-violet 405 nm laser: technically tiny sci-fi, practically a 100 GB archive.";
    });

    add("Slim Laptop DVD-RW", "paper-thin 9.5 mm chassis, nervous wobble & snappy mini-tray", [](DriveSpec& s) {
        s.media = MediaKind::DVD;
        s.idleRpm = 650; s.maxRpm = 5600; s.maxX = 8; s.inertia = 0.00012; s.torque = 0.060; s.poles = 12;
        s.stepper = true; s.seekSpeed = 3.2; s.stepRate = 520; s.sledHz = 780; s.sledLevel = 0.95;
        s.clickLevel = 1.05; s.focusHz = 3100; s.jetLevel = 0.85; s.motorLevel = 0.95; s.wobble = 0.44; s.deskBoom = 0.55;
        s.bayLen = 0.135; s.trayPitch = 460; s.trayTime = 0.65;
        s.jetHz = {{1550, 3850}}; s.chassis = {{1050, 2650, 5100}};
        s.zones = {1, 2, 4, 6, 8};
        s.funnyQuirk = "Tip: Press the microscopic button on the bezel and catch the disc before it hits your knee.";
    });

    add("Slot-Load SuperDrive", "rubber-roller intake groan, tight aluminum resonance", [](DriveSpec& s) {
        s.loader = LoaderKind::Slot; s.media = MediaKind::DVD;
        s.idleRpm = 600; s.maxRpm = 5400; s.maxX = 8; s.inertia = 0.00013; s.torque = 0.065; s.poles = 12;
        s.stepper = true; s.seekSpeed = 3.4; s.stepRate = 540; s.sledHz = 820; s.sledLevel = 0.90;
        s.clickLevel = 1.00; s.focusHz = 2950; s.jetLevel = 0.80; s.motorLevel = 0.85; s.wobble = 0.22; s.deskBoom = 0.45;
        s.bayLen = 0.13; s.trayPitch = 285; s.trayTime = 1.45;
        s.jetHz = {{1400, 3450}}; s.chassis = {{980, 2400, 4900}};
        s.zones = {1, 2, 4, 8};
        s.funnyQuirk = "Tip: Press E to hear the legendary robotic 'zzzz-chonk-tik-tik' startup salute.";
    });

    add("PlayStation 1 (1995)", "clicking laser lens, gritty worm-gear FMV stutter", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.loader = LoaderKind::TopLid; s.media = MediaKind::CD;
        s.idleRpm = 400; s.maxRpm = 1100; s.maxX = 2; s.inertia = 0.00014; s.torque = 0.042; s.poles = 9;
        s.stepper = true; s.seekSpeed = 2.6; s.stepRate = 340; s.sledHz = 460; s.sledLevel = 1.35;
        s.clickLevel = 1.45; s.focusHz = 2300; s.dyingLaser = 0.25;
        s.jetLevel = 0.30; s.motorLevel = 0.85; s.wobble = 0.26; s.deskBoom = 0.40;
        s.bayLen = 0.14;
        s.jetHz = {{900, 2400}}; s.chassis = {{720, 1850, 3700}};
        s.zones = {1, 2};
        s.funnyQuirk = "Tip: If the intro cutscene skips, flip the console upside down. Certified 1997 engineering.";
    });

    add("Dreamcast GD-ROM", "notorious fax-machine stepper grinder, 12x frantic seeks", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.loader = LoaderKind::TopLid; s.media = MediaKind::GD;
        s.idleRpm = 550; s.maxRpm = 3800; s.maxX = 12; s.inertia = 0.00014; s.torque = 0.072; s.poles = 12;
        s.stepper = true; s.seekSpeed = 4.6; s.stepRate = 510; s.sledHz = 640; s.sledLevel = 1.85;
        s.clickLevel = 1.25; s.focusHz = 2550; s.dyingLaser = 0.15;
        s.jetLevel = 0.72; s.motorLevel = 0.90; s.wobble = 0.30; s.deskBoom = 0.50;
        s.bayLen = 0.14;
        s.jetHz = {{1050, 2700}}; s.chassis = {{780, 2050, 4050}};
        s.zones = {2, 4, 8, 12};
        s.funnyQuirk = "Tip: Dreamcast owners know: if it stops sounding like an angry fax machine, it crashed.";
    });

    add("Xbox 360 12x DVD", "twin-bezel leaf blower, instant 7,500 rpm takeoff", [](DriveSpec& s) {
        s.media = MediaKind::DVD;
        s.idleRpm = 900; s.maxRpm = 7800; s.maxX = 12; s.inertia = 0.00016; s.torque = 0.105; s.poles = 12;
        s.stepper = true; s.seekSpeed = 4.1; s.stepRate = 470; s.sledHz = 600; s.sledLevel = 1.10;
        s.clickLevel = 0.90; s.focusHz = 2700; s.jetLevel = 1.45; s.motorLevel = 1.05; s.wobble = 0.34; s.deskBoom = 0.85;
        s.jetHz = {{1240, 3250}}; s.chassis = {{690, 1850, 3900}};
        s.zones = {2, 4, 8, 12};
        s.funnyQuirk = "Tip: Never tilt the console vertically while spinning unless you want a custom laser-etched ring.";
    });

    add("PS2 (Dying Laser)", "relentless click-of-death focus retries, weak spindle", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.media = MediaKind::DVD;
        s.idleRpm = 450; s.maxRpm = 3400; s.maxX = 4; s.inertia = 0.00020; s.torque = 0.042; s.poles = 9;
        s.stepper = true; s.seekSpeed = 2.4; s.stepRate = 360; s.sledHz = 490; s.sledLevel = 1.20;
        s.clickLevel = 1.75; s.focusHz = 2450; s.dyingLaser = 0.90;
        s.jetLevel = 0.55; s.motorLevel = 0.85; s.wobble = 0.32; s.deskBoom = 0.50;
        s.trayPitch = 250; s.trayTime = 1.35;
        s.jetHz = {{980, 2500}}; s.chassis = {{620, 1650, 3400}};
        s.zones = {1, 2, 4};
        s.funnyQuirk = "Tip: Blue-bottomed CD-ROM? Time to adjust the white potentiometer gear by 1/16th of a turn.";
    });

    add("GameCube Mini-DVD", "80 mm disc, crisp high-pitched flutter & snappy seeks", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.loader = LoaderKind::TopLid; s.media = MediaKind::MiniDVD;
        s.idleRpm = 700; s.maxRpm = 4200; s.maxX = 6; s.discDia = 0.67; s.inertia = 0.00009; s.torque = 0.068; s.poles = 12;
        s.stepper = true; s.seekSpeed = 4.8; s.stepRate = 580; s.sledHz = 890; s.sledLevel = 1.15;
        s.clickLevel = 1.10; s.focusHz = 3250; s.jetLevel = 0.68; s.motorLevel = 0.90; s.wobble = 0.20; s.deskBoom = 0.32;
        s.bayLen = 0.11;
        s.jetHz = {{1680, 4100}}; s.chassis = {{1150, 2850, 5400}};
        s.zones = {2, 4, 6};
        s.funnyQuirk = "Tip: Adorable 80 mm disc! Spins up fast, fits in a pocket, impossible to put in a slot-loader.";
    });

    add("LightScribe Etcher", "slow 1x label-etching hum, rhythmic micro-step tick", [](DriveSpec& s) {
        s.media = MediaKind::DVD;
        s.idleRpm = 320; s.maxRpm = 1800; s.maxX = 4; s.inertia = 0.00022; s.torque = 0.055; s.poles = 12;
        s.stepper = true; s.seekSpeed = 1.6; s.stepRate = 290; s.sledHz = 440; s.sledLevel = 0.85;
        s.clickLevel = 1.35; s.focusHz = 2850; s.dyingLaser = 0.35;
        s.jetLevel = 0.35; s.motorLevel = 1.10; s.wobble = 0.18; s.deskBoom = 0.45;
        s.jetHz = {{820, 2150}}; s.chassis = {{600, 1550, 3200}};
        s.zones = {1, 2, 4};
        s.funnyQuirk = "Tip: LightScribe: wait 25 minutes to laser-etch a sepia-toned potato onto your mixtape.";
    });

    add("USB Slim on IKEA Desk", "hollow particle-board resonator, maximum low-end desk hum", [](DriveSpec& s) {
        s.media = MediaKind::DVD;
        s.idleRpm = 620; s.maxRpm = 6800; s.maxX = 24; s.inertia = 0.00013; s.torque = 0.070; s.poles = 12;
        s.stepper = true; s.seekSpeed = 3.5; s.stepRate = 500; s.sledHz = 740; s.sledLevel = 0.90;
        s.clickLevel = 0.95; s.focusHz = 2950; s.jetLevel = 1.05; s.motorLevel = 0.85; s.wobble = 0.58; s.deskBoom = 1.65;
        s.bayLen = 0.14; s.trayPitch = 430; s.trayTime = 0.70;
        s.jetHz = {{1350, 3300}}; s.chassis = {{420, 1450, 3300}};
        s.zones = {2, 4, 8, 16, 24};
        s.funnyQuirk = "Tip: Placing a lightweight USB burner on a hollow desk creates a free 110 Hz subwoofer.";
    });

    add("Cracked 52x CD-R", "off-center paper label, violent wobble, imminent confetti", [](DriveSpec& s) {
        s.hasBurnProof = false;
        s.idleRpm = 600; s.maxRpm = 11400; s.maxX = 52; s.inertia = 0.00016; s.torque = 0.125; s.poles = 12;
        s.stepper = true; s.seekSpeed = 4.4; s.stepRate = 520; s.sledHz = 680; s.sledLevel = 1.25;
        s.clickLevel = 1.30; s.focusHz = 2900; s.dyingLaser = 0.40;
        s.jetLevel = 1.65; s.motorLevel = 1.15; s.wobble = 0.85; s.deskBoom = 1.75; s.cracked = true;
        s.jetHz = {{1380, 3650}}; s.chassis = {{580, 1680, 3900}};
        s.zones = {4, 16, 32, 48, 52};
        s.funnyQuirk = "Tip: If the disc shatters at 11,400 rpm, that's just hardware-accelerated confetti.";
    });

    return list;
}

static const std::vector<std::string>& funnyTips() {
    static const std::vector<std::string> tips = {
        "Never touch the desk while burning at 48x. In fact, stop breathing.",
        "Your 52x CD-RW doubles as a motorized cup holder. Press E to deploy.",
        "Buffer Underrun Protection: turning coasters into slightly pricier coasters since 2001.",
        "Closing AIM, Winamp, and screensavers adds +4x burn stability. Probably.",
        "Burning audio CDs at 4x for 'warmer sound' is a sacred ritual. Do not question it.",
        "Press Space to seek randomly like Windows 98 looking for a missing DLL.",
        "A paper Sharpie label adds 0.3 g of imbalance and +15 dB of desk levitation.",
        "Blowing on a scratched disc does nothing, yet has a 100% emotional success rate.",
        "Toothpaste on a scratched disc: 50% chance it works, 100% chance it smells minty.",
        "Press B to simulate a tiny fingerprint right at 99% of your 700 MB burn.",
        "Acoustic Management Mode is for cowards. Turn T off and embrace the turbine.",
        "Real ones remember staring at the Nero Burning ROM progress bar in total silence.",
        "If the tray won't open, straighten a paperclip and poke the forbidden pinhole.",
        "CAV vs Manual Zones: one starts polite and screams; the other screams on demand.",
        "Warning: 52x mode may void your desk's structural warranty.",
        "Hold V for a full random-seek stress test (sounds like installing 14,000 clip-art files).",
        "Fun fact: a 48x CD spins faster than a Formula 1 V8 at idle... and sounds almost as angry.",
        "Pro tip: switch mic (C) to 'Next room' to hear what your parents heard at 2 AM in 2003.",
        "Always verify written data. Unless you live dangerously.",
        "A 700 MB CD-R holds 80 minutes of audio, or 172 LimeWire MP3s of questionable origin.",
        "Never buy the 100-pack spindle of unbranded translucent discs. (You bought it anyway.)",
        "Lead-out writing... please wait while the drive contemplates its life choices."
    };
    return tips;
}

static const std::vector<std::string>& coasterDisasters() {
    static const std::vector<std::string> msgs = {
        "COASTER CREATED! Burn failed at 99% because you moved the mouse.",
        "BUFFER UNDERRUN! Enjoy your brand-new shiny coffee mug stand.",
        "Windows 95 3D Pipes screensaver just killed your mixtape. Ejecting coaster.",
        "AIM 'door open' sound starved the IDE bus. Track 14 is now pure regret.",
        "Nero Burning ROM: 'Burn process failed.' Please insert $0.25 for another CD-R.",
        "Disk Defragmenter woke up mid-burn. Your 700 MB disc is now modern art.",
        "Someone walked past the desk. Laser lost the groove. Ejecting in shame!",
        "Congratulations! You now own a 120 mm microwave sparkler.",
        "No BURN-Proof on this drive! Adding another trophy to the spindle of shame.",
        "Winamp skipped a beat and the buffer hit 0%. Close tray (E) for a fresh blank.",
        "Buffer hit 0%! Your Aunt's vacation photos are now a Frisbee.",
        "IDE cable sneezed at 98.7%. Tray ejected to present your new drink coaster!"
    };
    return msgs;
}

// =============================================================================
//  6. MICROPHONES, SPACE AND MASTERING (reused from Firing Order)
// =============================================================================

enum class Mic { Desk = 0, InsideBay = 1, NextRoom = 2 };
static const char* micName(int m) { return m == 0 ? "Desk" : (m == 1 ? "Inside bay" : "Next room"); }

class Studio {
public:
    std::atomic<int> mic{0};
    std::atomic<double> volume{0.8};

    Studio() {
        const double len[4] = {0.0247, 0.0311, 0.0359, 0.0413};
        for (int i = 0; i < 4; ++i) { fdn[i].init(len[i] * RATE); fl[i] = len[i] * RATE; fdLp[i].set(2800, RATE); }
        deskRefl[0].init(400); deskRefl[1].init(400);
        for (int c = 0; c < 2; ++c) {
            dcOut[c].set(28, RATE); boom[c].bandpass(105, 1.0, RATE); wall[c].lowpass(540, 0.65, RATE); bayLp[c].lowpass(1800, 0.6, RATE);
        }
        airLp.lowpass(1600, 0.6, RATE); meLp.lowpass(1500, 0.6, RATE);
        // half-band low-pass that takes the 96 kHz simulation down to 48 kHz
        double sum = 0;
        for (int i = 0; i < TAPS; ++i) {
            double x = i - (TAPS - 1) / 2.0;
            double h = x == 0 ? 0.46 : std::sin(PI * 0.46 * x) / (PI * x);
            h *= 0.42 - 0.5 * std::cos(2 * PI * i / (TAPS - 1)) + 0.08 * std::cos(4 * PI * i / (TAPS - 1));
            fir[i] = h; sum += h;
        }
        for (double& h : fir) h /= sum;
    }

    void render(OpticalDrive& d, float* out, int frames, double fade0 = 1, double fade1 = 1) {
        const int m = mic.load();
        const double vol = volume.load();
        for (int n = 0; n < frames; ++n) {
            for (int k = 0; k < 2; ++k) {
                double a, b, c, mc; d.step(a, b, c, mc);
                hist[0][pos] = a; hist[1][pos] = b; hist[2][pos] = c; hist[3][pos] = mc; hist[4][pos] = d.desk;
                pos = (pos + 1) % TAPS;
            }
            double s[5] = {0, 0, 0, 0, 0};
            for (int i = 0; i < TAPS; ++i) {
                int j = pos + i; if (j >= TAPS) j -= TAPS;
                for (int q = 0; q < 5; ++q) s[q] += fir[i] * hist[q][j];
            }
            double L, R, wet;
            if (m == 0) {                // Desk: balanced bay radiation, air whoosh, mechanics & desk hum
                L = s[0] * 0.90 + 0.65 * s[2] + 0.85 * s[3] + 0.55 * s[4];
                R = s[1] * 0.90 + 0.65 * s[2] + 0.85 * s[3] + 0.55 * s[4];
                wet = 0.13;
            } else if (m == 1) {         // Inside bay: close-mic'd laser clicks, stepper & BLDC whine
                const double x = 1.25 * s[2] + 2.15 * s[3] + 0.25 * s[4];
                L = 0.50 * bayLp[0].run(s[0]) + x;
                R = 0.50 * bayLp[1].run(s[1]) + x;
                wet = 0.07;
            } else {                     // Next room: muffled jet turbine & booming desk vibration
                const double x = 0.95 * airLp.run(s[2]) + 0.70 * meLp.run(s[3]) + 1.15 * s[4];
                L = wall[0].run(s[0]) * 0.85 + 0.04 * s[0] + x;
                R = wall[1].run(s[1]) * 0.85 + 0.04 * s[1] + x;
                L += 0.85 * boom[0].run(L); R += 0.85 * boom[1].run(R);
                wet = 0.06;
            }
            // reflection off the desktop, then a small room FDN
            deskRefl[0].write(L); deskRefl[1].write(R);
            if (m == 0) { L += 0.24 * deskRefl[0].read(119); R += 0.24 * deskRefl[1].read(137); }
            double f[4], sum = 0;
            for (int i = 0; i < 4; ++i) { f[i] = fdLp[i].lp(fdn[i].read(fl[i])) * 0.78; sum += f[i]; }
            for (int i = 0; i < 4; ++i) fdn[i].write((i & 1 ? R : L) * 0.5 + f[i] - 0.5 * sum);
            L += wet * (f[0] + f[2] - f[3]) * 1.3; R += wet * (f[1] + f[3] - f[2]) * 1.3;
            L = dcOut[0].hp(L); R = dcOut[1].hp(R);

            // Auto-leveler: quiet clicks stay audible, 52x jet roar stays punchy without clipping.
            const double pk = 0.5 * (L * L + R * R);
            env += (pk > env ? 0.0010 : 0.00012) * (pk - env);
            const double lvl = std::sqrt(env) + 1e-4;
            const double g = std::pow(lvl / 0.85, -0.50) * 0.24;
            gain += 0.002 * (std::min(g, 1.75) - gain);
            const double fade = fade0 + (fade1 - fade0) * n / frames;
            L *= gain * vol * fade * 1.15; R *= gain * vol * fade * 1.15;
            out[2 * n]     = static_cast<float>(limit(L));
            out[2 * n + 1] = static_cast<float>(limit(R));
        }
    }

private:
    static constexpr int TAPS = 47;
    double fir[TAPS]{}, hist[5][TAPS]{};
    int pos = 0;
    Delay fdn[4], deskRefl[2];
    double fl[4]{};
    OnePole fdLp[4], dcOut[2];
    Biquad boom[2], wall[2], bayLp[2], airLp, meLp;
    double env = 0.0, gain = 0.3;
    static double limit(double x) {
        const double a = std::fabs(x);
        if (a <= 0.6) return x;
        const double y = 0.6 + 0.38 * std::tanh((a - 0.6) / 0.38);
        return x < 0 ? -y : y;
    }
};

// =============================================================================
//  7. AUTO-DEMO: loads a disc, seeks, burns at full 48x jet speed, hits a scratch
// =============================================================================

class AutoDriver {
public:
    void reset() { tp = 0; phase = 0; }
    void drive(OpticalDrive& d, double dt) {
        const Telemetry tm = d.telemetry();
        tp += dt;
        double gas = 0, brk = 0;
        bool storm = false;
        auto next = [&] { ++phase; tp = 0; };
        d.setAutoCav(true);
        switch (phase) {
            case 0: // wait for tray load & TOC focus clicks, settle at idle
                if (tm.tray == TrayState::Open) d.toggleEject();
                if (tp > 3.2) next();
                break;
            case 1: // burst of random seeks (installing software!)
                gas = 0.25; storm = true;
                if (tp > 2.6) next();
                break;
            case 2: // ramp up smoothly to mid burn speed
                gas = 0.25 + 0.45 * smooth01(tp / 2.2);
                if (tp > 3.5) next();
                break;
            case 3: // FULL JET ENGINE 48x/52x BURN!
                gas = 1.0;
                if (tp > 5.0) { d.triggerScratch(); next(); }
                break;
            case 4: // scratched sector retry clicks & spin-down/up recovery
                gas = 0.85;
                if (tp > 3.2) next();
                break;
            case 5: // final lead-out sprint
                gas = 1.0;
                if (tp > 2.4) next();
                break;
            case 6: // active electromagnetic brake to idle
                gas = 0.0; brk = 0.9;
                if (tp > 2.0) { d.toggleEject(); next(); }
                break;
            case 7: // triumphant eject pause, then reload
                if (tp > 2.8) { d.toggleEject(); phase = 0; tp = 0; }
                break;
            default:
                phase = 0; tp = 0; break;
        }
        d.setThrottle(gas);
        d.setBrake(brk);
        d.setSeekStorm(storm);
    }
private:
    double tp = 0; int phase = 0;
};

// =============================================================================
//  8. WAV FILES (reused from Firing Order)
// =============================================================================

class WavWriter {
public:
    bool open(const std::string& path) {
        f = std::fopen(path.c_str(), "wb");
        if (!f) return false;
        n = 0; header(); return true;
    }
    void write(const float* x, size_t samples) {
        if (!f) return;
        std::vector<unsigned char> b(samples * 2);
        for (size_t i = 0; i < samples; ++i) {
            int v = static_cast<int>(std::lround(clampd(x[i], -1, 1) * 32767));
            b[2 * i] = static_cast<unsigned char>(v & 255); b[2 * i + 1] = static_cast<unsigned char>((v >> 8) & 255);
        }
        std::fwrite(b.data(), 1, b.size(), f); n += static_cast<uint32_t>(b.size());
    }
    void close() { if (f) { std::fseek(f, 0, SEEK_SET); header(); std::fclose(f); f = nullptr; } }
    bool active() const { return f != nullptr; }
    ~WavWriter() { close(); }
private:
    FILE* f = nullptr; uint32_t n = 0;
    void u32(uint32_t v) { unsigned char b[4] = {(unsigned char)v, (unsigned char)(v >> 8), (unsigned char)(v >> 16), (unsigned char)(v >> 24)}; std::fwrite(b, 1, 4, f); }
    void u16(uint16_t v) { unsigned char b[2] = {(unsigned char)v, (unsigned char)(v >> 8)}; std::fwrite(b, 1, 2, f); }
    void header() {
        std::fwrite("RIFF", 1, 4, f); u32(36 + n); std::fwrite("WAVEfmt ", 1, 8, f);
        u32(16); u16(1); u16(2); u32(RATE); u32(RATE * 4); u16(4); u16(16);
        std::fwrite("data", 1, 4, f); u32(n);
    }
};

static bool renderFile(const DriveSpec& spec, const std::string& path, double seconds, int mic = 0, bool log = false) {
    OpticalDrive d(spec); Studio st; AutoDriver autoDemo; WavWriter w;
    st.mic = mic; st.volume = 0.9;
    if (!w.open(path)) { std::fprintf(stderr, "Cannot write %s\n", path.c_str()); return false; }
    d.start();
    const int block = 256; std::vector<float> buf(block * 2);
    const long total = static_cast<long>(seconds * RATE); double peakRpm = 0, peakX = 0;
    for (long i = 0, k = 0; i < total; i += block, ++k) {
        autoDemo.drive(d, block / static_cast<double>(RATE));
        const double left = static_cast<double>(total - i) / RATE;
        st.render(d, buf.data(), block, clampd(left / 0.6, 0, 1), clampd((left - block / (double)RATE) / 0.6, 0, 1));
        w.write(buf.data(), buf.size());
        const Telemetry t = d.telemetry();
        peakRpm = std::max(peakRpm, t.rpm); peakX = std::max(peakX, t.speedX);
        if (log && k % 19 == 0)
            std::printf("%6.2f rpm %6.0f  %4.1fx  track %4.2f  buf %3.0f%%  %s\n",
                        static_cast<double>(i) / RATE, t.rpm, t.speedX, t.track, t.bufferPct,
                        t.scratch ? "SCRATCH" : (t.jetMode ? "JET" : "ok"));
    }
    w.close();
    std::printf("%-22s -> %s   (peak %.0f rpm, %.1fx)\n", spec.name.c_str(), path.c_str(), peakRpm, peakX);
    return true;
}

// =============================================================================
//  9. LIVE AUDIO OUTPUT: talks straight to the operating system (reused verbatim)
// =============================================================================

using FillFn = std::function<void(float* stereo, int frames)>;
constexpr int BLOCK = 512;

static void toPcm(const float* in, int16_t* out, int n) {
    for (int i = 0; i < n; ++i) out[i] = static_cast<int16_t>(std::lround(clampd(in[i], -1, 1) * 32767));
}

#if defined(_WIN32)
class AudioOut {
public:
    bool start(FillFn fn, std::string& err) {
        fill = std::move(fn);
        WAVEFORMATEX wf{}; wf.wFormatTag = WAVE_FORMAT_PCM; wf.nChannels = 2; wf.nSamplesPerSec = RATE;
        wf.wBitsPerSample = 16; wf.nBlockAlign = 4; wf.nAvgBytesPerSec = RATE * 4;
        ev = CreateEvent(nullptr, FALSE, FALSE, nullptr);
        if (waveOutOpen(&dev, WAVE_MAPPER, &wf, reinterpret_cast<DWORD_PTR>(ev), 0, CALLBACK_EVENT) != MMSYSERR_NOERROR) {
            err = "no Windows audio output device could be opened"; return false;
        }
        run = true;
        th = std::thread([this] {
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL); flushDenormals();
            std::vector<float> f(BLOCK * 2);
            for (int i = 0; i < NB; ++i) {
                hdr[i] = WAVEHDR{}; hdr[i].lpData = reinterpret_cast<LPSTR>(pcm[i]); hdr[i].dwBufferLength = BLOCK * 4;
                waveOutPrepareHeader(dev, &hdr[i], sizeof(WAVEHDR)); hdr[i].dwFlags |= WHDR_DONE;
            }
            while (run) {
                bool any = false;
                for (auto& h : hdr) if (h.dwFlags & WHDR_DONE) {
                    fill(f.data(), BLOCK); toPcm(f.data(), reinterpret_cast<int16_t*>(h.lpData), BLOCK * 2);
                    h.dwFlags &= ~static_cast<DWORD>(WHDR_DONE); waveOutWrite(dev, &h, sizeof(WAVEHDR)); any = true;
                }
                if (!any) WaitForSingleObject(ev, 50);
            }
        });
        return true;
    }
    void stop() {
        if (!run) return;
        run = false; SetEvent(ev); th.join();
        waveOutReset(dev); for (auto& h : hdr) waveOutUnprepareHeader(dev, &h, sizeof(WAVEHDR));
        waveOutClose(dev); CloseHandle(ev);
    }
    ~AudioOut() { stop(); }
private:
    static constexpr int NB = 5;
    HWAVEOUT dev = nullptr; HANDLE ev = nullptr; WAVEHDR hdr[NB]{}; int16_t pcm[NB][BLOCK * 2]{};
    std::thread th; std::atomic<bool> run{false}; FillFn fill;
};

#elif defined(__APPLE__)
class AudioOut {
public:
    bool start(FillFn fn, std::string& err) {
        fill = std::move(fn);
        AudioStreamBasicDescription d{}; d.mSampleRate = RATE; d.mFormatID = kAudioFormatLinearPCM;
        d.mFormatFlags = kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked;
        d.mBytesPerPacket = d.mBytesPerFrame = 4; d.mFramesPerPacket = 1; d.mChannelsPerFrame = 2; d.mBitsPerChannel = 16;
        if (AudioQueueNewOutput(&d, cb, this, nullptr, nullptr, 0, &q) != noErr) { err = "no macOS audio output could be opened"; return false; }
        run = true;
        for (int i = 0; i < 4; ++i) { AudioQueueBufferRef b; AudioQueueAllocateBuffer(q, BLOCK * 4, &b); cb(this, q, b); }
        AudioQueueStart(q, nullptr); return true;
    }
    void stop() { if (run) { run = false; AudioQueueStop(q, true); AudioQueueDispose(q, true); } }
    ~AudioOut() { stop(); }
private:
    static void cb(void* u, AudioQueueRef q, AudioQueueBufferRef b) {
        auto* self = static_cast<AudioOut*>(u); if (!self->run) return;
        flushDenormals(); float f[BLOCK * 2]; self->fill(f, BLOCK);
        toPcm(f, static_cast<int16_t*>(b->mAudioData), BLOCK * 2);
        b->mAudioDataByteSize = BLOCK * 4; AudioQueueEnqueueBuffer(q, b, 0, nullptr);
    }
    AudioQueueRef q = nullptr; std::atomic<bool> run{false}; FillFn fill;
};

#else   // Linux: ALSA, loaded at run time so no -dev package is needed (works with PipeWire / PulseAudio too)
static void alsaSilent(const char*, int, const char*, int, const char*, ...) {}

class AudioOut {
public:
    bool start(FillFn fn, std::string& err) {
        fill = std::move(fn);
        lib = dlopen("libasound.so.2", RTLD_NOW);
        if (!lib) { err = "libasound.so.2 (ALSA) is not installed"; return false; }
        auto open = reinterpret_cast<int (*)(void**, const char*, int, int)>(dlsym(lib, "snd_pcm_open"));
        auto params = reinterpret_cast<int (*)(void*, int, int, unsigned, unsigned, int, unsigned)>(dlsym(lib, "snd_pcm_set_params"));
        writei = reinterpret_cast<long (*)(void*, const void*, unsigned long)>(dlsym(lib, "snd_pcm_writei"));
        recover = reinterpret_cast<int (*)(void*, int, int)>(dlsym(lib, "snd_pcm_recover"));
        closeFn = reinterpret_cast<int (*)(void*)>(dlsym(lib, "snd_pcm_close"));
        auto quiet = reinterpret_cast<int (*)(void*)>(dlsym(lib, "snd_lib_error_set_handler"));
        if (quiet) quiet(reinterpret_cast<void*>(&alsaSilent));
        if (!open || !params || !writei || !recover || !closeFn || open(&pcm, "default", 0, 0) < 0) { err = "no ALSA output device could be opened"; return false; }
        if (params(pcm, 2 /*S16_LE*/, 3 /*interleaved*/, 2, RATE, 1, 45000) < 0) { closeFn(pcm); err = "the audio device refused 48 kHz stereo"; return false; }
        run = true;
        th = std::thread([this] {
            flushDenormals();
            std::vector<float> f(BLOCK * 2); std::vector<int16_t> s(BLOCK * 2);
            while (run) {
                fill(f.data(), BLOCK); toPcm(f.data(), s.data(), BLOCK * 2);
                int done = 0;
                while (done < BLOCK && run) {
                    long r = writei(pcm, s.data() + done * 2, static_cast<unsigned long>(BLOCK - done));
                    if (r < 0) { if (recover(pcm, static_cast<int>(r), 1) < 0) { std::this_thread::sleep_for(std::chrono::milliseconds(20)); break; } }
                    else done += static_cast<int>(r);
                }
            }
        });
        return true;
    }
    void stop() { if (run) { run = false; th.join(); closeFn(pcm); } }
    ~AudioOut() { stop(); }
private:
    void *lib = nullptr, *pcm = nullptr;
    long (*writei)(void*, const void*, unsigned long) = nullptr;
    int (*recover)(void*, int, int) = nullptr; int (*closeFn)(void*) = nullptr;
    std::thread th; std::atomic<bool> run{false}; FillFn fill;
};
#endif

// =============================================================================
//  10. KEYBOARD AND SCREEN (reused verbatim from Firing Order)
// =============================================================================

static void screenWrite(const std::string& s) {
#if defined(_WIN32)
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), &w[0], n);
    DWORD done = 0;
    WriteConsoleW(GetStdHandle(STD_OUTPUT_HANDLE), w.data(), static_cast<DWORD>(n), &done, nullptr);
#else
    std::fwrite(s.data(), 1, s.size(), stdout); std::fflush(stdout);
#endif
}

enum Key { KNone = 0, KUp = 1000, KDown, KLeft, KRight };

#if defined(_WIN32)
  #define KEYS_ON  ""
  #define KEYS_OFF ""
#else
  #define KEYS_ON  "\x1b[>11u\x1b[?1004h"
  #define KEYS_OFF "\x1b[?1004l\x1b[<u"
#endif

class Console {
public:
    bool gas = false, braking = false, seekHold = false;
    bool realKeys = false;
    double gasLevel() const { return gas ? (realKeys || repeating ? 1.0 : 0.35) : 0.0; }

#if defined(_WIN32)
    Console() {
        hin = GetStdHandle(STD_INPUT_HANDLE); hout = GetStdHandle(STD_OUTPUT_HANDLE);
        GetConsoleMode(hin, &oldIn); GetConsoleMode(hout, &oldOut); oldCp = GetConsoleOutputCP();
        SetConsoleMode(hin, ENABLE_EXTENDED_FLAGS | ENABLE_WINDOW_INPUT);
        SetConsoleMode(hout, oldOut | 0x0001 | 0x0004); SetConsoleOutputCP(65001);
        enter(); realKeys = true;
    }
    ~Console() { leave(); SetConsoleMode(hin, oldIn); SetConsoleMode(hout, oldOut); SetConsoleOutputCP(oldCp); }
    std::vector<int> poll() {
        std::vector<int> keys; DWORD n = 0;
        while (GetNumberOfConsoleInputEvents(hin, &n) && n > 0) {
            INPUT_RECORD r; DWORD got = 0; if (!ReadConsoleInputW(hin, &r, 1, &got) || !got) break;
            if (r.EventType == FOCUS_EVENT && !r.Event.FocusEvent.bSetFocus) gas = braking = seekHold = false;
            if (r.EventType != KEY_EVENT) continue;
            const auto& k = r.Event.KeyEvent; const bool down = k.bKeyDown != 0; const WORD vk = k.wVirtualKeyCode;
            int code = 0;
            if (vk == VK_UP) code = KUp; else if (vk == VK_DOWN) code = KDown; else if (vk == VK_LEFT) code = KLeft; else if (vk == VK_RIGHT) code = KRight;
            else if (k.uChar.UnicodeChar) code = k.uChar.UnicodeChar;
            if (vk == 'W' || vk == VK_UP) { gas = down; if (down) keys.push_back('w'); continue; }
            if (vk == 'S' || vk == VK_DOWN) { braking = down; if (down) keys.push_back('s'); continue; }
            if (vk == 'V') { seekHold = down; continue; }
            if (down && held(vk)) continue;
            if (vk < 256) isDown[vk] = down;
            if (down && code) keys.push_back(code);
        }
        return keys;
    }
private:
    bool repeating = false, isDown[256]{};
    bool held(WORD vk) const { return vk < 256 && isDown[vk] && vk != VK_OEM_PLUS && vk != VK_OEM_MINUS && vk != VK_ADD && vk != VK_SUBTRACT; }
    HANDLE hin, hout; DWORD oldIn = 0, oldOut = 0; UINT oldCp = 0;
#else
    Console() {
        tcgetattr(0, &old); termios t = old; t.c_lflag &= ~static_cast<tcflag_t>(ICANON | ECHO); t.c_cc[VMIN] = 0; t.c_cc[VTIME] = 0;
        tcsetattr(0, TCSANOW, &t); enter();
    }
    ~Console() { leave(); tcsetattr(0, TCSANOW, &old); }
    std::vector<int> poll() {
        std::vector<int> keys; char b[256]; ssize_t n;
        while ((n = read(0, b, sizeof b)) > 0) in.append(b, static_cast<size_t>(n));
        const auto now = Clock::now();
        size_t i = 0;
        while (i < in.size()) {
            const unsigned char c = static_cast<unsigned char>(in[i]);
            if (c != 27) { press(c, 1, now, keys); ++i; continue; }
            if (i + 1 >= in.size()) { ++i; continue; }
            if (in[i + 1] != '[' && in[i + 1] != 'O') { i += 2; continue; }
            size_t e = i + 2;
            while (e < in.size() && !(in[e] >= '@' && in[e] <= '~')) ++e;
            if (e >= in.size()) break;
            sequence(in.substr(i + 2, e - i - 2), in[e], now, keys);
            i = e + 1;
        }
        in.erase(0, i);
        if (!realKeys) {
            if (now > gasUntil) gas = repeating = false;
            if (now > brakeUntil) braking = false;
            if (now > seekUntil) seekHold = false;
        }
        return keys;
    }
private:
    using Clock = std::chrono::steady_clock;
    Clock::time_point gasUntil{}, brakeUntil{}, seekUntil{};
    std::string in; bool repeating = false;

    void sequence(const std::string& p, char end, Clock::time_point now, std::vector<int>& keys) {
        if (end == 'O' && p.empty()) { gas = braking = seekHold = false; return; }
        int code = 0, mods = 1, event = 1;
        std::sscanf(p.c_str(), "%d", &code);
        const size_t semi = p.find(';');
        if (semi != std::string::npos) std::sscanf(p.c_str() + semi + 1, "%d:%d", &mods, &event);
        if (end == 'u') { realKeys = true; if (((mods - 1) & 4) && code == 'c') code = 3; }
        else if (end >= 'A' && end <= 'D') { const int k[4] = {KUp, KDown, KRight, KLeft}; code = k[end - 'A']; }
        else return;
        press(code, event, now, keys);
    }
    void press(int k, int event, Clock::time_point now, std::vector<int>& keys) {
        if (k >= 'A' && k <= 'Z') k += 32;
        if (k == KUp) k = 'w';
        if (k == KDown) k = 's';
        auto holdKey = [&](bool& on, Clock::time_point& until) {
            if (realKeys) { on = event != 3; return; }
            if (on && k == 'w') repeating = true;
            until = now + std::chrono::milliseconds(on ? 140 : 560); on = true;
        };
        if (k == 'w') holdKey(gas, gasUntil);
        else if (k == 's') holdKey(braking, brakeUntil);
        else if (k == 'v') { holdKey(seekHold, seekUntil); return; }
        else if (event == 2 && k != '+' && k != '=' && k != '-') return;
        if (event != 3) keys.push_back(k);
    }
    termios old{};
#endif
    static void enter() { screenWrite("\x1b[?1049h\x1b[?25l\x1b[2J" KEYS_ON); }
    static void leave() { screenWrite(KEYS_OFF "\x1b[0m\x1b[?25h\x1b[?1049l"); }
};

static std::string bar(double x, int width, double redFrom = 2) {
    static const char* part[8] = {" ", "\u258F", "\u258E", "\u258D", "\u258C", "\u258B", "\u258A", "\u2589"};
    x = clampd(x, 0, 1);
    std::string s; const double cells = x * width; const int full = static_cast<int>(cells);
    for (int i = 0; i < width; ++i) {
        const double u = (i + 0.5) / width;
        s += u > redFrom ? "\x1b[38;5;196m" : (u > redFrom - 0.18 ? "\x1b[38;5;214m" : "\x1b[38;5;78m");
        if (i < full) s += "\u2588";
        else if (i == full) { s += "\x1b[48;5;236m"; s += part[static_cast<int>((cells - full) * 8)]; s += "\x1b[49m"; }
        else s += "\x1b[48;5;236m \x1b[49m";
    }
    return s + "\x1b[0m";
}

// Reused from gMeter: shows instantaneous disc wobble & laser tracking offset (-1.6..+1.6).
static std::string wobbleMeterBar(double g, int width) {
    const int mid = width / 2, n = static_cast<int>(std::lround(clampd(g / 1.6, -1, 1) * mid));
    std::string s;
    for (int i = 0; i < width; ++i) {
        s += i >= mid && i < mid + n ? "\x1b[48;5;78m" : (i < mid && i >= mid + n ? "\x1b[48;5;214m" : "\x1b[48;5;236m");
        s += i == mid ? "\u258F" : " ";
    }
    return s + "\x1b[0m";
}

static const char* trayLabel(TrayState s, LoaderKind lk) {
    if (s == TrayState::Open)     return lk == LoaderKind::Slot ? "disc ejected (E to insert)" : "tray open (E to close)";
    if (s == TrayState::Ejecting) return lk == LoaderKind::Slot ? "ejecting disc..." : "opening tray...";
    if (s == TrayState::Loading)  return lk == LoaderKind::Slot ? "ingesting disc & reading TOC..." : "closing tray & focusing laser...";
    return "disc loaded";
}

// =============================================================================
//  11. THE INTERACTIVE PROGRAM
// =============================================================================

static std::atomic<bool> g_quit{false};

static int runInteractive() {
    const std::vector<DriveSpec> specs = makeDrives();
    const std::vector<std::string>& tips = funnyTips();
    const std::vector<std::string>& disasters = coasterDisasters();
    Studio studio;

    std::mutex mx;
    std::unique_ptr<OpticalDrive> incoming, outgoing;
    int cmdShift = 0; bool cmdEject = false, cmdAuto = false, cmdBlip = false, cmdScratch = false, cmdUnderrun = false;
    bool evCoaster = false, evBurnProof = false;
    Telemetry shown; std::vector<float> recorded; bool recording = false;
    std::atomic<double> thrCmd{0}, brakeCmd{0}, cpu{0};
    std::atomic<bool> seekCmd{false}, autoOn{false}, autoCav{true}, antiVib{true};

    int current = 0;
    auto running = std::make_unique<OpticalDrive>(specs[0]);
    running->start();
    AutoDriver driver;
    double level = 0;

    FillFn fill = [&](float* out, int frames) {
        const auto t0 = std::chrono::steady_clock::now();
        std::unique_ptr<OpticalDrive> next;
        {
            std::lock_guard<std::mutex> l(mx);
            if (incoming && !outgoing) next = std::move(incoming);
            if (cmdShift)    { running->shiftZone(cmdShift); cmdShift = 0; }
            if (cmdEject)    { running->toggleEject(); cmdEject = false; }
            if (cmdBlip)     { running->triggerSeekBlip(); cmdBlip = false; }
            if (cmdScratch)  { running->triggerScratch(); cmdScratch = false; }
            if (cmdUnderrun) { running->triggerUnderrun(); cmdUnderrun = false; }
            if (cmdAuto)     { cmdAuto = false; driver.reset(); }
        }
        if (autoOn) driver.drive(*running, frames / static_cast<double>(RATE));
        else {
            running->setThrottle(thrCmd);
            running->setBrake(brakeCmd);
            running->setSeekStorm(seekCmd);
            running->setAutoCav(autoCav);
        }
        running->setAntiVib(antiVib);

        if (next) {
            studio.render(*running, out, frames, 1, 0);
            driver.reset();
            std::swap(running, next);
            std::lock_guard<std::mutex> l(mx);
            outgoing = std::move(next);
            level = 0;
        } else {
            const double to = std::min(1.0, level + 0.12);
            studio.render(*running, out, frames, level, to); level = to;
        }
        const double used = std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count();
        cpu = cpu * 0.95 + 0.05 * used / (frames / static_cast<double>(RATE));
        std::lock_guard<std::mutex> l(mx);
        shown = running->telemetry();
        if (running->takeCoasterEvent()) evCoaster = true;
        if (running->takeBurnProofEvent()) evBurnProof = true;
        if (recording) recorded.insert(recorded.end(), out, out + frames * 2);
    };

    AudioOut audio; std::string err;
    if (!audio.start(fill, err)) {
        std::fprintf(stderr, "Live sound is not available: %s.\n"
                             "You can still write sound files, for example:\n"
                             "    firing-order --render 1 burn_48x.wav 30\n", err.c_str());
        return 1;
    }

    Console con; WavWriter wav; std::string note; int recCount = 0;
    double latched = 0; unsigned frame = 0;
    auto last = std::chrono::steady_clock::now(), start = last;
    double noteUntil = 0, nextTipAt = 10.0;
    size_t tipIdx = 0, disasterIdx = 0;
    std::string activeTip = specs[0].funnyQuirk;

    while (!g_quit) {
        const auto now = std::chrono::steady_clock::now();
        const double dt = std::chrono::duration<double>(now - last).count(), T = std::chrono::duration<double>(now - start).count();
        (void)dt;
        last = now;
        auto say = [&](const std::string& s) { note = s; noteUntil = T + 4.5; };

        if (T >= nextTipAt) {
            tipIdx = (tipIdx + 1) % tips.size();
            activeTip = "Tip: " + tips[tipIdx];
            nextTipAt = T + 11.0;
        }

        int want = current;
        for (int k : con.poll()) {
            if (k >= 'A' && k <= 'Z') k += 32;
            if (k == 'q' || k == 3) g_quit = true;
            else if (k == 'w' || k == 's') { if (autoOn) { autoOn = false; say("Auto-demo off, you control the spindle"); } latched = 0; }
            else if (k >= '0' && k <= '9') { latched = k == '0' ? 0 : (k - '0') / 9.0; autoOn = false; autoCav = true; }
            else if (k == ' ') { std::lock_guard<std::mutex> l(mx); cmdBlip = true; autoOn = false; }
            else if (k == 'b') {
                std::lock_guard<std::mutex> l(mx); cmdScratch = true;
                say("Bad sector! Retrying track... (grab the toothpaste)");
            }
            else if (k == 'u') {
                std::lock_guard<std::mutex> l(mx); cmdUnderrun = true;
                say(specs[current].hasBurnProof && antiVib
                    ? "Host I/O stalled! Buffer draining... (BURN-Proof standing by)"
                    : "Host I/O stalled! NO BURN-Proof — brace for a coaster!");
            }
            else if (k == KRight || k == 'n') want = (current + 1) % static_cast<int>(specs.size());
            else if (k == KLeft || k == 'p')  want = (current + static_cast<int>(specs.size()) - 1) % static_cast<int>(specs.size());
            else if (k == 'x') { autoCav = false; std::lock_guard<std::mutex> l(mx); cmdShift = 1; }
            else if (k == 'z') { autoCav = false; std::lock_guard<std::mutex> l(mx); cmdShift = -1; }
            else if (k == 'e') {
                std::lock_guard<std::mutex> l(mx); cmdEject = true;
                say("Cup holder toggled!");
            }
            else if (k == 'a') { autoOn = !autoOn; std::lock_guard<std::mutex> l(mx); cmdAuto = true; say(autoOn ? "Auto-demo: full 48x burn cycle engaged" : "Auto-demo stopped"); }
            else if (k == 'g') { autoCav = !autoCav; say(autoCav ? "CAV throttle mode: hold W or 0-9 to spin up" : "Manual Z-CLV zones: X steps up, Z steps down"); }
            else if (k == 't') { antiVib = !antiVib; say(antiVib ? "Anti-vibration & Burn-Proof ON" : "Anti-vibration OFF: desk resonance & coasters unlocked!"); }
            else if (k == 'h') { tipIdx = (tipIdx + 1) % tips.size(); activeTip = "Tip: " + tips[tipIdx]; nextTipAt = T + 11.0; }
            else if (k == 'c') studio.mic = (studio.mic + 1) % 3;
            else if (k == '+' || k == '=') studio.volume = std::min(1.5, studio.volume + 0.1);
            else if (k == '-') studio.volume = std::max(0.0, studio.volume - 0.1);
            else if (k == 'r') {
                if (!wav.active()) {
                    std::string name;
                    do { name = "drive_recording_" + std::to_string(++recCount) + ".wav"; FILE* f = std::fopen(name.c_str(), "rb"); if (!f) break; std::fclose(f); } while (true);
                    if (wav.open(name)) { std::lock_guard<std::mutex> l(mx); recorded.clear(); recording = true; say("Recording to " + name); }
                    else say("Could not create a file in this folder");
                } else {
                    std::vector<float> rest; { std::lock_guard<std::mutex> l(mx); recording = false; rest.swap(recorded); }
                    wav.write(rest.data(), rest.size()); wav.close(); say("Recording saved: drive_recording_" + std::to_string(recCount) + ".wav");
                }
            }
        }
        if (want != current) {
            current = want; latched = 0;
            activeTip = specs[current].funnyQuirk;
            nextTipAt = T + 12.0;
            auto d = std::make_unique<OpticalDrive>(specs[current]); d->start();
            std::lock_guard<std::mutex> l(mx); incoming = std::move(d);
        }
        thrCmd = std::max(con.gasLevel(), latched);
        brakeCmd = con.braking ? 0.90 : 0.0;
        seekCmd = con.seekHold;

        Telemetry t; std::vector<float> rec; std::unique_ptr<OpticalDrive> dead; bool isRec, gotCoaster, gotSaved;
        {
            std::lock_guard<std::mutex> l(mx);
            t = shown; rec.swap(recorded); dead = std::move(outgoing); isRec = recording;
            gotCoaster = evCoaster; evCoaster = false;
            gotSaved = evBurnProof; evBurnProof = false;
        }
        dead.reset();
        if (gotCoaster) {
            const std::string& msg = disasters[disasterIdx % disasters.size()];
            ++disasterIdx;
            note = "COASTER #" + std::to_string(t.coasters) + ": " + msg;
            noteUntil = T + 7.5;
            activeTip = "Tip: " + msg;
            nextTipAt = T + 12.0;
        } else if (gotSaved) {
            say("BURN-Proof paused laser & saved your disc! (#" + std::to_string(t.savedCoasters) + " saved — waiting to relink)");
        }
        if (wav.active() && !rec.empty()) wav.write(rec.data(), rec.size());

        std::this_thread::sleep_for(std::chrono::milliseconds(8));
        if (++frame % 4) continue;

        // ---- draw ------------------------------------------------------------
        const DriveSpec& s = specs[current];
        std::string o = "\x1b[H"; char line[360];
        auto put = [&](const std::string& x) { o += x + "\x1b[K\r\n"; };
        put("\x1b[1m  OPTICAL ORDER\x1b[0m\x1b[38;5;245m   simulated live at 96 kHz, no samples\x1b[0m");
        const int rows = (static_cast<int>(specs.size()) + 1) / 2;
        for (int r = 0; r < rows; ++r) {
            std::string x = "  ";
            for (int c = 0; c < 2; ++c) {
                const int i = r + c * rows; if (i >= static_cast<int>(specs.size())) continue;
                std::snprintf(line, sizeof line, i == current ? "\x1b[48;5;25;97m %2d  %-28s\x1b[0m   " : "\x1b[38;5;250m %2d  %-28s\x1b[0m   ", i + 1, specs[i].name.c_str());
                x += line;
            }
            put(x);
        }
        put("");
        put("  \x1b[38;5;245m" + s.blurb + "\x1b[0m");
        const double scale = std::max(600.0, s.maxRpm * 1.06);
        std::snprintf(line, sizeof line, "  \x1b[1m%6.0f\x1b[0m rpm  ", t.rpm);
        put(line + bar(t.rpm / scale, 54, 0.78) +
            (t.coasterRuined ? " \x1b[1;38;5;196m\u2620 COASTER!\x1b[0m"
             : t.burnProofActive ? " \x1b[1;38;5;214mBURN-PROOF\x1b[0m"
             : t.scratch ? " \x1b[1;38;5;196mRETRY!\x1b[0m"
             : t.jetMode ? " \x1b[1;38;5;214m\u2708 JET 48x\x1b[0m"
             : t.seeking ? " \x1b[1;38;5;78mSEEK\x1b[0m" : ""));
        std::snprintf(line, sizeof line, "  wobble      ");
        put(line + wobbleMeterBar(t.wobbleG, 54));
        put("  burn  " + bar(t.throttle, 24) + "   brake " + bar(t.brake, 10) + "   track " + bar(t.track, 10));
        std::string zStr = t.zone == 0 ? "IDLE" : (std::to_string(static_cast<int>(s.zones[std::min(static_cast<size_t>(t.zone - 1), s.zones.size() - 1)])) + "x");
        std::snprintf(line, sizeof line, "  zone \x1b[1m%-5s\x1b[0m  %5.1fx (%5.2f MB/s)   buffer %3.0f%%   track %02d/99%s",
                      zStr.c_str(), t.speedX, t.dataMBs, t.bufferPct, static_cast<int>(t.track * 99),
                      t.coasters > 0 ? ("   \x1b[38;5;196mcoasters: " + std::to_string(t.coasters) + "\x1b[0m").c_str() : "");
        put(line);
        const char* bpStatus = !s.hasBurnProof ? "\x1b[38;5;196mNONE\x1b[0m" : (antiVib ? "\x1b[38;5;78mon\x1b[0m" : "\x1b[38;5;214moff\x1b[0m");
        std::snprintf(line, sizeof line, "  \x1b[38;5;245mmode\x1b[0m %s   \x1b[38;5;245mBURN-Proof\x1b[0m %s   \x1b[38;5;245mmic\x1b[0m %s   \x1b[38;5;245mvolume\x1b[0m %.0f%%",
                      autoOn ? "auto-demo" : (autoCav ? "CAV" : "Z-CLV"), bpStatus, micName(studio.mic), studio.volume * 100);
        put(line);
        const char* doing = t.coasterRuined ? "\x1b[1;38;5;196mBUFFER UNDERRUN! disc ruined - ejecting coaster!\x1b[0m"
                          : t.burnProofActive ? "\x1b[1;38;5;214mBURN-Proof pause: refilling RAM buffer before relink...\x1b[0m"
                          : t.scratch ? "\x1b[1;38;5;196mscratched sector: focus retrying!\x1b[0m"
                          : t.bufferLow ? "\x1b[1;38;5;214mbuffer low!\x1b[0m"
                          : t.jetMode ? "\x1b[1;38;5;214mfull turbine burn - don't bump the desk\x1b[0m"
                          : t.burning ? "\x1b[38;5;78mburning laser active\x1b[0m"
                          : t.seeking ? "\x1b[38;5;78msled seeking\x1b[0m" : "";
        const std::string trayText = t.tray == TrayState::Closed
            ? "\x1b[38;5;78mdisc loaded\x1b[0m"
            : std::string("\x1b[38;5;214m") + trayLabel(t.tray, s.loader) + "\x1b[0m";
        std::snprintf(line, sizeof line, "  %s  %s  %s",
                      trayText.c_str(),
                      isRec ? "\x1b[38;5;196m\u25CF recording\x1b[0m " : "", doing);
        put(line);
        put("");
        put("  \x1b[38;5;117m" + activeTip + "\x1b[0m");
        put("");
        put("  \x1b[1mW\x1b[0m/\u2191 spin up  \x1b[1mS\x1b[0m/\u2193 brake  \x1b[1mV\x1b[0m seek storm  \x1b[1mSpace\x1b[0m seek blip  \x1b[1m0-9\x1b[0m hold speed  \x1b[1mX\x1b[0m/\x1b[1mZ\x1b[0m zone +/-");
        put("  \x1b[1mE\x1b[0m eject/load  \x1b[1mB\x1b[0m scratch  \x1b[1mU\x1b[0m drain buffer  \x1b[1mT\x1b[0m BURN-Proof  \x1b[1mG\x1b[0m CAV/Z-CLV  \x1b[1mA\x1b[0m auto-demo  \x1b[1mH\x1b[0m tip");
        put("  \x1b[1m\u2190 \u2192\x1b[0m drive  \x1b[1mC\x1b[0m mic  \x1b[1mR\x1b[0m record  \x1b[1m+/-\x1b[0m volume  \x1b[1mQ\x1b[0m quit");
        std::string warn = cpu > 0.9 ? "This computer cannot keep up; build with optimisation (-O2)" : "";
        o += "  \x1b[38;5;214m" + (T < noteUntil ? note : warn) + "\x1b[0m\x1b[K\x1b[J";
        screenWrite(o);
    }
    audio.stop();
    if (wav.active()) { wav.write(recorded.data(), recorded.size()); wav.close(); }
    return 0;
}

// =============================================================================
//  12. MAIN & SELF-TEST (reused from Firing Order)
// =============================================================================

static int selfTest(const std::vector<DriveSpec>& specs) {
    int failed = 0;
    for (const DriveSpec& s : specs) {
        OpticalDrive d(s); Studio st; d.start();
        std::vector<float> buf(512 * 2);
        double idle = 0, top = 0, power = 0; int idleBlocks = 0; bool finite = true;
        const int perSecond = RATE / 512;
        for (int b = 0; b < 11 * perSecond; ++b) {
            if (b == 6 * perSecond) d.setThrottle(1.0);
            if (b == 7 * perSecond) d.triggerSeekBlip();
            st.render(d, buf.data(), 512);
            if (b >= 4 * perSecond && b < 6 * perSecond) { idle += d.rpm(); ++idleBlocks; }
            if (b >= 6 * perSecond) for (float x : buf) power += static_cast<double>(x) * x;
            top = std::max(top, d.rpm());
            for (float x : buf) if (!std::isfinite(x) || std::fabs(x) > 1.0f) finite = false;
        }
        idle /= std::max(1, idleBlocks);
        const double rms = std::sqrt(power / (5.0 * perSecond * 512 * 2));
        const bool ok = finite && std::fabs(idle - s.idleRpm) < std::max(80.0, 0.25 * s.idleRpm)
                        && rms > 0.02 && top > s.maxRpm * 0.85 && top < s.maxRpm * 1.08;
        if (!ok) ++failed;
        std::printf("%-4s %-22s idle %5.0f (target %5.0f)   top %6.0f (max %6.0f)   loudness %.2f\n",
                    ok ? "ok" : "FAIL", s.name.c_str(), idle, s.idleRpm, top, s.maxRpm, rms);
    }
    std::printf("%s\n", failed ? "Some drives failed." : "All optical drives passed.");
    return failed ? 1 : 0;
}

static int usage(int code) {
    std::puts("firing-order                                   live, interactive\n"
              "firing-order --list                            list the optical drives\n"
              "firing-order --render <n> <file.wav> [sec] [mic]    write one drive (mic: 0 desk, 1 inside bay, 2 next room)\n"
              "firing-order --render-all <folder> [sec]       write every drive\n"
              "firing-order --test                            check every drive on this computer\n"
              "firing-order --version");
    return code;
}

int main(int argc, char** argv) {
    flushDenormals();
#if defined(_WIN32)
    SetConsoleOutputCP(65001);
#else
    signal(SIGINT, [](int) { g_quit = true; }); signal(SIGTERM, [](int) { g_quit = true; });
#endif
    if (argc < 2) return runInteractive();
    const std::string cmd = argv[1];
    const auto specs = makeDrives();
    if (cmd == "--list") {
        for (size_t i = 0; i < specs.size(); ++i) std::printf("%2zu  %-22s %s\n", i + 1, specs[i].name.c_str(), specs[i].blurb.c_str());
        return 0;
    }
    if ((cmd == "--render" || cmd == "--trace") && argc >= 4) {
        const int n = std::atoi(argv[2]);
        if (n < 1 || n > static_cast<int>(specs.size())) { std::fprintf(stderr, "Drive number must be 1 to %zu\n", specs.size()); return 1; }
        const double sec = argc > 4 ? clampd(std::atof(argv[4]), 0.5, 3600) : 30;
        const int mic = argc > 5 ? static_cast<int>(clampd(std::atoi(argv[5]), 0, 2)) : 0;
        return renderFile(specs[n - 1], argv[3], sec, mic, cmd == "--trace") ? 0 : 1;
    }
    if (cmd == "--render-all" && argc >= 3) {
        std::error_code ec; std::filesystem::create_directories(argv[2], ec);
        const double sec = argc > 3 ? clampd(std::atof(argv[3]), 0.5, 3600) : 30;
        for (size_t i = 0; i < specs.size(); ++i) {
            char num[24]; std::snprintf(num, sizeof num, "%02d_", static_cast<int>(i + 1));
            std::string f = specs[i].name; for (char& c : f) if (c == ' ' || c == '(' || c == ')') c = '_';
            if (!renderFile(specs[i], std::string(argv[2]) + "/" + num + f + ".wav", sec)) return 1;
        }
        return 0;
    }
    if (cmd == "--test") return selfTest(specs);
    if (cmd == "--version") { std::puts("optical-order (firing-order mod) 1.2.0"); return 0; }
    return usage(cmd == "--help" || cmd == "-h" ? 0 : 1);
}
