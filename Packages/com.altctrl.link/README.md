# AltCtrl Link — Unity package

Unity-side half of the AltCtrl WiFi link: an all-UDP protocol for talking to ESP32-based
alt-ctrl (alternative controller) hardware on a dedicated LAN.

New here? Start with the
[project README](https://github.com/XiaoshuoYao/ArduinoUnity#readme): it has a path that needs no
hardware, and one for an ESP32 board. This page is the reference for the Unity side.

The Arduino library, the Python test tools and the protocol specification (`PROTOCOL.md`) are in
that repository, not in this package. Made by Xiaoshuo Yao, MIT licensed.

**Security:** protocol v1 has no authentication and no encryption. Anyone on the same network can
claim a free device or read its values. Use a network you control and never expose UDP 47600 to
the internet.

---

## The model in one paragraph

Devices announce themselves on the LAN; Unity lists them; **a human assigns one to a slot**. A
slot is a functional position your game needs hardware for — "the steering wheel", "player 2's
pedal". Assignment claims the device **exclusively**, so several Unity instances can share one
WiFi without fighting over the same board. Nothing is ever claimed, matched, re-bound or
re-claimed automatically — not on startup, not after a device drops. There is no auto-anything in
this package, by design.

---

## Install

**Embedded (this repository).** The package lives at `Packages/com.altctrl.link/package.json`, so
Unity picks it up with no change to `Packages/manifest.json`. It appears under
*Package Manager → In Project* as **AltCtrl Link**.

**From a tarball.** *Package Manager → + → Install package from tarball…* and pick
`com.altctrl.link-<version>.tgz`.

**From disk.** *Package Manager → + → Add package from disk…* and pick `package.json` in this
folder.

**From a git URL.** Needs Git installed and access to the repository. *Package Manager → + → Add
package from git URL…*:

```
https://github.com/XiaoshuoYao/ArduinoUnity.git?path=Packages/com.altctrl.link
```

Requires **Unity 2022.3** or newer. No external dependencies — everything is BCL plus UnityEngine.

### Try the sample first

*Package Manager → AltCtrl Link → Samples → **QuickStart** → Import.* It lands in
`Assets/Samples/AltCtrl Link/<version>/QuickStart/`. Open `QuickStart.unity`, start a device (the
`ButtonLed` sketch, or the software device if you have no board), press Play, press Assign. The
button colours the cube, a knob spins it, and Unity drives the LED. The sample's own README has
the steps.

---

## Feature summary

| Area | What it does |
|---|---|
| Discovery | Listens for ANNOUNCE broadcasts on UDP 47600; live list with online / offline / forget timing |
| Multi-instance | `SO_REUSEADDR`, so several Unity instances on one machine each see every device |
| Claim sessions | CLAIM / ACK / BUSY / RELEASE, exclusive per device, human-initiated only |
| Reliability | Control messages get ack + 200 ms × 5 retransmit + receive-side dedup |
| Liveness | Bidirectional 500 ms heartbeat, 2500 ms session timeout, on a dedicated thread |
| Schema | SCHEMA exchange, hash re-check against the canonical string, ACK |
| Uplink (INPUT) | Binary, schema-packed, seq-filtered, latest-value-wins |
| Downlink (OUTPUT) | Binary, schema-packed, change-driven with a 250 ms keepalive resend |
| UI | Runtime panel (slots + device pool + live values) and an edit-mode device browser |

---

## Quick start

### 1. Declare what the game needs

```csharp
using AltCtrl.Link;

void Start() {
    AltCtrlLink.DeclareSlot("wheel",    "steering_wheel", "Steering wheel");
    AltCtrlLink.DeclareSlot("pedal_p1", "pedal");
    AltCtrlLink.DeclareSlot("pedal_p2", "pedal");   // same role twice = two devices needed
    AltCtrlLink.ShowAssignPanel();
}
```

`slotId` is a local key and never travels on the wire. `role` must match the role baked into the
firmware **exactly** (ordinal comparison). Declaring is idempotent for the same id + role, so
calling it from `Start()` on every run is correct.

"One role, N devices" is expressed by declaring N slots. There is no count parameter and no
ScriptableObject asset, because your code has to name the slot id in source anyway — and because
which physical board fills which slot is decided at the venue, on the day, not checked into the
project.

The first `DeclareSlot` / `ShowAssignPanel` call creates a hidden `DontDestroyOnLoad` driver that
pumps discovery, sessions and slots once per frame at `[DefaultExecutionOrder(-1000)]`, so values
are in before any of your `Update`s run.

### 2. A human assigns

`ShowAssignPanel()` opens the panel at the top-left; the small **AltCtrl** button above it hides
and shows it. The panel has two parts:

- **Slots** — each declared slot, its state, and the matching devices with an **Assign** button.
  A Ready slot shows its live field values, `↑` for inputs and `↓` for outputs, plus the measured
  rate, the drop count and the number of output packets sent.
- **Device pool** — *every* device heard on the LAN, matching role or not, online or not, with
  why it is not usable: `idle`, `ours`, `claimed by <owner>`, `offline`, or a protocol mismatch.

That second section matters more than it looks. Under the slots, a device with a typo in its role
is simply absent — which looks exactly like a board that is switched off. The pool tells the two
apart.

The panel is runtime IMGUI rather than an editor window for two reasons: a session does not
survive a domain reload, so a device claimed in edit mode is released the instant you press Play;
and a build has no editor windows at all.

### 3. Read inputs

```csharp
void Update() {
    float steer = AltCtrlLink.GetFloat("wheel", "angle");   // 0 while nothing is assigned
    bool  horn  = AltCtrlLink.GetBool ("wheel", "button");
    int   gear  = AltCtrlLink.GetInt  ("wheel", "gear");
}
```

Reading a vacant slot, or a field that does not exist, returns the fallback and logs nothing —
your game has to run when the hardware is not plugged in.

For a hot path, cache the binding and the field index:

```csharp
AltCtrlSlot slot = AltCtrlLink.Slot("wheel");
int iAngle = slot.Binding.IndexOf("angle");
float v = slot.Binding.GetFloat(iAngle);
```

Or take the per-packet event — main thread, once per accepted INPUT packet, without polling once
per frame:

```csharp
AltCtrlLink.SlotFilled  += s => s.Binding.ValuesChanged += b => { /* ... */ };
AltCtrlLink.SlotVacated += s => Debug.Log(s.SlotId + " vacant: " + s.LastError);
```

There is deliberately no per-field event: that needs change detection and, for floats, a
threshold — and one packet-level event plus polling already covers both styles.

This remains a lossy latest-value stream. Edge-sensitive physical events (coins, hits, encoder
steps) must be represented by cumulative counters or positions in firmware; a callback cannot
recover an INPUT datagram that UDP or bounded backpressure discarded.

For event counts, publish a cumulative integer input from firmware (for example, with its
`add()` helper), then consume deltas from the binding:

```csharp
readonly AltCtrlCounter _presses = new AltCtrlCounter();

void Update() {
    long count = _presses.Consume(AltCtrlLink.Slot("wheel").Binding, "presses");
    for (long i = 0; i < count; i++) OnPress();
}
```

The first valid value establishes a baseline. Deltas handle integer wraparound while fewer than
half the field's range of events occur between accepted packets. This helper is polled from game
code; it does not turn the Input System bridge's state controls into one action per event.

`AltCtrlLink.AllSlotsReady` and `AltCtrlLink.MissingText` ("missing: pedal_p2 (pedal)") drive a
"ready / not ready" screen.

### 4. Write outputs

```csharp
void Update() {
    AltCtrlLink.SetFloat("wheel", "glow", Mathf.PingPong(Time.time, 1f));   // f32
    AltCtrlLink.SetInt  ("wheel", "led",  128);                             // any integer type
    AltCtrlLink.SetBool ("wheel", "lamp", AltCtrlLink.GetBool("wheel", "button"));   // bool
}
```

**Call these as often as you like.** `Set*` writes a value cache and marks it dirty; the runtime
decides when a packet goes on the wire. Writing the same value repeatedly costs nothing.

What actually goes out:

- **On change**, capped at 60 Hz (one packet per frame).
- **Every 250 ms regardless**, even when nothing changed.

That second rule is not an optimisation. OUTPUT is unacknowledged by design, and game code writes
a value only when it changes — so without a periodic resend, one lost packet would strand the
device on a stale value forever.

Out-of-range values **saturate**, they do not wrap: `SetInt(slot, "u8field", 300)` sends 255.
`SetInt` takes a `long` rather than an `int` so that the whole range of a `u32` field is
reachable — a packed `0xFFAABBCC` colour word is past `int.MaxValue`, and routing it through
`SetFloat` would lose it to the 24-bit mantissa.

Writing an unknown field or a vacant slot returns `false` and does nothing.

---

## What the values mean

- **Latest value wins.** No queue, no interpolation, no history.
- Every data packet is a **full** update — every field in that direction, every time. There are no
  partial or delta updates in v1.
- A packet is dropped when its data seq is not newer than the last accepted one, when its length
  does not match the negotiated schema, or when its leading `schemaHash` differs.
  `Binding.PacketsAccepted` / `PacketsDropped` / `MeasuredHz` / `HasData` / `LastUpdateSec` are
  there for troubleshooting and are shown in the panel.
- `Binding.Freshness` separately reports `AwaitingFirstInput`, `Fresh`, `Stale`, or
  `NotApplicable`. The timeout is four declared packet periods, with a 250 ms minimum. A healthy
  heartbeat does not make stale INPUT fresh, and an output-only schema is exempt.
- A device's uplink rate is `max(rate)` over its declared inputs, capped at 100 Hz.
- The panel's `↓` values are **what game code last wrote**, not what the device is doing. OUTPUT is
  unacknowledged; the sent counter is the honest evidence that anything left the machine.

## When a device goes away

Its session is lost within 2.5 s, the slot becomes **vacant** and shows the reason, and
`SlotVacated` fires. **It is never re-claimed automatically.** Press Assign again once the device
is back.

The board keeps its last output values when a session ends, so an LED can stay on. Reset outputs in
the sketch when `isClaimed()` turns false, as the `ButtonLed` example does.

## Recommended project setting

Turn **`Project Settings → Player → Run In Background` ON.** With it off, a build stops its whole
main loop when it loses focus: `Update`, `Pump()` and every value read freeze, and after roughly
1.3 seconds (100 Hz × 4 devices) the 512-deep receive queue starts evicting its oldest packets.
Sessions survive regardless — heartbeats run on their own thread — and values jump to the newest
on the way back. For an alt-ctrl installation, which is routinely clicked away from, you almost
certainly want it on.

---

## Editor window

**`Window → AltCtrl → Device Browser`** starts the listener itself and works in **edit mode**,
with no scene objects and without entering Play mode. It shows, per device: an online indicator,
`Role`, `Name`, `DeviceId` (the MAC address), `IP:Port`, claim status, owner, seconds since last
seen, firmware version, protocol version, session state, and **Claim** / **Release** buttons.

Its top bar lists all of the machine's active IPv4 addresses. **One of them must be on the same
subnet as the device** — a mismatch, usually caused by Hyper-V / WSL / VMware / Docker / VPN
virtual adapters, is by far the most common reason nothing shows up.

Use it to check wiring and firmware before pressing Play. Use the runtime panel for anything that
has to reach game code.

Things worth knowing before they surprise you:

- **A session does not survive a domain reload.** Editing a script, or entering Play mode with the
  default reload settings, sends RELEASE and drops the session.
- **Killing the editor releases the device within about 2.5 seconds** — the device drops any
  session it stops hearing heartbeats from.
- **Restarting Unity and immediately re-claiming usually returns BUSY.** The new process gets a
  different ephemeral port, so the device still regards the old owner as present until its 2.5 s
  timeout expires. Wait three seconds and claim again. This is correct behaviour.
- **Claiming a device someone else owns is allowed** and answers BUSY — the row greys out and reads
  `taken by <owner>`, but the button stays clickable so the device itself can say who holds it.
- **Closing the Device Browser does not release anything** (docking a window also raises
  `OnDisable`, and dropping a device on a panel drag would be absurd). The console logs a reminder
  when live sessions are left running.
- The session socket uses a **separate ephemeral UDP port**, not 47600. A Windows Firewall rule for
  Unity blocks that one too, so a device that is visible can still fail to claim.

---

## Lower-level API

Most games need only `AltCtrlLink`. The layers under it are public for tools and custom UI.

```csharp
using AltCtrl.Link;

var discovery = DiscoveryService.Instance;
discovery.Start();                   // binds UDP 47600 with SO_REUSEADDR
discovery.Pump();                    // main thread, once per frame: drain -> parse -> registry

foreach (var device in discovery.Registry.Devices) {
    Debug.Log($"{device.Role} {device.DeviceId} {device.Address} online={device.IsOnline}");
}
```

`DiscoveryService.Registry` also raises `DeviceDiscovered`, `DeviceUpdated`, `DeviceOnline` and
`DeviceOffline`. All parsing and all events happen on the **main thread**, inside `Pump()`.

```csharp
var sessions = SessionService.Instance;

// Explicit user action only — never from an event, a timer, or OnGUI layout code.
if (!sessions.Claim(device, out string error)) Debug.LogWarning(error);

if (sessions.TryGetSession(device.DeviceId, out DeviceSession s) &&
    s.State == AltCtrlSessionState.Claimed) {
    Debug.Log($"session #{s.SessionId}");
}

sessions.Release(device.DeviceId, "user", out error);
```

`SessionService.SessionChanged` fires on every state transition, on the main thread.

In **edit mode** the editor drives both pumps (`SessionLifecycleHooks` + the Device Browser). In
**Play mode and in a build** the hidden `AltCtrlRuntime` object does. In the editor's Play mode
both drivers run, so `SessionService.Pump()` is called twice per frame; that is known and harmless
— it drains a queue and advances timestamps, so the second call finds nothing to do.

---

## Troubleshooting

| Symptom | Check |
|---|---|
| No devices at all | Compare the ESP32's serial-printed IP with the local IPv4 list in the Device Browser's top bar — they must share a subnet |
| No devices, no error | Windows Firewall. The first bind of UDP 47600 raises a prompt that **must** be allowed on **Private networks**. If it was dismissed, the failure is completely silent |
| No devices, red status light | Read the error text next to it. Usually the port is held by another process without `SO_REUSEADDR`: `Get-NetUDPEndpoint -LocalPort 47600` |
| Device visible but never goes offline promptly | Keep the Unity window focused; `EditorApplication.update` is throttled in the background. Sessions are unaffected — heartbeats run on their own thread |
| Row shown in red / "protocol mismatch" | The device speaks a different protocol version — update it to the package's protocol version |
| Claim reports "no reply after 5 retries" | The session socket's **ephemeral** port is blocked. Check `wf.msc` for an inbound **Block** rule on Unity.exe (a stale Public-profile rule is the usual culprit) and switch it to Allow |
| Claim returns BUSY right after restarting Unity | Expected. The new process has a new ephemeral port, so the device still sees the old owner. Wait ~3 s for its session timeout, then claim again |
| Session dropped after editing a script | Expected: sessions do not survive a domain reload. Claim again |
| A device never appears under a slot | Its `role` must equal the slot's role exactly (ordinal). Check the **Device pool** section — it lists the device with the real reason |
| A slot sits on "waiting for schema…" then goes vacant | Read the red line. `device never sent a schema` = the device sent none, or all 5 retransmits were lost; `schema hash mismatch: …` = the two ends disagree — the message carries both hashes and the canonical string, and firmware and package must be rebuilt from the same commit |
| Values do not move, or the rate is low | Check `↑x Hz drops n` in the panel. Growing drops with steady values = late/corrupt packets being discarded correctly. A frozen value with no drops means the device stopped sending — check its serial monitor for `INPUT tx=…` |
| An output has no effect on the device | Check `↓n sent` in the panel. Not advancing = Unity is not sending (wrong field name, or the slot is not Ready). Advancing with no effect = the device side — check its serial monitor, and that `addOutput` names match exactly |
| Everything freezes when the built player loses focus | Turn on `Project Settings → Player → Run In Background` |

The router must not have AP isolation / client isolation / broadcast filtering enabled, and the
ESP32 is 2.4 GHz only.

---

## Architecture

```
Runtime/
  AltCtrlClock.cs                 monotonic seconds, thread-safe, works in edit mode
  AltCtrlLog.cs                   "[AltCtrl]" logging + rate-limited warnings (main thread only)
  Protocol/
    AltCtrlProtocol.cs            ports, sizes and timing constants
    AltCtrlMsgType.cs             message types, header flags, schema value types
    AltCtrlHeader.cs              12-byte header read/write
    ControlPayloads.cs            JsonUtility-compatible control payloads
  Net/
    ReceivedPacket.cs             one received datagram, copied out of the socket buffer
    UdpListener.cs                background receive thread (copies bytes; parses nothing)
  Discovery/
    DiscoveredDevice.cs           one row of the device list
    DeviceRegistry.cs             main-thread parsing + online/offline bookkeeping
    DiscoveryService.cs           facade: Start / Stop / Pump
  Session/
    AltCtrlSessionState.cs        session states + send outcomes
    DeviceSession.cs              per-device session record (main thread only)
    ControlDedupTable.cs          (endpoint, msgType, seq, sessionId) RELIABLE inbound dedup
    ReliableControlSender.cs      ack + 200 ms x 5 retransmit + give-up
    HeartbeatPump.cs              dedicated 500 ms heartbeat thread
    SessionService.cs             facade: Claim / Release / Pump, timeouts, SCHEMA handling,
                                  and PumpOutputs (60 Hz cap + 250 ms keepalive)
  Schema/
    SchemaHash.cs                 §7.3 canonical string + FNV-1a (both test vectors pinned)
    DeviceSchema.cs               validated schema: field tables, byte offsets, hash re-check
  Data/
    AltCtrlFieldValue.cs          one value (float + long + bool, filled at unpack time)
    InputUnpacker.cs              §7.1 binary payload -> values
    OutputPacker.cs               saturating conversion + §7.1 packing for the downlink
    AltCtrlBinding.cs             per-session value store, seq filter, output cache, stats
    AltCtrlInputFreshness.cs      schema-cadence freshness policy and state
  Slots/
    AltCtrlSlot.cs                one functional position (vacant / assigning / ready)
    SlotRegistry.cs               declare / assign / unassign / Tick invariants (the ONLY Claim)
    AltCtrlLink.cs                the static facade game code uses
  App/
    AltCtrlRuntime.cs             hidden DontDestroyOnLoad driver (discovery + session + slots)
  UI/
    AltCtrlAssignPanel.cs         runtime IMGUI panel: slots, device pool, live values
Editor/
  DeviceBrowserWindow.cs          Window > AltCtrl > Device Browser (+ Claim / Release)
  SessionLifecycleHooks.cs        [InitializeOnLoad] driver: pump, domain-reload and quit teardown
Tests/Editor/
  SchemaHashTests.cs              schema-hash vectors and exclusions
  InputUnpackerTests.cs           byte-level unpacking, offsets, and the §4.1 seq filter
  OutputPackerTests.cs            saturation, endianness, independent output offsets
Samples~/
  QuickStart/                     end-to-end scene for a compatible device
```

**Threading.** Discovery uses one receive thread. A claimed session adds another receive thread
and a heartbeat thread; none parses a packet, calls a Unity API, or logs:

- Each `UdpListener` receive thread only copies bytes into a queue.
- `HeartbeatPump`'s thread only encodes and sends the 500 ms heartbeat, using nothing but
  `System.*` plus two verified-pure helpers. It exists because `EditorApplication.update` is
  throttled when the editor loses focus, and a 500 ms beat against a 2500 ms timeout has no slack
  for that.

**All** parsing, all `JsonUtility` use, all Unity API calls and all logging happen on the main
thread inside `Pump()`.

`Runtime/Protocol/`, `Runtime/Schema/` and `Runtime/Data/` reference **zero** UnityEngine API,
which keeps the protocol implementation independent of Unity APIs.
