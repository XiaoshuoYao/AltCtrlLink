# Changelog

All notable changes to the AltCtrlLink Arduino library are documented here. The Unity package
keeps its own changelog in `Packages/com.altctrl.link/CHANGELOG.md`; both speak protocol v1.

## [0.5.2] - Unreleased

Library source, public API and wire format are unchanged from 0.5.1.

### Added

- **`ButtonLed` example**: one button, one LED and an optional knob. Pairs with the Unity
  QuickStart sample. Not yet run on a board.
- `LICENSE` (MIT) inside the library folder, so the distributed ZIP carries it.

### Changed

- Author and maintainer are now Xiaoshuo Yao; the repository URL is filled in.
- README examples are complete sketches that do not depend on undefined helpers.

### Notes

- The acceptance run of the OUTPUT downlink on hardware is still outstanding.

## [0.5.1] - 2026-09-28

### Added

- **`add(field, delta)`** accumulates into an integer input (wrapping at the wire width) for
  counters and encoder positions. Read it in Unity with `AltCtrlCounter`, which is exact however
  many INPUT packets were lost.
- **`bool` inputs latch** a `set(true)` until one INPUT packet has carried it, so a tap shorter
  than a send period is no longer lost between packets.

### Fixed

- **UDP bind is retried.** A failed `begin()` on port 47600 used to leave the board on WiFi but
  silent until WiFi itself dropped. It is now retried every second while WiFi is up.
- **IP change is detected.** A DHCP renewal that hands out a new address without dropping WiFi
  used to leave the socket and the broadcast address on the old one. The device now notices,
  ends any session (Unity routes a session by the device's address and port, so it was dead
  anyway), rebinds, and ANNOUNCEs from the new address — the device reappears in the panel ready
  to be re-assigned.
- **Exact INPUT rate.** The send period is computed in microseconds; 60 Hz no longer runs at
  62.5 Hz (a truncated 16 ms period), 30 Hz no longer at 30.3 Hz.

### Compatibility

- Wire format unchanged. Verified against the stricter receiver rules of Unity package 0.5.1
  (endpoint + session routing, RELIABLE and role-checked SCHEMA, two-sample reboot detection,
  INPUT freshness) — see the 0.5.1 notes in `PROTOCOL.md` §4.4 and §7.4. No firmware change was
  needed for them.

## [0.5.0] - 2026-09-16

First packaged release: protocol v1 (discovery, claim, schema, INPUT, OUTPUT), the
`BasicAnnounce` and `SensorStream` examples, and `Tools/pack.py` for the distributable ZIP.
