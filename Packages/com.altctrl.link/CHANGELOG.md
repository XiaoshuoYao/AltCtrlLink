# Changelog

All notable changes to this package are documented here.

## [0.5.2] - Unreleased

Runtime code, public API and wire format are unchanged from 0.5.1.

### Changed

- QuickStart reads a `knob` input when the device has one and falls back to `wave`, so the scene
  works unchanged with the new `ButtonLed` sketch, with `SensorStream`, and with the software device.
- Documentation rewritten for first-time users: a path without hardware, a path with a board,
  and the network and security limits. `RELEASE_CHECKLIST.md` added to the repository.
- `Tools/altctrl_fake_device.py` decodes OUTPUT and prints the `led` value.
- `Tools/pack.py` excludes more secret, build and release files, refuses archives that contain
  filled-in WiFi credentials or lack a license, and leaves the builder's account out of the tarball.
- Package author is now Xiaoshuo Yao.

### Fixed

- The QuickStart README said a hand near the sensor spins the cube. `wave` is a generated sine.
- Documentation said to click `AltCtrl ▾` to open the panel; `ShowAssignPanel()` already opens it.

### Notes

- The acceptance run of the OUTPUT downlink on hardware is still outstanding.

## [0.5.1] - 2026-09-28

### Added

- `AltCtrlCounter` converts cumulative integer input values into wrap-safe deltas, including
  across dropped INPUT packets when fewer than half the field's range of events accrue between
  accepted packets. It takes a baseline on the first valid value for each binding. Firmware must
  publish a cumulative counter for this to preserve events.
- `Binding.Freshness` (`AwaitingFirstInput` / `Fresh` / `Stale` / `NotApplicable`): INPUT is
  Stale after `max(4 / rate, 250 ms)` without an accepted packet, independent of the heartbeat.

### Changed

- Stricter receive path, wire format unchanged (see the 0.5.1 notes in `PROTOCOL.md` §4.4 and
  §7.4): sessions are matched by full endpoint and session id, with session-0 replies routed only
  to a pending claim; the RELIABLE dedup key includes the session id; SCHEMA must be RELIABLE and
  carry the claimed role; a device reboot needs two advancing uptime samples, so one reordered
  ANNOUNCE no longer ends a session; the discovered-device list is capped at 128; a listener that
  fails for good ends its sessions instead of leaving them silently idle.
- Pairs with AltCtrlLink firmware 0.5.1 (`Firmware/AltCtrlLink/CHANGELOG.md`), which adds the
  `add()` counters and `bool` latching this release reads.

## [0.5.0] - 2026-09-16

### Added

- **Device pool in the runtime panel.** The panel now lists *every* device heard on the LAN,
  whether or not its role matches a slot and whether or not it is still online, each with the
  reason it is not usable: `idle`, `ours`, `claimed by <owner>`, `offline`, or a protocol
  mismatch. Under the slots alone, a device with a typo in its role is simply absent — which looks
  identical to a board that is switched off. This is the monitor and the assignment UI merged into
  one view; the editor's Device Browser remains for edit mode, where Play has not started.
- **Output values in the panel.** A Ready slot shows inputs as `↑` and outputs as `↓`, and the
  stats line carries `↓n sent` alongside the uplink rate and drop count.
- **QuickStart sample** (*Package Manager → Samples → Import*): an end-to-end scene for a
  compatible device — a cube driven by the board's sensors, and the board's LED driven back from
  Unity.
- **MIT license** and a repository-level README covering both ends.
- `Tools/pack.py`, which builds the redistributable UPM tarball and Arduino ZIP with `secrets.h`
  excluded.

### Changed

- Documentation rewritten as reference material rather than a milestone log. The Unity README now
  covers writing outputs, the panel's two sections, and the full troubleshooting table; the
  Arduino README is an API reference.
- `PROTOCOL.md`: the three clarifying notes added during M2/M3 were written in Chinese and are now
  in English, matching the rest of the specification. No normative change.
- **Minimum Unity version lowered to 2022.3** (was 6000.5). No code changed: the package has no
  version-gated code and its whole UnityEngine surface is long-stable API. What did change is the
  QuickStart scene, which had been assembled from a Unity 6 scene and therefore carried newer
  `serializedVersion` numbers for RenderSettings, LightmapSettings and Light. Unity upgrades scene
  files but never downgrades them, so it is now authored by 2022.3 and verified to open in both
  2022.3.42f1 and 6000.5.6f1 with the sample component and its field values intact.

