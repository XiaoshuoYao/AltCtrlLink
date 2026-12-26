# AltCtrl Link 0.5.2 — preview candidate

AltCtrl Link is a reusable toolkit for student game developers making alternative controllers using an ESP32 and Unity. Connect a button, knob, sensor or LED to a game without reimplementing discovery, session mapping, or packed data transfer. It is a lightweight LAN library, not a production security layer or a general-purpose IoT stack.

## What's new
- No-hardware QuickStart using a Python software device, plus ButtonLed with optional knob and a matching Unity scene.
- Beginner-oriented installation, wiring, API and troubleshooting docs.
- Hardened package safety checks and release licenses; session probe now correlates replies and releases the correct session; virtual-device dedup includes the header session ID.
- MIT license; no server or cloud.

## Validation — 26 December 2026 (Windows)
- Unity 6000.5.6f1 EditMode: 53/53 passed including session reliability tests.
- .NET 8 offline subset: 41/41 passed (overlaps the Unity tests; not 94 distinct tests).
- Arduino CLI, ESP32 core 3.2.0: BasicAnnounce, SensorStream, ButtonLed (without and with optional knob) all compiled successfully; nothing flashed.
- Unity 2022.3.62f3: installed the packaged tarball into a fresh project and compiled the imported QuickStart sample, opened its scene, found its QuickStart component and detected zero missing scripts.
- Software device on loopback: input schema matched; 90 accepted samples over ~3 s, no out-of-order, bad-length, or bad-hash errors. Repeated CLAIM returned the same nonzero session ID, RELEASE returned to idle, and an independent holder correctly received no interruption when a second client got BUSY.
- Packaging: both archives built and checked for expected license and metadata; 6 synthetic packaging-safety regression tests passed.

## Limits
Earlier project development verified device discovery, exclusive claims, schema negotiation and uplink with hardware. This release's real-board LED/downlink acceptance test still needs to be run. The new ButtonLed example is compile-verified, not yet physically run. macOS and Linux are not verified. Use a trusted local network; no encryption or authentication. Do not use the library for safety-critical control.