## [0.4.0] - 2026-09-09

### Added

- **Downlink OUTPUT channel.** `AltCtrlLink.SetFloat` / `SetInt` / `SetBool` write a value cache;
  `SessionService.PumpOutputs` puts a packet on the wire when a value changes, capped at 60 Hz,
  **and resends the current state every 250 ms even when nothing changed**. That resend is not an
  optimisation: OUTPUT is unacknowledged and change-driven, so without it one lost packet would
  strand the device on a stale value indefinitely. Documented as PROTOCOL.md §7.5 — sender-side
  behaviour only, so no wire change and no version bump.
- `OutputPacker` — saturating conversion plus §7.1 packing. Out-of-range values clamp, they do not
  wrap.
- `DeviceSchema` gained independent output offsets, `OutputPayloadSize` and `IndexOfOutput`.
  Inputs and outputs are packed independently: each direction's offsets restart at 4.
- `AltCtrlBinding` gained an output value cache with dirty tracking, `TryGetOutput`,
  `OutputPacketsSent` and `OutputCount`.
- `OutputPackerTests`.

### Notes

- `SetInt` takes a **`long`**, not an `int`, so that the whole range of a `u32` field is
  reachable. A packed `0xFFAABBCC` colour word is past `int.MaxValue`; a negative `int` would
  saturate to 0 rather than wrapping to the bit pattern, and `SetFloat` would lose it to the
  24-bit mantissa (`0xDEADBEEF` → `0xDEADBF00`). An `int` argument still binds by implicit
  conversion.
- OUTPUT deliberately does **not** refresh the peer-heartbeat timestamp. §4.4 defines the session
  timeout in terms of heartbeats; coupling it to outputs would give output-having and input-only
  devices different timeout behaviour.

## [0.3.0] - 2026-08-21

### Added

- **Schema negotiation (M3).** The device sends a RELIABLE SCHEMA right after every successful
  CLAIM ACK; Unity re-computes the `schemaHash` from the canonical string of PROTOCOL.md §7.3 and
  refuses any schema whose declared hash disagrees — the rejection carries both hashes and the
  locally computed canonical string, and it happens immediately rather than via a timeout.
  `SchemaHash`, `DeviceSchema`, `SchemaPayload`.
- **Input streaming (M3).** `InputUnpacker` decodes the binary §7.1 payload (all eight types,
  little-endian, no padding) and `AltCtrlBinding` stores the values for the life of one session,
  applying the §4.1 data-domain monotonic rule and counting drops, accepts and the measured rate.
  Latest value wins: no queue, no interpolation, no history.
- **Slots.** `AltCtrlLink.DeclareSlot(slotId, role)` declares a functional position;
  `GetFloat` / `GetInt` / `GetBool`, `Slot(...).Binding` and `Binding.ValuesChanged` read it.
  `AllSlotsReady` / `MissingText` report readiness. Declaring is idempotent.
- **Runtime assignment panel** (`AltCtrlAssignPanel`, IMGUI): a small `AltCtrl ▾` button opens a
  window listing role-matching devices per slot, with **Assign** / **Unassign**, live field
  values, the measured rate and a drop counter. It works in Play mode **and in a build**, which is
  what an editor window cannot do — and a session does not survive a domain reload, so the whole
  assign→data chain has to happen inside Play mode.
- **`AltCtrlRuntime`** — a hidden `DontDestroyOnLoad` driver created on first use, pumping
  discovery, sessions and slots in that order at `[DefaultExecutionOrder(-1000)]`. It re-starts
  discovery (throttled to once a second) if something stopped it, and releases every slot before
  stopping the session layer on shutdown.
- **Unity now sends ACKs.** SCHEMA is the device's first RELIABLE control message, so
  `ControlDedupTable` — built and idle since 0.2.0 — is finally exercised: a duplicate SCHEMA is
  answered with the cached ACK and no side effects.
- EditMode tests (`Tests/Editor`): the §7.3 vectors and exclusions, byte-level unpacking of all
  eight types, and the seq filter including wraparound and the 2^31 gap. External consumers add
  `"testables": ["com.altctrl.link"]` to their project's `Packages/manifest.json` to expose them.
- `Tools/altctrl_fake_device.py` (a software device with fault injectors) and
  `Tools/altctrl_input_probe.py` (claim a real device and verify its stream field by field).

### Changed

- `SessionService.MaxPacketsPerPump` 64 → 256. At 64 the drain only keeps up with 100 Hz × 4
  devices while `Pump()` runs above 6.25 Hz; an unfocused editor drops below that and packets get
  evicted from the queue, inflating the drop statistics.
- `DeviceSession` gained `Schema`, `Binding` and `SchemaError`, all session-scoped and cleared
  before `SessionChanged` fires when a session leaves its live states.
- Device Browser: the Session column now shows `· 3in/1out @30Hz`, `· waiting schema` or
  `· schema rejected` (with the full reason as a tooltip) next to `claimed #id`.
- `UdpListener`'s receive-buffer pooling TODO is resolved as "not doing it", with the arithmetic
  and the re-evaluation threshold written down instead.

### Notes

- Assignment is **only** ever started by a human: the panel's Assign button is the single call
  site of `SlotRegistry.Assign` → `SessionService.Claim`. Nothing auto-matches, auto-refills or
  auto-reclaims, including after a session is lost.
- Recommended: turn on `Project Settings → Player → Run In Background`. Without it a build's whole
  main loop stops when it loses focus.

### Not yet implemented

Output streaming (M4). `addOutput` declarations are parsed and displayed but nothing is sent.

## [0.2.0] - 2026-08-15

### Added

- **Manual claim sessions (M2).** `SessionService` — an ephemeral session socket, one state
  machine per device (`none / claiming / claimed / releasing / lost`), and CLAIM / ACK / BUSY /
  RELEASE / HEARTBEAT handling. Claiming is started **only** by the Device Browser's Claim button;
  there is no auto-claim, auto-rebind or auto-reclaim anywhere, including after a session is lost.
- `ReliableControlSender` — ack + retransmit every 200 ms (same seq, `RETRANSMIT` flag set) up to
  5 times, then a reported give-up.
- `ControlDedupTable` — `(source endpoint, msgType, seq)` duplicate detection for RELIABLE inbound
  control messages, caching the ACK so a retransmission is answered without re-applying side
  effects. Idle in M2 (the device sends its first RELIABLE message in M3); the load-bearing dedup
  implementation for M2 is the firmware's.
- `HeartbeatPump` — a dedicated background thread sending the 500 ms heartbeat, so an unfocused
  editor no longer risks the device's 2500 ms session timeout.
- `UdpListener.Send` + a `PacketsSent` counter. The discovery socket remains receive-only.
- Device Browser: a Session column, Claim / Release buttons, session-socket status in the toolbar,
  and failure messages (BUSY / rejected / timed out).
- Control payload classes: `ClaimPayload`, `AckPayload`, `BusyPayload`, `ReleasePayload`,
  `HeartbeatPayload`.

### Notes

- Sessions do **not** survive a domain reload: recompiling or entering Play mode sends RELEASE and
  requires a manual re-claim.
- Re-claiming immediately after restarting Unity usually returns BUSY, because the new process has
  a different ephemeral port and the device has not timed the old owner out yet. Wait ~3 s.

### Not yet implemented

Schema + input streaming (M3) and output streaming (M4).

## [0.1.0] - 2026-08-14

### Added

- Protocol v1 specification (`/PROTOCOL.md` at the repository root) — header format, the complete
  message catalog, sequence/session rules, binary packing rules, timing constants and limits.
- `UdpListener` — a reusable background UDP receive thread with `SO_REUSEADDR` support, so several
  listeners can share port 47600 on one machine.
- `DiscoveryService` + `DeviceRegistry` — main-thread ANNOUNCE parsing and a live device list with
  online / offline / forget timing.
- `Window > AltCtrl > Device Browser` — a read-only editor window showing discovered devices. Works
  in edit mode; no Play mode and no scene objects required.

### Not yet implemented

Claim sessions (M2), schema + input streaming (M3), and output streaming (M4) existed only as
protocol definitions, enums and API stubs at this version.
